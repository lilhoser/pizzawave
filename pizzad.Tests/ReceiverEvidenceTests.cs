using System.Text.Json.Nodes;

namespace pizzad.Tests;

public class ReceiverEvidenceTests
{
    [Theory]
    [InlineData("absent_frames")]
    [InlineData("ill_typed_frames")]
    [InlineData("out_of_range_frames")]
    [InlineData("conflicting_frames")]
    [InlineData("conflicting_bad")]
    [InlineData("negative_bad")]
    [InlineData("impossible_bad")]
    [InlineData("invalid_phase")]
    [InlineData("invalid_slot")]
    [InlineData("missing_slot")]
    [InlineData("missing_quality")]
    [InlineData("malformed_array")]
    [InlineData("unavailable_quality")]
    [InlineData("malformed_json")]
    public void InvalidOptionalEvidenceCannotQualifyForSelection(string caseName)
    {
        var packet = ReceiverPairFixture.Packet();
        var root = JsonNode.Parse(packet.RawMetadataJson)!.AsObject();
        var pro = root["ProReception"]!.AsObject();
        var entry = pro["errorList"]![0]!.AsObject();
        switch (caseName)
        {
            case "absent_frames": entry.Remove("frames"); break;
            case "ill_typed_frames": entry["frames"] = "100"; break;
            case "out_of_range_frames": entry["frames"] = int.MaxValue; break;
            case "conflicting_frames": root["Transmissions"]![0]!["FrameCount"] = 99; break;
            case "conflicting_bad": root["Transmissions"]![0]!["BadFrameCount"] = 10; break;
            case "negative_bad": entry["bad_frames"] = -1; break;
            case "impossible_bad": entry["bad_frames"] = 101; break;
            case "invalid_phase": pro["phase2_tdma"] = 2; break;
            case "invalid_slot": pro["tdma_slot"] = -1; break;
            case "missing_slot": root["Transmissions"]![0]!.AsObject().Remove("TdmaSlot"); break;
            case "missing_quality": root.Remove("ProReception"); break;
            case "malformed_array": pro["errorList"] = new JsonArray(JsonValue.Create("bad")); break;
            case "unavailable_quality": pro["errorList"] = null; break;
            case "malformed_json": break;
            default: throw new ArgumentOutOfRangeException(nameof(caseName));
        }
        var json = caseName == "malformed_json" ? "{" : root.ToJsonString();
        Assert.Null(ReceiverEvidence.Read(new(packet.Metadata, json, packet.PcmS16Le, 8000)));
    }

    [Fact]
    public void SumsIndependentSegmentsAndReadsMinimumSignedSample()
    {
        var packet = ReceiverPairFixture.Packet(frames: 200, bad: 10, peak: 32768, slot: 1);
        var root = JsonNode.Parse(packet.RawMetadataJson)!;
        var pro = root["ProReception"]!;
        pro["phase2_tdma"] = 1;
        pro["errorList"] = JsonNode.Parse("""[{"frames":180,"bad_frames":0},{"frames":20,"bad_frames":10}]""");
        var r = ReceiverEvidence.Read(new(packet.Metadata, root.ToJsonString(), packet.PcmS16Le, 8000));
        Assert.Equal(new ReceiverEvidence(200, 10, 32768, true, 1), r);
        Assert.True(r.Damaged);
        Assert.False(r.Clean);
        Assert.False(ReceiverEvidence.Read(ReceiverPairFixture.Packet(frames: 201, bad: 10))!.Damaged);
        Assert.False(ReceiverEvidence.Read(ReceiverPairFixture.Packet(frames: 30, bad: 9))!.Damaged);
    }

    [Fact]
    public void UsesPhysicalFramesAndPeakNotTextOrSignal()
    {
        Assert.True(ReceiverEvidence.Read(ReceiverPairFixture.Packet(peak: 33, frames: 25, phase2: false))!.Clean);
        Assert.True(ReceiverEvidence.Read(ReceiverPairFixture.Packet(bad: 1, frames: 100))!.Clean);
        Assert.False(ReceiverEvidence.Read(ReceiverPairFixture.Packet(peak: 32))!.Clean);
        Assert.False(ReceiverEvidence.Read(ReceiverPairFixture.Packet(frames: 24))!.Clean);
        Assert.False(ReceiverEvidence.Read(ReceiverPairFixture.Packet(bad: 1, frames: 99))!.Clean);
        Assert.Null(ReceiverEvidence.Read(ReceiverPairFixture.Packet(sampleRate: 16000)));
        Assert.Null(ReceiverEvidence.Read(ReceiverPairFixture.Packet(phase2: false, slot: 1)));
        Assert.Null(ReceiverEvidence.Read(ReceiverPairFixture.Packet(grant: false)));
    }
}
