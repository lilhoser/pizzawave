using System.Text.Json;
using System.Text;

namespace pizzad;

public sealed record RadioHealthException(string Id, string Severity, string Capability,
    string Summary, DateTime FirstObservedAt, DateTime ObservedAt, string? CauseRef = null,
    string? Impact = null, string? Evidence = null, string? RecommendedAction = null, string? DetailsUrl = null);
public sealed record RadioHealthCoverage(int Required, int Observed, IReadOnlyList<string> Missing);
public sealed record RadioHealthProtection(string State, string Summary,
    DateTime? ObservedAt, string RecoveryTest);
public sealed record RadioPipelineEvidence(DateTime ObservedAt, int WindowMinutes,
    long CallsReceived, long CallsTranscribed, long AwaitingTranscription,
    bool IngestPaused, bool CaptureStale, DateTime? LastLiveCallAt,
    string IncidentStatus, long AwaitingIncidentAnalysis, DateTime? LatestAnalyzedCallAt,
    int AiWindowMinutes, int AiRequests, int AiFailures)
{
    public string CaptureStatus { get; init; } = "unknown";
    public DateTime? CaptureStartedAt { get; init; }
    public string IngestStateStatus { get; init; } = "unknown";
    public DateTime? IngestPausedAt { get; init; }
    public DateTime? AiLastSuccessAt { get; init; }
    public DateTime? AiLmlinkProbeAt { get; init; }
    public bool? AiLmlinkProbeOk { get; init; }
}
public sealed record RadioOpenFinding(string Title, string Severity, string Activity,
    DateTime? LastSeenAt, string DetailsUrl);
public sealed record RadioHealthSummary(int SchemaVersion, string AorId, string ReportId,
    DateTime GeneratedAt, DateTime ValidUntil, string Condition, string Confidence,
    string Impact, RadioHealthCoverage Coverage, int ExceptionCount,
    IReadOnlyList<RadioHealthException> Exceptions, RadioHealthProtection Protection,
    string DetailsUrl)
{
    public RadioPipelineEvidence? Pipeline { get; init; }
    public int OpenFindingCount { get; init; }
    public IReadOnlyList<RadioOpenFinding> OpenFindings { get; init; } = [];
    public const string DefaultTopicPrefix = "pizzawave/health/v1/aor/radio";
    public const int MaxPayloadBytes = 4096;
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public byte[] Serialize()
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
        if (payload.Length > MaxPayloadBytes)
            throw new InvalidOperationException("Radio summary exceeds the payload limit.");
        return payload;
    }
}

/// <summary>Projects the existing Recommendations assessment; no new anomaly thresholds.</summary>
public sealed class RadioHealthAssessment
{
    private readonly Dictionary<string, DateTime> _firstObserved = new(StringComparer.Ordinal);
    public static string RecommendationsUrl
    {
        get
        {
            const string path = "/?page=system&tab=recommendations";
            var configuredOrigin = Environment.GetEnvironmentVariable("PIZZAD_PUBLIC_ORIGIN");
            return Uri.TryCreate(configuredOrigin, UriKind.Absolute, out var origin) &&
                   (origin.Scheme is "http" or "https") && origin.UserInfo.Length == 0
                ? origin.GetLeftPart(UriPartial.Authority) + path
                : path;
        }
    }

    public RadioHealthSummary Assess(SystemRecommendationsDto source, DateTime now, HealthDto? health = null,
        RadioAiCompletionEvidence? ai = null)
    {
        var missing = new List<string> { "radio-receiver" };
        var current = now - source.GeneratedAtUtc <= TimeSpan.FromMinutes(6)
            && source.GeneratedAtUtc - now <= TimeSpan.FromSeconds(30);
        if (!current) missing.Add("recorder-pipeline");
        var candidates = current ? source.Items.Where(IsEscalation)
            .OrderByDescending(item => item.Severity == "critical")
            .ThenBy(item => item.Id, StringComparer.Ordinal).ToArray() : [];
        var ids = candidates.Select(item => Identity(item.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var resolved in _firstObserved.Keys.Except(ids).ToArray()) _firstObserved.Remove(resolved);
        foreach (var id in ids) _firstObserved.TryAdd(id, now);
        var exceptions = candidates.Take(3).Select(item =>
        {
            var id = Identity(item.Id);
            var first = _firstObserved[id];
            var link = item.FindingId is > 0 and <= 9007199254740991
                ? RecommendationsUrl + "&finding=" + item.FindingId : RecommendationsUrl;
            return new RadioHealthException(id, item.Severity, "Primary analysis pipeline",
                "Primary: " + Bounded(item.Title, 120), first, source.GeneratedAtUtc,
                Impact: Consequence(item.Id),
                Evidence: $"Active {item.Severity} System recommendation. {Bounded(item.EvidenceWindow, 72)}.",
                RecommendedAction: "Open the finding in System / Recommendations for its diagnosis and recommended action.",
                DetailsUrl: link);
        }).ToArray();
        var open = current ? source.Items.Where(item => IsPipelineProblem(item)
            && item.ActivityState == "active"
            && item.Severity is "high" or "critical" or "medium"
            && item.WorkflowStatus is not ("known_issue" or "resolved" or "dismissed"))
            .OrderByDescending(item => item.Severity == "critical")
            .ThenByDescending(item => item.Severity == "high").ThenBy(item => item.Id).ToArray() : [];
        var evidence = health != null && now - health.ServerTimeUtc <= TimeSpan.FromMinutes(2)
            && health.ServerTimeUtc - now <= TimeSpan.FromSeconds(30)
            ? new RadioPipelineEvidence(health.ServerTimeUtc, health.ThroughputWindowMinutes,
                health.RecentCallsIngested, health.RecentCallsTranscribed, health.PendingTranscriptions,
                health.Ingest.Paused, health.LiveTrActivity.Stale, health.LiveTrActivity.LastLiveCallUtc,
                health.IncidentAnalysisQueueHealth.Status is "ok" or "degraded" or "unknown"
                    ? health.IncidentAnalysisQueueHealth.Status : "unknown",
                health.IncidentAnalysisQueueHealth.PendingCalls, health.IncidentAnalysisQueueHealth.LatestCompletedCallUtc,
                health.AiCompletionHealth.WindowMinutes, health.AiCompletionHealth.Requests, health.AiCompletionHealth.Failures)
            {
                CaptureStatus = health.LiveTrActivity.Status is "ok" or "warming" or "stale" or "fault" or "stopped"
                    ? health.LiveTrActivity.Status : "unknown",
                CaptureStartedAt = health.LiveTrActivity.StartedAtUtc > DateTime.UnixEpoch
                    ? health.LiveTrActivity.StartedAtUtc : null,
                IngestStateStatus = health.Ingest.StateStatus,
                IngestPausedAt = health.Ingest.PausedAtUtc,
                AiLastSuccessAt = ai?.LastSuccessAt,
                AiLmlinkProbeAt = ai?.ProbeAt,
                AiLmlinkProbeOk = ai?.ProbeOk
            }
            : null;
        var report = new RadioHealthSummary(1, "radio", Guid.NewGuid().ToString("N"), now,
            now.AddMinutes(15), exceptions.Length > 0 ? "degraded" : "unknown", "partial",
            exceptions.Length > 0 ? exceptions[0].Impact!
                : current ? "No active High or Critical pipeline problems reported on Primary. radio-receiver is not assessed."
                : "Primary pipeline assessment is not current; operation cannot be assessed.",
            new RadioHealthCoverage(2, 2 - missing.Count, missing), candidates.Length, exceptions,
            new RadioHealthProtection("unknown", "Backup destination evidence is not connected", null, "unknown"),
            RecommendationsUrl)
        {
            Pipeline = evidence,
            OpenFindingCount = open.Length,
            OpenFindings = open.Take(3).Select(item => new RadioOpenFinding(Bounded(item.Title, 72),
                item.Severity, item.ActivityState == "quiet" ? "dormant" : "active",
                DateTime.TryParse(item.LastSeenUtc, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal, out var seen) ? seen : null,
                item.FindingId is > 0 and <= 9007199254740991
                    ? RecommendationsUrl + "&finding=" + item.FindingId : RecommendationsUrl)).ToArray()
        };
        while (JsonSerializer.SerializeToUtf8Bytes(report, RadioHealthSummary.JsonOptions).Length
            > RadioHealthSummary.MaxPayloadBytes && report.OpenFindings.Count > 0)
            report = report with { OpenFindings = report.OpenFindings.Take(report.OpenFindings.Count - 1).ToArray() };
        // Keep the highest-priority exception and pipeline evidence within the same wire cap.
        // ExceptionCount still names the complete assessment; details remain at the source URL.
        while (JsonSerializer.SerializeToUtf8Bytes(report, RadioHealthSummary.JsonOptions).Length
            > RadioHealthSummary.MaxPayloadBytes && report.Exceptions.Count > 1)
            report = report with { Exceptions = report.Exceptions.Take(report.Exceptions.Count - 1).ToArray() };
        return report;
    }

    public static bool IsEscalation(SystemRecommendationDto item)
        => IsPipelineProblem(item) && item.Severity is "high" or "critical"
            && item.ActivityState == "active"
            && item.WorkflowStatus is not ("known_issue" or "resolved" or "dismissed")
            ;

    private static bool IsPipelineProblem(SystemRecommendationDto item)
        => item.Kind == "problem" && !item.Id.StartsWith("tr-rf-", StringComparison.Ordinal)
            && item.Target.SubTab != "rf"
            && !(item.Target.TopTab == "tr" && item.Target.SubTab == "metrics");

    private static string Consequence(string id) => id switch
    {
        "receiver-primary-stale" => "Alternate packets are arriving without recent primary input. Calls may be missing.",
        "ingest-paused" or "tr-live-silent" => "New live calls may not enter the analysis pipeline.",
        "queue-pressure" or "remote-transcription-unavailable" => "Transcripts and downstream incident information may be delayed.",
        "ai-generation-health" => "Incident creation or updates may be incomplete or delayed.",
        "qdrant-unreachable" => "Incident analysis may use weaker matching while retrieval is unavailable.",
        "remote-transcription-bandwidth-critical" => "Transcription traffic may impair the remote link and pipeline dependencies.",
        "tr-resource-pressure" => "Capture resource pressure may interrupt delivery of new calls to analysis.",
        _ => "PizzaWave reports a High or Critical operational problem; review its finding for the effect on analysis."
    };

    private static string Identity(string id) => "radio:recommendation:" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..16];

    private static string Bounded(string text, int limit)
    {
        var result = new StringBuilder();
        var bytes = 0;
        foreach (var rune in text.Trim().EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (bytes + rune.Utf8SequenceLength > limit) break;
            result.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }
        return result.ToString();
    }
}

public sealed class RadioHealthSummaryService(SystemRecommendationService recommendations, HealthStatusService health,
    RadioAiCompletionMonitor ai)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly RadioHealthAssessment _assessment = new();
    private RadioHealthSummary? _cached;
    private bool _cachedFromPublisher;

    public async Task<RadioHealthSummary> GetAsync(CancellationToken ct, bool allowProbe = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached != null && (!allowProbe || _cachedFromPublisher)
                && DateTime.UtcNow - _cached.GeneratedAt < TimeSpan.FromSeconds(60)) return _cached;
            var source = await recommendations.BuildAsync(ct);
            var evidence = await health.GetAsync(ct);
            var completion = await ai.GetAsync(DateTime.UtcNow, allowProbe, ct);
            _cached = _assessment.Assess(source, DateTime.UtcNow, evidence, completion);
            _cachedFromPublisher = allowProbe;
            return _cached;
        }
        finally { _gate.Release(); }
    }
}
