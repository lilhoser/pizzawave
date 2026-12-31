using Microsoft.Extensions.Logging.Abstractions;

namespace pizzad.Tests;

public sealed class RemoteBandwidthEstimatorServiceTests
{
    [Fact]
    public async Task Report_UsesPersistedTranscriptionLedger()
    {
        using var temp = new TempStore();
        var config = temp.CreateConfig(remoteTranscription: true);
        var database = new EngineDatabase(config, NullLogger<EngineDatabase>.Instance);
        await database.InitializeAsync(CancellationToken.None);
        var service = new RemoteBandwidthEstimatorService(config, database, NullLogger<RemoteBandwidthEstimatorService>.Instance);
        var endpoint = $"{config.Transcription.OpenAiBaseUrl}/audio/transcriptions";
        await service.RecordTranscriptionAttemptAsync(123, DateTime.UtcNow.AddMinutes(-1), endpoint,
            2301, 117, "wav, HTTP 200", false, CancellationToken.None);

        var report = await service.BuildReportAsync(
            DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
            DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            CancellationToken.None);

        Assert.Equal("sqlite:remote_bandwidth_usage", report.Ledger);
        Assert.Equal(1, report.Summary.Requests);
        Assert.Equal(2301, report.Summary.RequestBytes);
        Assert.Equal(117, report.Summary.ResponseBytes);
        Assert.Contains(report.ByActivity, row => row.Activity == "remote transcription");
        Assert.Contains(report.Entries, row => row.Activity == "remote transcription" && row.Endpoint.Contains("/audio/transcriptions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AttemptUsesItsOwnDestinationAndIncludesTheFinalSecond()
    {
        using var temp = new TempStore();
        var config = temp.CreateConfig(remoteTranscription: false);
        var db = new EngineDatabase(config, NullLogger<EngineDatabase>.Instance);
        await db.InitializeAsync(CancellationToken.None);
        var ledger = new RemoteBandwidthEstimatorService(config, db, NullLogger<RemoteBandwidthEstimatorService>.Instance);
        var end = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;
        var time = DateTimeOffset.FromUnixTimeSeconds(end).AddMilliseconds(850).UtcDateTime;
        await ledger.RecordTranscriptionAttemptAsync(1, time, "https://remote.example/v1/upload?test=secret",
            100, 5, "wav", false, CancellationToken.None);
        await ledger.RecordTranscriptionAttemptAsync(2, time, "http://[::1]/v1/upload",
            200, 10, "wav", false, CancellationToken.None);
        var report = await ledger.BuildReportAsync(end - 5, end, CancellationToken.None);
        Assert.Equal(105, report.Summary.TotalBytes);
        Assert.Equal("https://remote.example/v1/upload", Assert.Single(report.Entries).Endpoint);
        Assert.Empty((await ledger.BuildReportAsync(end + 1, end + 2, CancellationToken.None)).Entries);
    }

    [Fact]
    public async Task LmUsage_WriteAddsRemoteAiBandwidthLedgerRow()
    {
        using var temp = new TempStore();
        var config = temp.CreateConfig(remoteTranscription: false);
        var database = new EngineDatabase(config, NullLogger<EngineDatabase>.Instance);
        await database.InitializeAsync(CancellationToken.None);
        await database.AddLmUsageAsync(new TokenUsageEntryDto(
            0,
            DateTime.UtcNow,
            "automatic insights",
            "chat.completions",
            true,
            string.Empty,
            "http://203.0.113.200:1234/v1/chat/completions",
            "test-model",
            "test-model",
            "stop",
            200,
            1200,
            300,
            80,
            380), CancellationToken.None);
        var service = new RemoteBandwidthEstimatorService(config, database, NullLogger<RemoteBandwidthEstimatorService>.Instance);

        var report = await service.BuildReportAsync(
            DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
            DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            CancellationToken.None);

        Assert.Equal(1, report.Summary.Requests);
        Assert.Equal(1200, report.Summary.RequestBytes);
        Assert.Contains(report.ByActivity, row => row.Activity == "AI insights");
        Assert.Contains(report.Entries, row => row.Activity == "AI insights" && row.Endpoint.Contains("203.0.113.200", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Report_UsesCompleteWindowWithServerPagedEntries()
    {
        using var temp = new TempStore();
        var config = temp.CreateConfig(remoteTranscription: false);
        var database = new EngineDatabase(config, NullLogger<EngineDatabase>.Instance);
        await database.InitializeAsync(CancellationToken.None);
        var now = DateTime.UtcNow;
        for (var index = 0; index < 35; index++)
        {
            await database.UpsertRemoteBandwidthUsageAsync(new RemoteBandwidthUsageRecordDto(
                $"test:{index}",
                now.AddMinutes(-index),
                index % 2 == 0 ? "remote transcription" : "AI insights",
                "http://remote.example/v1",
                1000 + index,
                100,
                1100 + index,
                "test estimate",
                true,
                false), CancellationToken.None);
        }
        var service = new RemoteBandwidthEstimatorService(config, database, NullLogger<RemoteBandwidthEstimatorService>.Instance);

        var report = await service.BuildReportAsync(
            new DateTimeOffset(now.AddHours(-2)).ToUnixTimeSeconds(),
            new DateTimeOffset(now.AddMinutes(1)).ToUnixTimeSeconds(),
            CancellationToken.None,
            page: 2,
            pageSize: 10);

        Assert.Equal(35, report.Summary.Requests);
        Assert.Equal(35, report.EntryTotal);
        Assert.Equal(2, report.EntryPage);
        Assert.Equal(10, report.Entries.Count);
        Assert.Equal(35, report.ByTimeActivity.Sum(row => row.Requests));
        Assert.Equal(2, report.ByActivity.Count);
    }

    private sealed class TempStore : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pizzawave-test-" + Guid.NewGuid().ToString("N"));

        public EngineConfig CreateConfig(bool remoteTranscription)
        {
            Directory.CreateDirectory(_root);
            return new EngineConfig
            {
                Storage = new StorageConfig
                {
                    DatabasePath = Path.Combine(_root, "pizzad.db"),
                    AudioRoot = Path.Combine(_root, "audio")
                },
                Transcription = new TranscriptionConfig
                {
                    Provider = remoteTranscription ? "remote-faster-whisper" : "none",
                    OpenAiBaseUrl = remoteTranscription ? "http://203.0.113.200:8000/v1" : "http://localhost:8000/v1",
                    OpenAiModel = "whisper-1"
                },
                AiInsights = new AiInsightsConfig
                {
                    OpenAiBaseUrl = "http://203.0.113.200:1234/v1"
                }
            };
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, true);
            }
            catch
            {
                // Best effort cleanup for Windows file handles.
            }
        }
    }
}
