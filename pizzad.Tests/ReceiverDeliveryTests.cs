using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace pizzad.Tests;

public sealed class ReceiverDeliveryTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 4500;

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static EngineConfig LocalConfig(string mode)
    {
        using var p = new TcpListener(IPAddress.Loopback, 0);
        using var a = new TcpListener(IPAddress.Loopback, 0);
        p.Start();
        a.Start();
        return ReceiverDiversityTests.Config(mode, Port(p), Port(a));
    }

    private static async Task SendAsync(int port, CallstreamPayload packet)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
        using var stream = client.GetStream();
        await stream.WriteAsync(ReceiverPairFixture.Wire(packet), timeout.Token);
        client.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
    }

    [Theory]
    [InlineData("shadow", false)]
    [InlineData("select", true)]
    public async Task RealSocketsDeliverOneWholeFileAndOneTranscription(string mode, bool select)
    {
        var cfg = LocalConfig(mode);
        await using var app = await ReceiverIngestHarness.CreateAsync(cfg);
        await app.Listener.StartAsync(Ct);
        try
        {
            Assert.True(app.Receivers.Snapshot()!.Listening);
            long start = NowMs;
            var p = ReceiverPairFixture.Packet(101, start, frames: 100, bad: 18, peak: 701);
            var a = ReceiverPairFixture.Packet(102, start + 17, frames: 103, peak: 1145);
            await SendAsync(cfg.Ingest.Diversity!.AlternatePort, a);
            Assert.Equal(0, app.Pipeline.LiveQueueDepth);
            Assert.Empty(Directory.EnumerateFiles(app.AudioRoot, "*.wav", SearchOption.AllDirectories));
            await SendAsync(cfg.Ingest.CallstreamPort, p);
            var expected = select ? a : p;
            Assert.Equal(1, app.Pipeline.LiveQueueDepth);
            var row = await app.Database.GetCallAsync(1, Ct);
            Assert.NotNull(row);
            Assert.Equal(expected.Metadata.CallId, row.CallstreamCallId);
            Assert.Equal("pending", row.TranscriptionStatus);
            Assert.True(row.CanSeedIncident);
            using var json = JsonDocument.Parse(row.RawMetadataJson);
            Assert.Equal(select, json.RootElement.TryGetProperty("ReceiverSelection", out _));
            Assert.Equal(expected.Metadata.StartTimeMs, json.RootElement.GetProperty("StartTimeMs").GetInt64());
            var span = Assert.Single(await app.Database.GetCallTransmissionsAsync(1, Ct));
            Assert.Equal(expected.Metadata.StartTimeMs, span.StartTimeMs);
            Assert.Equal(expected.PcmS16Le.Length / 2, span.SampleCount);
            var path = Assert.Single(Directory.EnumerateFiles(app.AudioRoot, "*.wav", SearchOption.AllDirectories));
            var wav = await File.ReadAllBytesAsync(path, Ct);
            Assert.Equal(expected.PcmS16Le, wav[^expected.PcmS16Le.Length..]);
            if (select)
            {
                // Simulate startup with no matching history and no alternative available.
                var restarted = new ReceiverDiversity(cfg);
                var retry = await restarted.ChooseAsync(p, () => false, Ct);
                Assert.Equal(1, await app.Pipeline.IngestReceiverCallAsync(retry, restarted, Ct));
                Assert.Equal(1, restarted.Snapshot()!.DuplicatePrimary);
                Assert.Equal(1, app.Receivers.Snapshot()!.Selected);
                Assert.Equal(1, app.Pipeline.LiveQueueDepth);
                Assert.Null(await app.Database.GetCallAsync(2, Ct));
                Assert.Equal(wav, await File.ReadAllBytesAsync(path, Ct));
                Assert.Equal(row.RawMetadataJson, (await app.Database.GetCallAsync(1, Ct))!.RawMetadataJson);
            }
        }
        finally { await app.Listener.StopAsync(Ct); }
    }

    [Fact]
    public async Task OccupiedAlternatePortCannotStopPrimary()
    {
        var cfg = LocalConfig("select");
        using var occupied = new TcpListener(IPAddress.Loopback, cfg.Ingest.Diversity!.AlternatePort);
        occupied.ExclusiveAddressUse = true;
        occupied.Start();
        await using var app = await ReceiverIngestHarness.CreateAsync(cfg);
        await app.Listener.StartAsync(Ct);
        try
        {
            Assert.Equal("unavailable", app.Receivers.Snapshot()!.Status);
            await SendAsync(cfg.Ingest.CallstreamPort, ReceiverPairFixture.Packet(304, NowMs, bad: 20));
            var row = await app.Database.GetCallAsync(1, Ct);
            Assert.NotNull(row);
            Assert.Equal(304, row.CallstreamCallId);
            Assert.Equal(1, app.Pipeline.LiveQueueDepth);
        }
        finally { await app.Listener.StopAsync(Ct); }
    }

    [Fact]
    public async Task PausedPrimaryCannotBeReplacedOrReplayedOnResume()
    {
        var cfg = LocalConfig("select");
        await using var app = await ReceiverIngestHarness.CreateAsync(cfg);
        await app.Listener.StartAsync(Ct);
        try
        {
            app.Control.Pause(false, "test pause", 0);
            long start = NowMs;
            await SendAsync(cfg.Ingest.Diversity!.AlternatePort, ReceiverPairFixture.Packet(22, start));
            await SendAsync(cfg.Ingest.CallstreamPort, ReceiverPairFixture.Packet(21, start, bad: 18));
            Assert.Equal(1, app.Control.DroppedCalls);
            Assert.Null(await app.Database.GetCallAsync(1, Ct));
            Assert.Equal(0, app.Pipeline.LiveQueueDepth);
            Assert.Equal(0, app.Receivers.Snapshot()!.PendingBytes);
        }
        finally { await app.Listener.StopAsync(Ct); }
    }

    [Fact]
    public async Task SimultaneousRetriesNeverReplaceStoredAudioOrQueueTwice()
    {
        var cfg = ReceiverDiversityTests.Config();
        await using var app = await ReceiverIngestHarness.CreateAsync(cfg);
        var packet = ReceiverPairFixture.Packet(startMs: NowMs);
        var decision = await app.Receivers.ChooseAsync(packet, () => false, Ct);
        var ids = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Task.Run(() => app.Pipeline.IngestReceiverCallAsync(decision, app.Receivers, Ct))));
        Assert.Single(ids.Distinct());
        Assert.Equal(1, app.Pipeline.LiveQueueDepth);
        Assert.Equal(3, app.Receivers.Snapshot()!.DuplicatePrimary);
        Assert.Single(Directory.EnumerateFiles(app.AudioRoot, "*.wav", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FileFailureRollsBackTheDeliveryClaim()
    {
        var cfg = ReceiverDiversityTests.Config();
        await using var app = await ReceiverIngestHarness.CreateAsync(cfg);
        var packet = ReceiverPairFixture.Packet(startMs: NowMs);
        var decision = await app.Receivers.ChooseAsync(packet, () => false, Ct);
        var year = DateTimeOffset.FromUnixTimeSeconds(packet.Metadata.StartTime).UtcDateTime.Year;
        var obstruction = Path.Combine(app.AudioRoot, year.ToString("0000"));
        await File.WriteAllTextAsync(obstruction, "not a directory", Ct);
        await Assert.ThrowsAnyAsync<IOException>(() => app.Pipeline.IngestReceiverCallAsync(decision, app.Receivers, Ct));
        Assert.Null(await app.Database.GetCallAsync(1, Ct));
        Assert.Equal(0, app.Pipeline.LiveQueueDepth);
        File.Delete(obstruction);
        Assert.Equal(1, await app.Pipeline.IngestReceiverCallAsync(decision, app.Receivers, Ct));
        Assert.Equal(1, app.Pipeline.LiveQueueDepth);
    }
}
