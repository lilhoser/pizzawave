using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace pizzad.Tests;

public sealed class ProRfAnalysisTests
{
    private const string SystemName = "synthetic-site";
    private const string ProLog = """
        [2026-07-01 12:00:00.000] (info) [synthetic-site] 851.0125 MHz 39.6 msg/sec
        [2026-07-01 12:00:01.000] (info) [synthetic-site] Starting P25 Phase 2 Recorder
        [2026-07-01 12:00:02.000] (info) [synthetic-site] Starting P25 Recorder
        [2026-07-01 12:00:03.000] (info) [synthetic-site] Concluding Recorded Call
        [2026-07-01 12:00:04.000] (info) [synthetic-site] Call not saved - no audio
        [2026-07-01 12:00:05.000] (info) [synthetic-site] Call not saved - encrypted
        """;

    [Fact]
    public void BuildSample_CountsClassicAndProCallOutcomes()
    {
        const string classicLog = """
            [2026-07-01 12:01:00.000] (info) [synthetic-site] Starting P25 Recorder
            [2026-07-01 12:01:01.000] (info) [synthetic-site] Concluding Recorded Call
            [2026-07-01 12:01:02.000] (info) [synthetic-site] No Transmissions were recorded!
            """;
        var start = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        var sample = TrHealthCollector.BuildSample(SystemName, start, start.AddMinutes(5), ProLog + "\n" + classicLog);

        Assert.Equal(3, sample.CallsStarted);
        Assert.Equal(3, sample.CallsConcluded);
        Assert.Equal(2, sample.NoTxRecorded);
        Assert.Equal(1, sample.CcSummaryDecodeLines);
        Assert.Equal(39.6, sample.CcSummaryAvgDecodeRate, precision: 2);
    }

    [Fact]
    public async Task ShortWindow_ReadsOnlyMissingEvidenceWithoutWritingOrDoubleCounting()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pizzawave-pro-gap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var config = new EngineConfig
            {
                Storage = new StorageConfig { DatabasePath = Path.Combine(root, "pizzad.db"), AudioRoot = Path.Combine(root, "audio") },
                TrunkRecorder = new TrunkRecorderConfig { LogServiceName = "example-pro", HealthWindowMinutes = 5 }
            };
            var ct = CancellationToken.None;
            var database = new EngineDatabase(config, NullLogger<EngineDatabase>.Instance);
            await database.InitializeAsync(ct);
            var start = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
            var from = start.ToUnixTimeSeconds();
            var to = from + 1800;
            await database.InsertHealthSampleAsync(TrHealthCollector.BuildSample(
                SystemName, start.UtcDateTime, start.AddMinutes(5).UtcDateTime, ProLog), ct);
            // An existing global row must not hide a missing system bucket.
            await database.InsertHealthSampleAsync(TrHealthCollector.BuildSample(
                "global", start.AddMinutes(5).UtcDateTime, start.AddMinutes(10).UtcDateTime, ""), ct);
            string Message(int seconds, string text) =>
                $"[{start.AddSeconds(seconds).LocalDateTime:yyyy-MM-dd HH:mm:ss.ffffff}] (info) [{SystemName}] {text}";
            var journal = string.Join('\n', new[]
            {
                Message(-1, "Call not saved - no audio"),
                Message(60, "851.0125 MHz 0 msg/sec"), // Already stored; prefer the persisted value.
                Message(300, "851.0125 MHz 39.6 msg/sec"),
                Message(301, "Call not saved - no audio"),
                Message(1799, "851.0125 MHz 39.6 msg/sec"),
                Message(1800, "Call not saved - no audio")
            });
            var service = new TrHealthTroubleshootService(config, database,
                new TrConfigService(config, NullLogger<TrConfigService>.Instance),
                NullLogger<TrHealthTroubleshootService>.Instance, (_, _, _) => Task.FromResult(journal));
            var result = await service.BuildRfAnalysisAsync(SystemName, from, to, ct);
            TrHealthMetricDto Metric(string name) => Assert.Single(result.Metrics, row => row.Metric == name);
            Assert.Equal("3", Metric("Health rows").Value);
            Assert.Contains("2 buckets read directly", Metric("Health rows").Notes);
            Assert.Equal("2", Metric("No transmissions").Value);
            Assert.Equal($"{39.6:F2} msg/sec", Metric("CC summary decode rate").Value);
            Assert.Contains("Too few samples", Metric("CC summary decode rate").Notes);
            Assert.False(Metric("CC summary decode rate").IsIssue);
            Assert.Equal(2, (await database.ListHealthSamplesAsync(from, to, ct)).Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BuildRfAnalysisAsync_UsesScopedProOutcomesAndSameWindowResourceMetrics()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pizzawave-pro-rf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var config = new EngineConfig
            {
                Storage = new StorageConfig { DatabasePath = Path.Combine(root, "pizzad.db"), AudioRoot = Path.Combine(root, "audio") },
                TrunkRecorder = new TrunkRecorderConfig { ConfigPath = Path.Combine(root, "missing-config.json"), LogServiceName = "trunk-recorder" }
            };
            var ct = CancellationToken.None;
            var database = new EngineDatabase(config, NullLogger<EngineDatabase>.Instance);
            await database.InitializeAsync(ct);

            var start = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 6; i++)
            {
                var bucketStart = start.AddMinutes(i * 5).UtcDateTime;
                var bucketEnd = bucketStart.AddMinutes(5);
                await database.InsertHealthSampleAsync(TrHealthCollector.BuildSample(SystemName, bucketStart, bucketEnd, ProLog), ct);
                await database.InsertHealthSampleAsync(TrHealthCollector.BuildSample("global", bucketStart, bucketEnd, ProLog) with
                {
                    TrCpuPercent = 42,
                    TrRssMb = 640,
                    HostTempC = 51.5,
                    NoTxRecorded = 20
                }, ct);
            }
            await database.InsertHealthSampleAsync(new TrHealthSampleDto
            {
                Scope = "global",
                WindowStartUtc = start.AddMinutes(-5).UtcDateTime,
                WindowEndUtc = start.UtcDateTime,
                TrCpuPercent = 99,
                TrRssMb = 1500,
                HostTempC = 80
            }, ct);

            var service = new TrHealthTroubleshootService(
                config,
                database,
                new TrConfigService(config, NullLogger<TrConfigService>.Instance),
                NullLogger<TrHealthTroubleshootService>.Instance,
                (_, _, _) => Task.FromResult(string.Empty));
            var result = await service.BuildRfAnalysisAsync(SystemName, start.ToUnixTimeSeconds(), start.AddMinutes(30).ToUnixTimeSeconds(), ct);

            TrHealthMetricDto Metric(string name) => Assert.Single(result.Metrics, metric => metric.Metric == name);

            Assert.Contains($"CC summary average {39.6:F2} msg/sec", result.Summary, StringComparison.Ordinal);
            Assert.Equal("6", Metric("Health rows").Value);
            Assert.Equal("12", Metric("P25 recorder starts").Value);
            Assert.Equal("12", Metric("Concluded calls").Value);
            Assert.Equal("6", Metric("No transmissions").Value);
            Assert.Equal($"{50.0:F2}% of concluded calls.", Metric("No transmissions").Notes);
            Assert.Equal("42%", Metric("TR CPU max").Value);
            Assert.Equal("640 MB", Metric("TR RSS max").Value);
            Assert.Equal($"{51.5:F1} C", Metric("Host temp max").Value);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
