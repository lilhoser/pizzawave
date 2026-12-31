using System.Net;
using System.Net.Http.Headers;

namespace pizzad;

/// <summary>One transport for live, persisted and settings-test audio.</summary>
public sealed class RemoteTranscriptionUploader(
    EngineConfig config,
    IHttpClientFactory clients,
    RemoteTranscriptionHealthService health,
    RemoteBandwidthEstimatorService bandwidth,
    ILogger<RemoteTranscriptionUploader> logger)
{
    private sealed record RejectedRoute(string Endpoint, DateTimeOffset Until);
    private volatile RejectedRoute? _rejected;

    private byte[]? PackOrUseOriginal(byte[] wav)
    {
        try
        {
            return RemoteTranscriptionAudio.TryPack(wav);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            // Packing is an optional optimization. Leave the existing WAV path usable.
            logger.LogWarning(ex, "Could not compress the recording. Sending the original WAV");
            return null;
        }
    }

    public async Task<HttpResponseMessage> PostAsync(
        long callId, string provider, string baseUrl, byte[] wav, string fileName, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var remote = provider == "remote-faster-whisper";
        var settings = config.Transcription;
        var model = string.IsNullOrWhiteSpace(settings.OpenAiModel) ? "whisper-1" : settings.OpenAiModel;
        var endpoint = $"{baseUrl.TrimEnd('/')}/audio/transcriptions";
        using var client = clients.CreateClient(nameof(RemoteTranscriptionUploader));
        client.Timeout = timeout;
        if (!string.IsNullOrWhiteSpace(settings.OpenAiApiKey))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.OpenAiApiKey);

        var now = DateTimeOffset.UtcNow;
        var rejected = _rejected;
        if (remote && (rejected == null || rejected.Endpoint != endpoint || rejected.Until <= now) &&
            health.GetSnapshot().CanPack(baseUrl, model, now) &&
            PackOrUseOriginal(wav) is { } packed)
        {
            var result = await SendAsync($"{endpoint}/{RemoteTranscriptionAudio.EncodingName}", packed, true);
            // Only an explicit route/format rejection permits a second POST. A timeout,
            // authentication error or inference failure may already have consumed the audio.
            if (result.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnsupportedMediaType))
                return result;

            _rejected = new RejectedRoute(endpoint, DateTimeOffset.UtcNow.AddMinutes(5));
            logger.LogWarning("Remote transcription rejected packed uploads with HTTP {Status}. Sending WAV for five minutes", (int)result.StatusCode);
            result.Dispose();
        }
        return await SendAsync(endpoint, wav, false);

        async Task<HttpResponseMessage> SendAsync(string url, byte[] body, bool isPacked)
        {
            ct.ThrowIfCancellationRequested();
            using var form = new MultipartFormDataContent();
            var audio = new ByteArrayContent(body);
            audio.Headers.ContentType = new MediaTypeHeaderValue(isPacked ? "application/zlib" : "audio/wav");
            form.Add(audio, "file", isPacked ? "call.wav.zlib" : fileName);
            form.Add(new StringContent(model), "model");
            if (!remote)
                return await client.PostAsync(url, form, ct);

            using var upload = new TrackedUpload(form);
            var started = DateTime.UtcNow;
            HttpResponseMessage? response = null;
            try
            {
                response = await client.PostAsync(url, upload, ct);
                return response;
            }
            finally
            {
                try
                {
                    // Caller cancellation cannot un-send an upload. Use a short, independent
                    // budget to account for the attempt, including a partial write. PostAsync
                    // has already buffered the response.
                    using var accounting = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var received = response == null ? 0 : (await response.Content.ReadAsByteArrayAsync(accounting.Token)).LongLength;
                    var status = response == null ? "no complete response" : $"HTTP {(int)response.StatusCode}";
                    var format = isPacked ? RemoteTranscriptionAudio.EncodingName : "wav";
                    var basis = $"{format}, original WAV {wav.Length} bytes, audio part {body.Length} bytes, {status}";
                    if (upload.Interrupted)
                        basis += ", interrupted upload counted at its upper bound";
                    await bandwidth.RecordTranscriptionAttemptAsync(callId, started, url, upload.RequestBytes,
                        received, basis, response == null || upload.Interrupted, accounting.Token);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to record remote bandwidth for call {CallId}", callId);
                }
            }
        }
    }

    // Keep multipart streaming. A connection failure before serialization costs zero
    // request-body bytes. A partial write cannot tell us how many reached the peer.
    private sealed class TrackedUpload : HttpContent
    {
        private readonly MultipartFormDataContent _form;
        private readonly long _length;
        public long RequestBytes { get; private set; }
        public bool Interrupted { get; private set; }

        public TrackedUpload(MultipartFormDataContent form)
        {
            _form = form;
            Headers.ContentType = form.Headers.ContentType;
            _length = form.Headers.ContentLength!.Value;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            RequestBytes += _length;
            try
            {
                await _form.CopyToAsync(stream, context, ct);
            }
            catch
            {
                Interrupted = true;
                throw;
            }
        }
    }
}
