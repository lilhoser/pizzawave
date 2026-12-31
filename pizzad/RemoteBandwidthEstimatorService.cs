namespace pizzad;

public sealed class RemoteBandwidthEstimatorService
{
    private readonly EngineConfig _config;
    private readonly EngineDatabase _database;

    public RemoteBandwidthEstimatorService(EngineConfig config, EngineDatabase database, ILogger<RemoteBandwidthEstimatorService> logger)
    {
        _config = config;
        _database = database;
    }

    public async Task<RemoteBandwidthReportDto> BuildReportAsync(long start, long end, CancellationToken ct, int page = 1, int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 100);
        var startUtc = DateTimeOffset.FromUnixTimeSeconds(start).UtcDateTime;
        var endUtc = DateTimeOffset.FromUnixTimeSeconds(end).UtcDateTime;
        var rangeSeconds = Math.Max(1, end - start);
        var bucketSeconds = rangeSeconds <= 24 * 3600 ? 3600 : rangeSeconds <= 48 * 3600 ? 2 * 3600 : 6 * 3600;
        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var summary = await _database.SummarizeRemoteBandwidthAsync(startUtc, endUtc, ct);
        var monthlySummary = await _database.SummarizeRemoteBandwidthAsync(monthStart, DateTime.UtcNow, ct);
        var allTimeSummary = await _database.SummarizeRemoteBandwidthAsync(null, null, ct);
        var byDay = await _database.ListRemoteBandwidthDayBucketsAsync(startUtc, endUtc, ct);
        var byActivity = await _database.ListRemoteBandwidthActivityBucketsAsync(startUtc, endUtc, ct);
        var byTimeActivity = await _database.ListRemoteBandwidthTimeActivityBucketsAsync(startUtc, endUtc, bucketSeconds, ct);
        var entryTotal = await _database.CountRemoteBandwidthEntriesAsync(startUtc, endUtc, ct);
        var entries = await _database.ListRemoteBandwidthEntriesAsync(startUtc, endUtc, page, pageSize, ct);
        var missingAudio = summary.MissingAudioFiles;
        var notes = Notes(missingAudio);

        return new RemoteBandwidthReportDto(
            "sqlite:remote_bandwidth_usage",
            start,
            end,
            bucketSeconds,
            RemoteHost(),
            TranscriptionEndpoint(),
            AiEndpoint(),
            ShouldIncludeRemoteTranscription(),
            notes,
            summary,
            monthlySummary,
            allTimeSummary,
            byDay,
            byActivity,
            byTimeActivity,
            entries,
            page,
            pageSize,
            entryTotal);
    }

    public async Task<RemoteBandwidthUsageSnapshotDto> BuildUsageSnapshotAsync(long start, long end, CancellationToken ct)
    {
        var startUtc = DateTimeOffset.FromUnixTimeSeconds(start).UtcDateTime;
        var endUtc = DateTimeOffset.FromUnixTimeSeconds(end).UtcDateTime;
        var summary = await _database.SummarizeRemoteBandwidthAsync(startUtc, endUtc, ct);
        var byActivity = await _database.ListRemoteBandwidthActivityBucketsAsync(startUtc, endUtc, ct);
        return new RemoteBandwidthUsageSnapshotDto(
            RemoteHost(),
            TranscriptionEndpoint(),
            AiEndpoint(),
            ShouldIncludeRemoteTranscription(),
            Notes(summary.MissingAudioFiles),
            summary,
            byActivity);
    }

    public Task RecordTranscriptionAttemptAsync(long callId, DateTime startedAtUtc, string endpoint,
        long requestBytes, long responseBytes, string basis, bool estimated, CancellationToken ct)
    {
        // The uploader already verified the provider. The active settings may
        // have changed since this request began.
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || IsLocalHost(uri.Host))
            return Task.CompletedTask;

        // Distinguish transport attempts (including settings tests and fallback)
        // from legacy per-call estimates. Never replace the history of a retry.
        var usage = new RemoteBandwidthUsageRecordDto(
            $"transcription-attempt:{callId}:{Guid.NewGuid():N}",
            // Reports take inclusive Unix seconds. Preserve that granularity.
            startedAtUtc.AddTicks(-(startedAtUtc.Ticks % TimeSpan.TicksPerSecond)),
            "remote transcription",
            uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped),
            requestBytes,
            responseBytes,
            requestBytes + responseBytes,
            basis,
            estimated,
            false);
        return _database.UpsertRemoteBandwidthUsageAsync(usage, ct);
    }

    private bool ShouldIncludeRemoteTranscription() =>
        string.Equals(_config.Transcription.Provider, "remote-faster-whisper", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(TranscriptionEndpoint()) &&
        !IsLocalHost(Host(TranscriptionEndpoint()));

    private string RemoteHost()
    {
        var aiHost = Host(AiEndpoint());
        if (!string.IsNullOrWhiteSpace(aiHost) && !IsLocalHost(aiHost))
            return aiHost;
        if (_config.AiInsights.ExecutionMode is "remote" or "lmlink")
            return _config.AiInsights.ExecutionMode;
        var transcriptionHost = Host(TranscriptionEndpoint());
        return IsLocalHost(transcriptionHost) ? string.Empty : transcriptionHost;
    }

    private string AiEndpoint() => string.IsNullOrWhiteSpace(_config.AiInsights.OpenAiBaseUrl)
        ? _config.Transcription.OpenAiBaseUrl
        : _config.AiInsights.OpenAiBaseUrl;

    private string TranscriptionEndpoint() => _config.Transcription.OpenAiBaseUrl ?? string.Empty;

    private static string Host(string endpoint)
    {
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return uri.Host;
        return string.Empty;
    }

    private static bool IsLocalHost(string host) =>
        string.IsNullOrWhiteSpace(host) ||
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("::1", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("[::1]", StringComparison.OrdinalIgnoreCase);

    private string Notes(int missingAudio)
    {
        var notes = new List<string>
        {
            "The ledger counts application payloads. HTTP headers, TLS, packet overhead and network retransmissions are excluded.",
            "New remote transcription rows count multipart uploads and response bodies per attempt, including retries and settings tests. Zero-byte attempts count as requests. Interrupted writes use an upper bound and incomplete responses may be missing. Older rows retain their original estimates.",
            "AI responses are estimated from completion tokens. Requests predating the ledger are unavailable."
        };
        if (!ShouldIncludeRemoteTranscription())
            notes.Add("The current provider or loopback address disables new remote transcription entries. Historical records remain in the totals.");
        if (IsLocalHost(Host(AiEndpoint())) && _config.AiInsights.ExecutionMode is not ("remote" or "lmlink"))
            notes.Add("AI insight rows are not included because the current AI endpoint is local/loopback, not the remote RTX host.");
        else if (_config.AiInsights.ExecutionMode is "remote" or "lmlink")
            notes.Add("AI insight rows are included because AI execution mode is remote/lmlink, even if the local endpoint is a relay.");
        if (missingAudio > 0)
            notes.Add($"{missingAudio:N0} selected-range transcription call(s) had missing audio files.");
        return string.Join(" ", notes);
    }
}
