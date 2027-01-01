using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace pizzad;

public sealed class CallstreamListener : BackgroundService
{
    private readonly EngineConfig _config;
    private readonly EnginePipeline _pipeline;
    private readonly IngestControlService _ingestControl;
    private readonly ILogger<CallstreamListener> _logger;
    private readonly ReceiverDiversity _receivers;

    public CallstreamListener(EngineConfig config, EnginePipeline pipeline, IngestControlService ingestControl,
        ILogger<CallstreamListener> logger, ReceiverDiversity receivers)
    {
        _config = config;
        _pipeline = pipeline;
        _ingestControl = ingestControl;
        _logger = logger;
        _receivers = receivers;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!_config.Setup.Completed && !stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("callstream ingest disabled until PizzaWave setup is complete.");
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
        if (stoppingToken.IsCancellationRequested) return;

        var address = IPAddress.Parse(_config.Ingest.CallstreamBind);
        var endpoint = new IPEndPoint(address, _config.Ingest.CallstreamPort);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var primary = ServeAsync(endpoint, false, shutdown.Token);
        if (!_receivers.CanListen)
        {
            if (_receivers.Snapshot() != null)
                _logger.LogError("Invalid receiver diversity settings. Only the primary listener is enabled.");
            await primary;
            return;
        }

        var alternate = RunAlternateAsync(shutdown.Token);
        var sweep = SweepAsync(shutdown.Token);
        try { await primary; }
        finally
        {
            await shutdown.CancelAsync();
            try { await Task.WhenAll(alternate, sweep); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
            _receivers.Sweep();
    }

    private async Task RunAlternateAsync(CancellationToken ct)
    {
        var endpoint = new IPEndPoint(IPAddress.Loopback, _receivers.AlternatePort);
        while (!ct.IsCancellationRequested)
        {
            try { await ServeAsync(endpoint, true, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Alternate receiver unavailable. Primary ingest continues.");
            }
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }

    private async Task ServeAsync(IPEndPoint endpoint, bool alternate, CancellationToken ct)
    {
        var listener = new TcpListener(endpoint);
        var active = new ConcurrentDictionary<int, Task>();
        var slots = new SemaphoreSlim(alternate ? 2 : Math.Max(1, _config.Ingest.MaxConcurrentClients));
        try
        {
            listener.Start();
            if (alternate) _receivers.SetListening(true);
            _logger.LogInformation("Callstream {Role} listening on {Endpoint}", alternate ? "alternate" : "primary", endpoint);
            while (!ct.IsCancellationRequested)
            {
                await slots.WaitAsync(ct);
                var client = await listener.AcceptTcpClientAsync(ct);
                var task = Task.Run(async () =>
                {
                    try { await HandleClientAsync(client, alternate, ct); }
                    finally { slots.Release(); }
                }, CancellationToken.None);
                active[task.Id] = task;
                _ = task.ContinueWith(_ => active.TryRemove(task.Id, out var _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (alternate) _receivers.SetListening(false);
            listener.Stop();
            var clients = Task.WhenAll(active.Values);
            if (await Task.WhenAny(clients, Task.Delay(TimeSpan.FromSeconds(5))) != clients)
                _logger.LogWarning("Timed out waiting for {Count} active callstream clients during shutdown", active.Count);
        }
    }

    private bool Bypass() => _pipeline.IsUnderLivePressure || _pipeline.RemoteTranscriptionOutageConfirmed ||
        _ingestControl.Paused;

    private async Task HandleClientAsync(TcpClient client, bool alternate, CancellationToken ct)
    {
        using (client)
        {
            var delivering = false;
            try
            {
                using var stream = client.GetStream();
                if (alternate)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var file = await CallstreamPayload.ReadAsync(stream, 8000, timeout.Token,
                        maxSamples: 1024 * 1024, maxMetadataBytes: 128 * 1024);
                    if (ct.IsCancellationRequested) return;
                    if (Bypass()) _receivers.Suspend();
                    else _receivers.OfferAlternate(file);
                    return;
                }

                var payload = await CallstreamPayload.ReadAsync(stream, _config.Transcription.AnalogSampleRate, ct);
                if (ct.IsCancellationRequested || _ingestControl.ShouldDropLiveCall(_pipeline.QueueDepth)) return;
                delivering = true;
                if (!_receivers.CanListen)
                {
                    await _pipeline.IngestRawCallAsync(payload, imported: false, ct);
                    return;
                }
                var decision = await _receivers.ChooseAsync(payload, Bypass, ct);
                if (ct.IsCancellationRequested || _ingestControl.ShouldDropLiveCall(_pipeline.QueueDepth)) return;
                await _pipeline.IngestReceiverCallAsync(decision, _receivers, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (!delivering && ex is InvalidDataException or IOException or SocketException
                or JsonException or OverflowException or InvalidOperationException or OperationCanceledException)
            {
                if (alternate) _receivers.RejectAlternate();
                _logger.LogWarning("Rejected {Role} callstream input ({Reason})",
                    alternate ? "alternate" : "primary", ex.GetType().Name);
            }
            catch (Exception ex)
            {
                if (alternate) _receivers.RejectAlternate();
                else _receivers.DeliveryFailed();
                _logger.LogError(ex, "Callstream {Role} delivery failed", alternate ? "alternate" : "primary");
            }
        }
    }
}
