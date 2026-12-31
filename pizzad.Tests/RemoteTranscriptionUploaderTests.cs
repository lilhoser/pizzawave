using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace pizzad.Tests;

public sealed class RemoteTranscriptionUploaderTests : IDisposable
{
    private const string BaseUrl = "https://transcription.example.test/v1";
    private const string RawPath = "/v1/audio/transcriptions";
    private const string PackedPath = RawPath + "/pcm16-zlib-v1";
    private const string Ready = """{"ok":true,"model":"small","audio_upload_encodings":["pcm16-zlib-v1"]}""";
    private const string Reply = """{"text":"test café"}""";
    private readonly string _root = Directory.CreateTempSubdirectory("pw-uploads-").FullName;
    private readonly Endpoint _endpoint = new();
    private readonly EngineConfig _config;
    private readonly EngineDatabase _db;
    private readonly RemoteTranscriptionHealthService _health;
    private readonly RemoteBandwidthEstimatorService _ledger;
    private readonly RemoteTranscriptionUploader _uploader;
    private readonly byte[] _wav = RemoteTranscriptionAudioTests.Wav(16000, repeat: 2);

    public RemoteTranscriptionUploaderTests()
    {
        _config = new EngineConfig
        {
            Storage = new StorageConfig { DatabasePath = Path.Combine(_root, "tests.db"), AudioRoot = _root },
            Transcription = new TranscriptionConfig
            {
                Provider = "remote-faster-whisper", OpenAiModel = "small", OpenAiBaseUrl = BaseUrl, OpenAiApiKey = "test-token"
            }
        };
        _db = new(_config, NullLogger<EngineDatabase>.Instance);
        _ledger = new(_config, _db, NullLogger<RemoteBandwidthEstimatorService>.Instance);
        _health = new(_config, new CredentialStore(_config, NullLogger<CredentialStore>.Instance), _db,
            NullLogger<RemoteTranscriptionHealthService>.Instance, _endpoint);
        _uploader = new(_config, _endpoint, _health, _ledger, NullLogger<RemoteTranscriptionUploader>.Instance);
    }

    public void Dispose()
    {
        _health.Dispose();
        _endpoint.Dispose();
        try { Directory.Delete(_root, true); }
        catch (IOException) { /* SQLite connection pooling may retain open handles on Windows. */ }
    }

    private async Task ProbeAsync(string health = Ready)
    {
        await _db.InitializeAsync(CancellationToken.None);
        _endpoint.Health = health;
        await _health.ProbeAsync(CancellationToken.None);
    }

    private Task<HttpResponseMessage> PostAsync(byte[]? wav = null, CancellationToken ct = default) =>
        _uploader.PostAsync(123, _config.Transcription.Provider, _config.Transcription.OpenAiBaseUrl, wav ?? _wav,
            "call.wav", TimeSpan.FromSeconds(5), ct);

    private Task<RemoteBandwidthReportDto> ReportAsync() =>
        _ledger.BuildReportAsync(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
            DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), CancellationToken.None);

    [Fact]
    public async Task NegotiatedMultipartPreservesSamplesAndCountsBodyBytesPerAttempt()
    {
        await ProbeAsync();
        Assert.True(_health.GetSnapshot().PackedAudioAvailable);
        using var response = await PostAsync();
        Assert.Equal(Reply, await response.Content.ReadAsStringAsync());
        var r = Assert.Single(_endpoint.Posts);
        Assert.Equal(PackedPath, r.Path);
        Assert.Equal("application/zlib", r.MediaType);
        Assert.Equal(_wav, RemoteTranscriptionAudioTests.Expand(r.Audio, 2));
        Assert.True(r.Bytes < _wav.Length);
        var entry = Assert.Single((await ReportAsync()).Entries);
        Assert.Equal(r.Bytes, entry.RequestBytes);
        Assert.Equal(Encoding.UTF8.GetByteCount(Reply), entry.ResponseBytes);
        Assert.Equal(entry.RequestBytes + entry.ResponseBytes, entry.TotalBytes);
        Assert.False(entry.Estimated);
        Assert.EndsWith(PackedPath, entry.Endpoint);
        Assert.Contains("pcm16-zlib-v1", entry.Basis);
        Assert.DoesNotContain("test-token", entry.Basis);
    }

    [Theory]
    [InlineData("""{"ok":true,"model":"small"}""")]
    [InlineData("""{"ok":false,"model":"small","audio_upload_encodings":["pcm16-zlib-v1"]}""")]
    [InlineData("""{"ok":true,"model":"different","audio_upload_encodings":["pcm16-zlib-v1"]}""")]
    [InlineData("""{"ok":true,"audio_upload_encodings":["pcm16-zlib-v1"]}""")]
    public async Task LegacyOrUnverifiedHealthUsesWav(string health)
    {
        await ProbeAsync(health);
        Assert.False(_health.GetSnapshot().PackedAudioAvailable);
        using var response = await PostAsync();
        var post = Assert.Single(_endpoint.Posts);
        Assert.Equal(RawPath, post.Path);
        Assert.Equal("audio/wav", post.MediaType);
        Assert.Equal(_wav, post.Audio);
        Assert.Single((await ReportAsync()).Entries);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("lmstudio")]
    public async Task OtherProvidersKeepStandardRequestEvenWithOldHealthySnapshot(string provider)
    {
        await ProbeAsync();
        _config.Transcription.Provider = provider;
        using var response = await PostAsync();
        Assert.Equal(RawPath, Assert.Single(_endpoint.Posts).Path);
        Assert.Empty((await ReportAsync()).Entries);
    }

    [Fact]
    public async Task NativeBacklogWavIsNotUpsampledAndOddFormatFallsBack()
    {
        await ProbeAsync();
        var native = RemoteTranscriptionAudioTests.Wav();
        using var response = await PostAsync(native);
        Assert.Equal(native, RemoteTranscriptionAudioTests.Expand(Assert.Single(_endpoint.Posts).Audio, 1));
        var other = RemoteTranscriptionAudioTests.Wav(48000);
        using var fallback = await PostAsync(other);
        Assert.Equal(RawPath, _endpoint.Posts[1].Path);
        Assert.Equal(other, _endpoint.Posts[1].Audio);
        Assert.Equal(2, (await ReportAsync()).Summary.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.UnsupportedMediaType)]
    public async Task ExplicitRouteRejectionSendsOriginalOnceAndSuppressesRepeatedProbes(HttpStatusCode code)
    {
        await ProbeAsync();
        _endpoint.PackedStatus = code;
        using var first = await PostAsync();
        using var second = await PostAsync();
        Assert.True(first.IsSuccessStatusCode && second.IsSuccessStatusCode);
        Assert.Equal(new[] { PackedPath, RawPath, RawPath }, _endpoint.Posts.Select(x => x.Path));
        Assert.All(_endpoint.Posts.Skip(1), x => Assert.Equal(_wav, x.Audio));
        var report = await ReportAsync();
        Assert.Equal(3, report.Summary.Requests);
        Assert.Equal(_endpoint.Posts.Sum(x => x.Bytes), report.Summary.RequestBytes);
        Assert.Contains(report.Entries, e => e.Basis.Contains($"HTTP {(int)code}"));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task OtherFailuresNeverTriggerInlineSecondRequest(HttpStatusCode code)
    {
        await ProbeAsync();
        _endpoint.PackedStatus = code;
        using var response = await PostAsync();
        Assert.Equal(code, response.StatusCode);
        Assert.Equal(PackedPath, Assert.Single(_endpoint.Posts).Path);
        Assert.Single((await ReportAsync()).Entries);
    }

    [Fact]
    public async Task UnsentAndFullyWrittenAttemptsAreDistinguishableWhenTheConnectionFails()
    {
        await ProbeAsync();
        _endpoint.FailBeforeSend = true;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync());
        Assert.True(EnginePipeline.IsTransientRemoteFailure(ex));
        Assert.Empty(_endpoint.Posts);
        _endpoint.FailBeforeSend = false;
        _endpoint.FailAfterSend = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync());
        var sent = Assert.Single(_endpoint.Posts);
        var report = await ReportAsync();
        Assert.Equal(2, report.Summary.Requests);
        Assert.Equal(report.Summary.Requests, report.EntryTotal);
        Assert.Equal(2, report.ByActivity.Sum(x => x.Requests));
        Assert.Equal(2, report.ByTimeActivity.Sum(x => x.Requests));
        Assert.Equal(2, report.ByDay.Sum(x => x.Requests));
        Assert.All(report.Entries, x => Assert.True(x.Estimated));
        Assert.Equal(sent.Bytes, report.Summary.RequestBytes);
        Assert.Equal(0, report.Summary.ResponseBytes);
        Assert.Contains(report.Entries, e => e.RequestBytes == 0);
    }

    [Fact]
    public async Task InterruptedWriteCountsOneUpperBoundAndDoesNotRetryInline()
    {
        await ProbeAsync();
        _endpoint.InterruptUpload = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync());
        var row = Assert.Single((await ReportAsync()).Entries);
        Assert.True(row.Estimated);
        Assert.Equal(_endpoint.AttemptLength, row.RequestBytes);
        Assert.True(row.RequestBytes > 0);
        Assert.Equal(0, row.ResponseBytes);
        Assert.Contains("upper bound", row.Basis);
    }

    [Fact]
    public async Task CancellationAfterWritingTheBodyStillRecordsTheAttempt()
    {
        await ProbeAsync();
        using var source = new CancellationTokenSource();
        _endpoint.AfterWrite = source.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PostAsync(ct: source.Token));
        var sent = Assert.Single(_endpoint.Posts);
        var row = Assert.Single((await ReportAsync()).Entries);
        Assert.True(row.Estimated);
        Assert.Equal(sent.Bytes, row.RequestBytes);
        Assert.Equal(0, row.ResponseBytes);
    }

    [Fact]
    public async Task RejectionOnAnotherServerDoesNotDisableNegotiation()
    {
        await ProbeAsync();
        _endpoint.PackedStatus = HttpStatusCode.NotFound;
        using var first = await PostAsync();
        _config.Transcription.OpenAiBaseUrl = "https://replacement.example.test/v1";
        _endpoint.PackedStatus = HttpStatusCode.OK;
        await _health.ProbeAsync(CancellationToken.None);
        using var second = await PostAsync();
        Assert.Equal(new[] { PackedPath, RawPath, PackedPath }, _endpoint.Posts.Select(p => p.Path));
    }

    [Fact]
    public async Task FailedHealthProbeDisablesPackingUntilFreshSuccess()
    {
        await ProbeAsync();
        _endpoint.Health = """{"ok":false}""";
        await _health.ProbeAsync(CancellationToken.None);
        using var first = await PostAsync();
        _endpoint.Health = Ready;
        await _health.ProbeAsync(CancellationToken.None);
        using var second = await PostAsync();
        Assert.Equal(new[] { RawPath, PackedPath }, _endpoint.Posts.Select(p => p.Path));
    }

    [Fact]
    public async Task CancellationBeforeSendDoesNotCreateAPhantomAttempt()
    {
        await ProbeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PostAsync(ct: new CancellationToken(true)));
        Assert.Empty(_endpoint.Posts);
        Assert.Empty((await ReportAsync()).Entries);
    }

    [Fact]
    public void HttpStatusTakesPrecedenceOverNestedExceptions()
    {
        var socket = new SocketException((int)SocketError.ConnectionReset);
        Assert.True(EnginePipeline.IsTransientRemoteFailure(new HttpRequestException("offline", socket)));
        Assert.True(EnginePipeline.IsTransientRemoteFailure(new TaskCanceledException("deadline", new TimeoutException())));
        Assert.True(EnginePipeline.IsTransientRemoteFailure(new HttpRequestException("busy", socket, HttpStatusCode.ServiceUnavailable)));
        Assert.False(EnginePipeline.IsTransientRemoteFailure(new HttpRequestException("bad", socket, HttpStatusCode.BadRequest)));
        Assert.False(EnginePipeline.IsTransientRemoteFailure(new FileNotFoundException()));
    }

    private sealed class InterruptedStream : MemoryStream
    {
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromException(new IOException("Disconnected while writing"));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromException(new IOException("Disconnected while writing"));
    }

    private sealed class Endpoint : HttpMessageHandler, IHttpClientFactory
    {
        public string Health { get; set; } = Ready;
        public HttpStatusCode PackedStatus { get; set; } = HttpStatusCode.OK;
        public bool FailBeforeSend { get; set; }
        public bool InterruptUpload { get; set; }
        public long AttemptLength { get; private set; }
        public bool FailAfterSend { get; set; }
        public Action? AfterWrite { get; set; }
        public List<(string Path, byte[] Audio, int Bytes, string? MediaType)> Posts { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer test-token", request.Headers.Authorization?.ToString());
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/health", path);
                return new HttpResponseMessage { Content = new StringContent(Health) };
            }
            if (FailBeforeSend)
                throw new HttpRequestException("Cannot connect", new SocketException((int)SocketError.NetworkDown));

            Assert.Equal(HttpMethod.Post, request.Method);
            var form = request.Content!;
            var boundary = form.Headers.ContentType!.Parameters.Single(x => x.Name == "boundary").Value!.Trim('"');
            var declared = form.Headers.ContentLength;
            if (InterruptUpload)
            {
                AttemptLength = declared!.Value;
                using var stream = new InterruptedStream();
                await form.CopyToAsync(stream, ct);
            }
            var raw = await form.ReadAsByteArrayAsync(ct);
            Assert.Equal(declared, raw.LongLength);
            var reader = new MultipartReader(boundary, new MemoryStream(raw));
            var file = await reader.ReadNextSectionAsync(ct);
            using var bytes = new MemoryStream();
            await file!.Body.CopyToAsync(bytes, ct);
            var model = await reader.ReadNextSectionAsync(ct);
            using var text = new StreamReader(model!.Body);
            Assert.Equal("small", await text.ReadToEndAsync(ct));
            Assert.Null(await reader.ReadNextSectionAsync(ct));
            Posts.Add((path, bytes.ToArray(), raw.Length, file.ContentType));
            AfterWrite?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (FailAfterSend)
                throw new HttpRequestException("Lost response", new IOException());
            return new HttpResponseMessage(path == PackedPath ? PackedStatus : HttpStatusCode.OK)
            {
                Content = new StringContent(Reply, Encoding.UTF8, "application/json")
            };
        }
    }
}
