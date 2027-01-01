using System.Text.Json;

namespace pizzad.Tests;

public sealed class ReceiverDiversityTests
{
    private const long Start = 1700000000000;
    private static readonly CancellationToken Ct = CancellationToken.None;

    internal static EngineConfig Config(string mode = "select", int primary = 9201, int alternate = 9202)
    {
        var config = new EngineConfig();
        config.Ingest.CallstreamBind = "127.0.0.1";
        config.Ingest.CallstreamPort = primary;
        config.Ingest.MaxConcurrentClients = 4;
        config.Ingest.Diversity = new()
        {
            SystemShortName = "sim-site", SystemNumber = 0, Mode = mode, AlternatePort = alternate
        };
        return config;
    }

    private sealed class Clock : TimeProvider
    {
        private readonly List<Alarm> _alarms = [];
        private long _milliseconds;
        public override long GetTimestamp() => _milliseconds;
        public override long TimestampFrequency => 1000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Start + 5000 + _milliseconds);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(callback, state, _milliseconds + (long)dueTime.TotalMilliseconds);
            _alarms.Add(alarm);
            return alarm;
        }

        public void Advance(int milliseconds)
        {
            _milliseconds += milliseconds;
            foreach (var alarm in _alarms.ToArray())
                if (alarm.At <= _milliseconds) alarm.Fire();
        }

        private sealed class Alarm(TimerCallback callback, object? state, long at) : ITimer
        {
            public long At { get; } = at;
            private int _cancelled;
            public void Fire()
            {
                if (Interlocked.Exchange(ref _cancelled, 1) == 0) callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _cancelled, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static (ReceiverDiversity, Clock) Pair(string mode = "select")
    {
        var clock = new Clock();
        var pair = new ReceiverDiversity(Config(mode), clock);
        pair.SetListening(true);
        return (pair, clock);
    }

    [Fact]
    public async Task DisabledAndUnsafeScopesLeaveThePrimaryAlone()
    {
        var test = new ReceiverDiversity(new EngineConfig());
        Assert.Null(test.Snapshot());
        Assert.False(test.CanListen);
        var p = ReceiverPairFixture.Packet(bad: 10);
        Assert.Same(p, (await test.ChooseAsync(p, () => false, Ct)).Packet);
        var wildcard = Config();
        wildcard.Ingest.CallstreamBind = "0.0.0.0";
        foreach (var config in new[] { wildcard, Config("yes"), Config(primary: 9202), Config(alternate: 0) })
        {
            var pair = new ReceiverDiversity(config);
            pair.SetListening(true);
            Assert.False(pair.CanListen);
            Assert.Equal("invalid", pair.Snapshot()!.Status);
            Assert.Null((await pair.ChooseAsync(p, () => false, Ct)).Primary);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneWholeAlternateInEitherArrivalOrder(bool alternateFirst)
    {
        var (pair, clock) = Pair();
        var p = ReceiverPairFixture.Packet(bad: 10);
        var a = ReceiverPairFixture.Packet(2, startMs: Start + 100, bad: 1, peak: 3210);
        if (alternateFirst) pair.OfferAlternate(a);
        var decision = pair.ChooseAsync(p, () => false, Ct);
        clock.Advance(499);
        Assert.False(decision.IsCompleted);
        if (!alternateFirst) pair.OfferAlternate(a);
        clock.Advance(1);
        var choice = await decision.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(choice.Alternate);
        Assert.Same(p.Metadata, choice.Primary);
        Assert.Same(a.Metadata, choice.Packet.Metadata);
        Assert.Same(a.PcmS16Le, choice.Packet.PcmS16Le);
        using var json = JsonDocument.Parse(choice.Packet.RawMetadataJson);
        var evidence = json.RootElement.GetProperty("ReceiverSelection");
        Assert.Equal(100, evidence.GetProperty("PrimaryCallId").GetInt32());
        Assert.Equal(2, json.RootElement.GetProperty("CallId").GetInt32());
        Assert.Equal(1, pair.Snapshot()!.WouldReplace);
        Assert.Equal(0, pair.Snapshot()!.Selected);
        Assert.Equal("ok", pair.Snapshot()!.Status);
        Assert.Equal(1, pair.Snapshot()!.Matched);
    }

    [Fact]
    public async Task OnlyDamagedPrimaryCanWaitAndOnlyOneCanClaimTheAlternate()
    {
        var (pair, clock) = Pair();
        var a = ReceiverPairFixture.Packet(70);
        var p = ReceiverPairFixture.Packet(bad: 9);
        pair.OfferAlternate(a);
        var healthy = pair.ChooseAsync(p, () => false, Ct);
        Assert.True(healthy.IsCompletedSuccessfully);
        Assert.Same(p, (await healthy).Packet);
        var repeated = pair.ChooseAsync(ReceiverPairFixture.Packet(3, bad: 10), () => false, Ct);
        clock.Advance(500);
        Assert.False((await repeated).Alternate);
        Assert.Equal(1, pair.Snapshot()!.Ambiguous);
        Assert.Equal(0, pair.Snapshot()!.WouldReplace);
    }

    [Theory]
    [InlineData("no peer")]
    [InlineData("weak")]
    [InlineData("short")]
    [InlineData("one frame too short")]
    [InlineData("wrong phase")]
    [InlineData("wrong slot")]
    [InlineData("wrong group")]
    [InlineData("wrong frequency")]
    [InlineData("time")]
    [InlineData("speaker")]
    [InlineData("multiple")]
    [InlineData("stale")]
    [InlineData("update")]
    [InlineData("wrong site")]
    [InlineData("lost listener")]
    [InlineData("pressure")]
    [InlineData("silent")]
    [InlineData("repeated")]
    [InlineData("wrong system number")]
    [InlineData("uncertain")]
    public async Task InconclusiveEvidenceKeepsPrimary(string reason)
    {
        var (pair, clock) = Pair();
        var p = ReceiverPairFixture.Packet(bad: 20);
        var a = ReceiverPairFixture.Packet(2,
            startMs: reason == "time" ? Start + 1001 : reason == "stale" ? Start - 20000 : Start,
            frames: reason == "short" ? 20 : reason == "one frame too short" ? 87 : 100,
            bad: reason == "weak" ? 2 : 0, peak: reason == "silent" ? 32 : 4000,
            phase2: reason != "wrong phase", slot: reason == "wrong slot" ? 1 : 0,
            talkgroup: reason == "wrong group" ? 45 : 44, system: reason == "wrong site" ? "other" : "sim-site",
            source: reason == "speaker" ? 456 : 123, grant: reason != "update",
            frequency: reason == "wrong frequency" ? 771000000 : 770500000);
        if (reason == "wrong system number")
            a = new(a.Metadata with { SystemNumber = 2 }, a.RawMetadataJson, a.PcmS16Le, a.SampleRate);
        if (reason == "uncertain")
            a = new(a.Metadata with { PatchedTalkgroups = [1] }, a.RawMetadataJson, a.PcmS16Le, a.SampleRate);
        if (reason != "no peer") pair.OfferAlternate(a);
        var pressure = false;
        var result = pair.ChooseAsync(p, () => pressure, Ct);
        if (reason == "multiple") pair.OfferAlternate(ReceiverPairFixture.Packet(3));
        if (reason == "repeated") pair.OfferAlternate(a);
        if (reason == "lost listener") pair.SetListening(false);
        pressure = reason == "pressure";
        clock.Advance(500);
        var choice = await result.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(p, choice.Packet);
        Assert.False(choice.Alternate);
        Assert.Equal(0, pair.Snapshot()!.WouldReplace);
    }

    [Fact]
    public async Task ShadowObservesWithoutWaitingOrChangingIngest()
    {
        var (pair, clock) = Pair("shadow");
        var p = ReceiverPairFixture.Packet(bad: 18);
        var choice = pair.ChooseAsync(p, () => false, Ct);
        Assert.True(choice.IsCompletedSuccessfully);
        Assert.Same(p, (await choice).Packet);
        Assert.Null((await choice).Primary);
        clock.Advance(400);
        pair.OfferAlternate(ReceiverPairFixture.Packet(2));
        clock.Advance(101);
        Assert.Equal(1, pair.Snapshot()!.WouldReplace);
        Assert.Equal(0, pair.Snapshot()!.Selected);
        Assert.Equal(1, pair.Snapshot()!.WouldReplace);
    }

    [Fact]
    public async Task LateOrOrphanAlternatesNeverStartDeliveries()
    {
        var (pair, clock) = Pair();
        var p = ReceiverPairFixture.Packet(bad: 18);
        var decision = pair.ChooseAsync(p, () => false, Ct);
        clock.Advance(501);
        pair.OfferAlternate(ReceiverPairFixture.Packet(2));
        Assert.Same(p, (await decision).Packet);
        pair.OfferAlternate(ReceiverPairFixture.Packet(3, talkgroup: 55));
        clock.Advance(16000);
        pair.Sweep();
        var snapshot = pair.Snapshot()!;
        Assert.Equal(0, snapshot.PendingBytes);
        Assert.Equal(1, snapshot.UnpairedCleanAlternate);
        Assert.Equal(0, snapshot.WouldReplace);
        Assert.Equal(0, snapshot.Selected);
    }

    [Fact]
    public async Task BoundedUnderPressureAndWhileCancelling()
    {
        var (pair, clock) = Pair();
        using var cancelled = new CancellationTokenSource();
        var pending = pair.ChooseAsync(ReceiverPairFixture.Packet(bad: 10), () => false, cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, pair.Snapshot()!.PendingBytes);
        var waits = Enumerable.Range(0, 3).Select(i => pair.ChooseAsync(
            ReceiverPairFixture.Packet(talkgroup: 10 + i, bad: 12), () => false, Ct)).ToArray();
        Assert.All(waits, x => Assert.False(x.IsCompleted));
        var p = ReceiverPairFixture.Packet(talkgroup: 30, bad: 15);
        var fast = pair.ChooseAsync(p, () => false, Ct);
        Assert.True(fast.IsCompletedSuccessfully);
        Assert.Same(p, (await fast).Packet);
        clock.Advance(500);
        await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, pair.Snapshot()!.PendingBytes);
        var blocked = pair.ChooseAsync(p, () => true, Ct);
        Assert.True(blocked.IsCompletedSuccessfully);
        Assert.Equal("bypass", pair.Snapshot()!.Status);
        clock.Advance(16000);
        Assert.NotEqual("bypass", pair.Snapshot()!.Status);
    }

    [Fact]
    public async Task OverloadAndAnUnavailableListenerDoNotBlockPrimary()
    {
        var (pair, clock) = Pair();
        for (int i = 1; i <= 260; i++) pair.OfferAlternate(ReceiverPairFixture.Packet(i));
        Assert.Equal(1, pair.Snapshot()!.Overflows);
        Assert.Equal(0, pair.Snapshot()!.PendingBytes);
        var p = ReceiverPairFixture.Packet(bad: 10);
        var immediate = pair.ChooseAsync(p, () => false, Ct);
        Assert.True(immediate.IsCompletedSuccessfully);
        clock.Advance(20000);
        pair.SetListening(false);
        Assert.Same(p, (await immediate).Packet);
        Assert.True(pair.ChooseAsync(ReceiverPairFixture.Packet(startMs: Start+20000, bad: 20),
            () => false, Ct).IsCompletedSuccessfully);
        Assert.Equal("unavailable", pair.Snapshot()!.Status);
    }

    [Fact]
    public async Task DistinguishesQuietFromLosingOneInputAndSurfacesItInRadioReporting()
    {
        var (pair, clock) = Pair();
        clock.Advance(310000);
        Assert.Equal("quiet", pair.Snapshot()!.Status);
        Assert.Null(pair.Snapshot()!.Recommendation());
        var p = ReceiverPairFixture.Packet(startMs: Start + 310000);
        pair.OfferAlternate(p);
        var now = clock.GetUtcNow().UtcDateTime;
        var finding = pair.Snapshot()!.Recommendation()!;
        Assert.Equal("high", finding.Severity);
        Assert.Equal("primary_stale", pair.Snapshot()!.Status);
        var report = new RadioHealthAssessment().Assess(
            new(0, 0, 0, 0, 0, 0, [finding], [], [], []) { GeneratedAtUtc = now }, now);
        Assert.Equal("degraded", report.Condition);
        Assert.Single(report.Exceptions);
        Assert.InRange(report.Serialize().Length, 1, RadioHealthSummary.MaxPayloadBytes);
        await pair.ChooseAsync(p, () => false, Ct);
        Assert.Null(pair.Snapshot()!.Recommendation());
        clock.Advance(310000);
        await pair.ChooseAsync(ReceiverPairFixture.Packet(startMs: Start + 620000), () => false, Ct);
        Assert.Equal("alternate_stale", pair.Snapshot()!.Status);
        Assert.Equal("medium", pair.Snapshot()!.Recommendation()!.Severity);
    }
}
