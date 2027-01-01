using System.Buffers.Binary;
using System.Text.Json;

namespace pizzad;

/// <summary>Decoder evidence is optional. A broken quality field must never discard a primary recording.</summary>
public sealed record ReceiverEvidence(int Frames, int BadFrames, int Peak, bool Phase2, int Slot)
{
    public bool Damaged => BadFrames >= 10 && BadFrames * 20 >= Frames;
    public bool Clean => Frames >= 25 && BadFrames * 100 <= Frames && Peak > 32;

    public static ReceiverEvidence? Read(CallstreamPayload packet)
    {
        var m = packet.Metadata;
        if (m.SchemaVersion != 4 || m.AudioMappingStatus is not ("exact_live" or "exact_reconstructed") ||
            m.ChannelAssignmentStart != "grant" || !m.BeginsChannelAssignment ||
            m.PatchedTalkgroups.Count != 0 || m.Transmissions.Count == 0 ||
            m.SampleRate != 8000 || packet.SampleRate != 8000 || m.CallId <= 0 || m.Talkgroup <= 0 ||
            !double.IsFinite(m.Frequency) || m.Frequency <= 0 || m.Frequency != Math.Truncate(m.Frequency) ||
            m.StartTimeMs <= 0 || m.StopTimeMs <= m.StartTimeMs ||
            m.StartTimeMs / 1000 != m.StartTime || m.StopTimeMs / 1000 != m.StopTime ||
            packet.PcmS16Le.Length is < 320 or > 2 * 1024 * 1024 || packet.PcmS16Le.Length % 320 != 0)
            return null;

        try
        {
            using var json = JsonDocument.Parse(packet.RawMetadataJson);
            var root = json.RootElement;
            if (!ObjectField(root, "ProReception", out var reception) ||
                !reception.TryGetProperty("phase2_tdma", out var phase) ||
                !Integer(reception, "tdma_slot", out var slot) || slot is < 0 or > 1 ||
                !ArrayField(reception, "errorList", out var errors) ||
                !ArrayField(root, "Transmissions", out var spans) ||
                spans.GetArrayLength() != m.Transmissions.Count)
                return null;
            bool? phase2 = phase.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when phase.TryGetInt32(out var v) && v is 0 or 1 => v == 1,
                _ => null
            };
            if (phase2 == null || !phase2.Value && slot != 0) return null;

            // The error list is segmented differently from the transmission list. Compare totals.
            int expected = packet.PcmS16Le.Length / 320;
            int frames = 0, bad = 0;
            foreach (var e in errors.EnumerateArray())
            {
                if (!Counts(e, "frames", "bad_frames", expected - frames, out var n, out var b)) return null;
                frames += n;
                bad += b;
            }
            if (frames != expected) return null;

            int index = 0, spanFrames = 0, spanBad = 0;
            long last = m.StartTimeMs;
            foreach (var span in spans.EnumerateArray())
            {
                var row = m.Transmissions[index++];
                if (!Counts(span, "FrameCount", "BadFrameCount", expected - spanFrames, out var n, out var b) ||
                    row.SampleCount != n * 160 || row.StartSample != spanFrames * 160 ||
                    row.Talkgroup != m.Talkgroup || row.Frequency != m.Frequency ||
                    !Integer(span, "TdmaSlot", out var spanSlot) || row.TdmaSlot != slot || spanSlot != slot ||
                    row.StartStatus != "observed_boundary" || row.StartTimeMs < last ||
                    row.StopTimeMs < row.StartTimeMs || row.StopTimeMs > m.StopTimeMs)
                    return null;
                last = row.StopTimeMs;
                spanFrames += n;
                spanBad += b;
            }
            if (spanFrames != frames || spanBad != bad) return null;
            int peak = 0;
            var pcm = packet.PcmS16Le.AsSpan();
            for (int i = 0; i < pcm.Length; i += sizeof(short))
                peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm[i..])));
            return new(frames, bad, peak, phase2.Value, slot);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ObjectField(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Object;
    }

    private static bool ArrayField(JsonElement parent, string name, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array
            && value.GetArrayLength() is > 0 and <= 4096;

    private static bool Integer(JsonElement parent, string name, out int value)
    {
        value = 0;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var n) &&
               n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out value);
    }

    private static bool Counts(JsonElement obj, string count, string damaged, int remaining,
        out int frames, out int bad)
    {
        bad = 0;
        return Integer(obj, count, out frames) && frames > 0 && frames <= remaining &&
               Integer(obj, damaged, out bad) && bad >= 0 && bad <= frames;
    }
}
