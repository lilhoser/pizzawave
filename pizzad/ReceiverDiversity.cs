using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace pizzad;

public sealed record ReceiverDiversityOptions
{
    public string Mode { get; init; } = "off";
    public string SystemShortName { get; init; } = "";
    public int SystemNumber { get; init; } = -1;
    public int AlternatePort { get; init; }
}

public sealed record ReceiverDiversityHealth(
    string Mode, string Status, bool Listening,
    DateTime? LastPrimaryUtc, DateTime? LastAlternateUtc, DateTime? LastMatchUtc,
    long PrimaryPackets, long AlternatePackets, long PrimaryEvidence, long AlternateEvidence,
    long Matched, long DamagedPrimaries, long WouldReplace, long Selected, long Ambiguous,
    long PressureBypasses, long Overflows, long RejectedAlternate, long UnpairedCleanAlternate,
    long DuplicatePrimary, long DeliveryErrors, int PendingBytes)
{
    public SystemRecommendationDto? Recommendation()
    {
        if (Status is "ok" or "warming" or "quiet") return null;
        var primaryMissing = Status == "primary_stale";
        var title = Status switch
        {
            "invalid" => "Receiver diversity configuration is invalid",
            "unavailable" => "Alternate receiver input is unavailable",
            "bypass" => "Receiver selection is temporarily bypassed",
            "clock" => "Receiver timestamps need verification",
            "primary_stale" => "Only the alternate receiver has recent activity",
            "alternate_stale" => "Only the primary receiver has recent activity",
            _ => "Receiver pair has no recent verified match"
        };
        return new SystemRecommendationDto(primaryMissing ? "receiver-primary-stale" : "receiver-diversity",
            "pizzad", primaryMissing ? "high" : "medium", title,
            $"Primary input {LastPrimaryUtc:O}. Alternate input {LastAlternateUtc:O}. Last matched call {LastMatchUtc:O}.",
            "Check both local listeners, radio identities, control decode, queue pressure and clock before changing RF settings.",
            new RecommendationTargetDto("system", "services", ""), []) { EvidenceWindow = "Current listener state and last 5 minutes" };
    }
}

public sealed record ReceiverDecision(CallstreamPayload Packet, CallstreamMetadata? Primary = null, bool Alternate = false);

/// <summary>
/// Only a primary submission can produce a delivery. Receiver identity comes from
/// the two listener ports. SourceId is a transmitting radio, never a receiver.
/// </summary>
public sealed class ReceiverDiversity
{
    private const int MaxRecent = 256, MaxBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(500);
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly ReceiverDiversityOptions _options;
    private readonly DateTime _start;
    private readonly List<Entry> _recent = [];
    private readonly int _waitSlots;
    private int _waiting, _bytes;
    private long _primary, _alternate, _primaryValid, _alternateValid, _matched, _damage, _wouldReplace;
    private long _selected, _pressure, _overflows, _ambiguous, _rejected, _unpaired, _duplicates, _errors;
    private long? _suspended;
    private bool _listening;
    private DateTime? _lastPrimary, _lastAlternate, _lastMatch;

    private sealed class Entry(CallstreamMetadata m, ReceiverEvidence? evidence, bool alternate, long at)
    {
        public readonly long Group = m.Talkgroup, Start = m.StartTimeMs, Stop = m.StopTimeMs, At = at;
        public readonly double Frequency = m.Frequency;
        public readonly bool Alternate = alternate;
        public readonly ReceiverEvidence? Evidence = evidence;
        public CallstreamPayload? File;
        public bool HasNeighbor, Paired, Consumed;
        public int Bytes;
    }

    public ReceiverDiversity(EngineConfig config, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _start = Now;
        var ingest = config.Ingest;
        _waitSlots = Math.Clamp(ingest.MaxConcurrentClients - 1, 0, 4);
        _options = ingest.Diversity ?? new();
        CanListen = _options.Mode is "shadow" or "select" &&
            _options.AlternatePort is >= 1024 and <= 65535 && _options.AlternatePort != ingest.CallstreamPort &&
            _options.SystemNumber >= 0 && !string.IsNullOrWhiteSpace(_options.SystemShortName) &&
            IPAddress.TryParse(ingest.CallstreamBind, out var bind) && IPAddress.IsLoopback(bind);
    }

    public bool CanListen { get; }
    public int AlternatePort => _options.AlternatePort;
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;
    private bool Scoped(CallstreamMetadata m) =>
        m.SystemShortName == _options.SystemShortName && m.SystemNumber == _options.SystemNumber;

    public void SetListening(bool ready)
    {
        lock (_gate)
        {
            _listening = ready && CanListen;
            if (!_listening) Clear();
        }
    }

    public void RejectAlternate() { lock (_gate) _rejected++; }
    public void Delivered(bool alternate, bool duplicate)
    {
        lock (_gate)
        {
            if (duplicate) _duplicates++;
            else if (alternate) _selected++;
        }
    }
    public void DeliveryFailed() { lock (_gate) _errors++; }

    public void Suspend()
    {
        lock (_gate)
        {
            Clear();
            _suspended = _clock.GetTimestamp();
            _pressure++;
        }
    }

    private void Clear()
    {
        _recent.Clear();
        _bytes = 0;
    }

    private bool Timely(CallstreamMetadata m)
    {
        long now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        return m.StopTimeMs >= now - 15000 && m.StopTimeMs <= now + 1000 && m.StartTimeMs >= now - 150000;
    }

    private static bool Near(Entry a, Entry b) =>
        a.Group == b.Group && a.Start <= b.Stop + 1000 && b.Start <= a.Stop + 1000;

    private static bool SameCall(Entry a, Entry b) =>
        a.Evidence != null && b.Evidence != null &&
        a.Frequency == b.Frequency && a.Evidence.Phase2 == b.Evidence.Phase2 && a.Evidence.Slot == b.Evidence.Slot &&
        Math.Abs(a.Start - b.Start) <= 1000 && a.Start < b.Stop && b.Start < a.Stop;

    // Do not transfer a nearby reply, a split recording, or a different speaker
    // into this call. Require corresponding decoder-delimited transmissions.
    private static bool Compatible(CallstreamMetadata primary, CallstreamMetadata other)
    {
        if (primary.Transmissions.Count != other.Transmissions.Count) return false;
        for (int i = 0; i < primary.Transmissions.Count; i++)
        {
            var p = primary.Transmissions[i];
            var a = other.Transmissions[i];
            if (p.SourceId is > 0 && a.SourceId is > 0 && p.SourceId != a.SourceId) return false;
            if (Math.Abs(p.StartTimeMs - a.StartTimeMs) > 1000 ||
                p.StopTimeMs <= a.StartTimeMs || a.StopTimeMs <= p.StartTimeMs ||
                a.StopTimeMs < p.StopTimeMs - 250 || a.SampleCount < p.SampleCount - 2000)
                return false;
        }
        return true;
    }

    private void Expire(long now)
    {
        FinishShadow(now);
        if (_suspended.HasValue && _clock.GetElapsedTime(_suspended.Value, now) >= Window)
            _suspended = null;
        while (_recent.Count != 0 && _clock.GetElapsedTime(_recent[0].At, now) >= Window)
        {
            var e = _recent[0];
            if (e.Alternate && !e.HasNeighbor && e.Evidence is { Clean: true }) _unpaired++;
            _bytes -= e.Bytes;
            _recent.RemoveAt(0);
        }
    }

    private Entry? Add(CallstreamPayload file, ReceiverEvidence? evidence, bool alternate)
    {
        var now = _clock.GetTimestamp();
        Expire(now);
        if (!_listening || _suspended.HasValue) return null;
        var item = new Entry(file.Metadata, evidence, alternate, now);
        if (alternate && evidence is { Clean: true } || !alternate && evidence is { Damaged: true })
        {
            item.Bytes = file.PcmS16Le.Length + file.RawMetadataJson.Length * 2;
            item.File = file;
        }
        if (_recent.Count >= MaxRecent || item.Bytes > MaxBytes - _bytes)
        {
            _overflows++;
            Clear();
            _suspended = now;
            return null;
        }
        foreach (var other in _recent)
        {
            if (alternate == other.Alternate || !Near(item, other)) continue;
            item.HasNeighbor = other.HasNeighbor = true;
            if (!other.Paired && !item.Paired && SameCall(item, other))
            {
                item.Paired = other.Paired = true;
                _matched++;
                _lastMatch = Now;
            }
        }
        _recent.Add(item);
        _bytes += item.Bytes;
        return item;
    }

    public void OfferAlternate(CallstreamPayload file)
    {
        if (!CanListen || !Scoped(file.Metadata) || !Timely(file.Metadata))
        {
            RejectAlternate();
            return;
        }
        var evidence = ReceiverEvidence.Read(file);
        lock (_gate)
        {
            _alternate++;
            _lastAlternate = Now;
            if (evidence != null) _alternateValid++;
            Add(file, evidence, true);
        }
    }

    // Keep a small decision envelope. Never concatenate audio, average SNR
    // percentages, or substitute the primary file's spans into the winner.
    private static CallstreamPayload Selected(Entry primary, Entry alternate)
    {
        var p = primary.File!.Metadata;
        var winner = alternate.File!;
        var root = JsonNode.Parse(winner.RawMetadataJson)!.AsObject();
        root["ReceiverSelection"] = JsonSerializer.SerializeToNode(new
        {
            Version = 1, Selected = "alternate", PrimaryCallId = p.CallId,
            PrimaryStartTimeMs = p.StartTimeMs, PrimaryStopTimeMs = p.StopTimeMs,
            AlternateCallId = winner.Metadata.CallId, PrimaryQuality = primary.Evidence,
            AlternateQuality = alternate.Evidence
        });
        return new(winner.Metadata, root.ToJsonString(), winner.PcmS16Le, winner.SampleRate);
    }

    private Entry? Candidate(Entry primary)
    {
        if (!_recent.Contains(primary) || primary.File == null) return null;
        var neighbors = _recent.Where(e => e.Alternate && Near(e, primary) &&
            _clock.GetElapsedTime(primary.At, e.At) <= Hold).Take(2).ToArray();
        if (neighbors.Length == 0) return null;
        var alternate = neighbors[0];
        if (neighbors.Length != 1 || alternate.Consumed ||
            _recent.Any(e => !e.Alternate && e != primary && Near(e, alternate) &&
                _clock.GetElapsedTime(primary.At, e.At) <= Hold))
        {
            _ambiguous++;
            return null;
        }
        if (alternate.File == null || !SameCall(primary, alternate) ||
            alternate.Evidence!.Frames * 20 < primary.Evidence!.Frames * 20 - 250 ||
            !Compatible(primary.File.Metadata, alternate.File.Metadata))
            return null;
        alternate.Consumed = true;
        _wouldReplace++;
        return alternate;
    }

    private void FinishShadow(long now)
    {
        if (_options.Mode != "shadow") return;
        foreach (var e in _recent)
        {
            if (e.Alternate || e.File == null || _clock.GetElapsedTime(e.At, now) < Hold) continue;
            Candidate(e);
            Release(e);
        }
    }

    private void Release(Entry e)
    {
        _bytes -= e.Bytes;
        e.Bytes = 0;
        e.File = null;
    }

    public async Task<ReceiverDecision> ChooseAsync(CallstreamPayload file, Func<bool> underPressure,
        CancellationToken ct)
    {
        var m = file.Metadata;
        if (!CanListen || !Scoped(m)) return new(file);
        var select = _options.Mode == "select";
        var original = new ReceiverDecision(file, select ? m : null);
        var evidence = Timely(m) ? ReceiverEvidence.Read(file) : null;
        Entry? primary;
        lock (_gate)
        {
            _primary++;
            if (evidence != null)
            {
                _primaryValid++;
                if (evidence.Damaged) _damage++;
            }
            _lastPrimary = Now;
            if (underPressure())
            {
                Suspend();
                return original;
            }
            primary = Add(file, evidence, false);
            if (primary?.File == null || !select) return original;
            if (_waiting >= _waitSlots)
            {
                Release(primary);
                _pressure++;
                return original;
            }
            _waiting++;
        }

        try
        {
            // Reserve at least one primary client slot for immediate pass-through.
            // Wait to observe competing candidates even if the alternate came first.
            await Task.Delay(Hold, _clock, ct);
            lock (_gate)
            {
                var now = _clock.GetTimestamp();
                Expire(now);
                if (underPressure())
                {
                    Suspend();
                    return original;
                }
                if (!Timely(m) || !_listening || _clock.GetElapsedTime(primary.At, now) > Hold + Hold)
                    return original;
                var alternate = Candidate(primary);
                if (alternate == null) return original;
                return new(Selected(primary, alternate), m, true);
            }
        }
        finally
        {
            lock (_gate)
            {
                _waiting--;
                if (_recent.Contains(primary)) Release(primary);
            }
        }
    }

    public void Sweep()
    {
        lock (_gate) Expire(_clock.GetTimestamp());
    }

    public ReceiverDiversityHealth? Snapshot()
    {
        if (_options.Mode == "off") return null;
        lock (_gate)
        {
            Expire(_clock.GetTimestamp());
            var now = Now;
            var stale = now - TimeSpan.FromMinutes(5);
            var status = !CanListen ? "invalid" : !_listening ? "unavailable" :
                _suspended != null ? "bypass" :
                (_lastPrimary ?? _start) > now.AddSeconds(1) || (_lastAlternate ?? _start) > now.AddSeconds(1) ? "clock" :
                _lastPrimary.GetValueOrDefault() < stale && _lastAlternate.GetValueOrDefault() < stale ? "quiet" :
                _lastMatch >= stale ? "ok" :
                _start >= stale ? "warming" : _lastPrimary.GetValueOrDefault() < stale ? "primary_stale" :
                _lastAlternate.GetValueOrDefault() < stale ? "alternate_stale" : "unverified";
            return new(CanListen ? _options.Mode : "invalid", status, _listening, _lastPrimary, _lastAlternate,
                _lastMatch, _primary, _alternate, _primaryValid, _alternateValid, _matched, _damage,
                _wouldReplace, _selected, _ambiguous, _pressure, _overflows, _rejected, _unpaired,
                _duplicates, _errors, _bytes);
        }
    }
}
