using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace pizzad.Tests;

internal static class ReceiverPairFixture
{
    internal static CallstreamPayload Packet(
        long id = 100,
        long startMs = 1700000000000,
        int frames = 100,
        int bad = 0,
        int peak = 900,
        long talkgroup = 44,
        long frequency = 770500000,
        bool phase2 = true,
        int slot = 0,
        long? source = 123,
        string system = "sim-site",
        bool grant = true,
        int sampleRate = 8000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frames);
        ArgumentOutOfRangeException.ThrowIfNegative(bad);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bad, frames);
        ArgumentOutOfRangeException.ThrowIfNegative(peak);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(peak, 32768);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        var durationMs = frames * 20L;
        var stopMs = checked(startMs + durationMs);
        var sampleCount = checked((int)(checked(durationMs * sampleRate) / 1000));
        if (sampleCount is < 1 or > 0xfffffe)
            throw new ArgumentOutOfRangeException(nameof(frames), "The recording must fit in a Callstream packet.");

        var rawJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 4,
            StartTime = startMs / 1000,
            StopTime = stopMs / 1000,
            StartTimeMs = startMs,
            StopTimeMs = stopMs,
            SystemShortName = system,
            CallId = id,
            Talkgroup = talkgroup,
            SystemNumber = 0,
            Frequency = frequency,
            SampleRate = sampleRate,
            AudioMappingStatus = "exact_reconstructed",
            PatchedTalkgroups = Array.Empty<long>(),
            ChannelAssignmentStart = grant ? "grant" : "update",
            BeginsChannelAssignment = grant,
            PossiblyIncompleteTransmissionStartTimeMs = grant ? (long?)null : startMs,
            Transmissions = new[]
            {
                new
                {
                    SourceId = source,
                    SourceIdProvenance = source.HasValue ? "decoder" : "unknown",
                    Talkgroup = talkgroup,
                    StartTimeMs = startMs,
                    StopTimeMs = stopMs,
                    StartSample = 0,
                    SampleCount = sampleCount,
                    Frequency = frequency,
                    TdmaSlot = slot,
                    ErrorCount = bad,
                    SpikeCount = 0,
                    FrameCount = frames,
                    BadFrameCount = bad,
                    StartStatus = grant ? "observed_boundary" : "possibly_incomplete"
                }
            },
            ProReception = new
            {
                phase2_tdma = phase2,
                tdma_slot = slot,
                errorList = new[] { new { frames, bad_frames = bad, error_count = bad } }
            }
        });
        var metadata = CallstreamPayload.ParseMetadata(rawJson, sampleCount, sampleRate);
        var pcm = new byte[sampleCount * sizeof(short)];
        var negativePeak = (short)-peak;
        var positivePeak = (short)Math.Min(peak, short.MaxValue);
        for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
        {
            var value = sampleIndex % 2 == 0 ? negativePeak : positivePeak;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sampleIndex * sizeof(short)), value);
        }

        return new CallstreamPayload(metadata, rawJson, pcm, metadata.SampleRate);
    }

    internal static byte[] Wire(CallstreamPayload payload)
    {
        const int headerLength = sizeof(int) + sizeof(long) + sizeof(int);
        var json = Encoding.UTF8.GetBytes(payload.RawMetadataJson);
        var pcm = payload.PcmS16Le;
        var packet = new byte[headerLength + json.Length + pcm.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, 0x415A5A50);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(sizeof(int)), json.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(sizeof(int) + sizeof(long)), pcm.Length / sizeof(short));
        json.CopyTo(packet, headerLength);
        pcm.CopyTo(packet, headerLength + json.Length);
        return packet;
    }
}
