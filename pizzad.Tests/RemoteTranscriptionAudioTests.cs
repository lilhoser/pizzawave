using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace pizzad.Tests;

public sealed class RemoteTranscriptionAudioTests
{
    internal static byte[] Wav(int rate = 8000, int samples = 4097, int repeat = 1)
    {
        var pcm = new byte[samples * 2 * repeat];
        for (var i = 0; i < samples; i++)
        {
            short sample = (i % 5) switch { 0 => short.MinValue, 1 => short.MaxValue, 2 => -1, 3 => 0, _ => 257 };
            for (var j = 0; j < repeat; j++)
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((i * repeat + j) * 2), sample);
        }
        var service = new CallAudioService(new EngineConfig(), NullLogger<CallAudioService>.Instance);
        using var wav = service.CreateWavStream(pcm, rate);
        return wav.ToArray();
    }

    internal static byte[] Expand(byte[] coded, int repeat)
    {
        using var z = new ZLibStream(new MemoryStream(coded), CompressionMode.Decompress);
        using var memory = new MemoryStream();
        z.CopyTo(memory);
        var frame = memory.ToArray();
        Assert.Equal(repeat, frame[44]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(40));
        var wav = new byte[8 + BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4))];
        Assert.Equal(45 + length / repeat + wav.Length - 44 - length, frame.Length);
        frame.AsSpan(45 + length / repeat).CopyTo(wav.AsSpan(44 + length));
        frame.AsSpan(0, 44).CopyTo(wav);
        for (var i = 0; i < length / 2; i++)
        {
            wav[44 + 2 * i] = frame[45 + i / repeat];
            wav[45 + 2 * i] = frame[45 + length / (2 * repeat) + i / repeat];
        }
        return wav;
    }

    [Theory]
    [InlineData(8000, 12000, 1)]
    [InlineData(8000, 4097, 2)]
    [InlineData(16000, 4097, 1)]
    [InlineData(16000, 4096, 1)]
    [InlineData(16000, 4097, 2)]
    [InlineData(16000, (RemoteTranscriptionAudio.MaxWavBytes - 44) / 4, 2)]
    public void RestoresWholeWav(int rate, int samples, int repeat)
    {
        var input = Wav(rate, samples, repeat);
        var packed = Assert.IsType<byte[]>(RemoteTranscriptionAudio.TryPack(input));
        Assert.True(packed.Length + 64 < input.Length);
        Assert.Equal(input, Expand(packed, rate == 16000 ? repeat : 1));
    }

    [Theory]
    [InlineData(8000, 1)]
    [InlineData(16000, 2)]
    public void RetainsRiffTagsAndPaddingAndRejectsMalformedTrailer(int rate, int repeat)
    {
        var input = Wav(rate, repeat: repeat);
        byte[] tail = [.. "id3 "u8, 3, 0, 0, 0, 12, 34, 56, 78, .. "LIST"u8, 2, 0, 0, 0, 90, 12];
        var tagged = input.Concat(tail).ToArray();
        Assert.Null(RemoteTranscriptionAudio.TryPack(tagged));
        BinaryPrimitives.WriteInt32LittleEndian(tagged.AsSpan(4), tagged.Length - 8);
        Assert.Equal(tagged, Expand(RemoteTranscriptionAudio.TryPack(tagged)!, repeat));
        tagged[^5] = 0xff;
        Assert.Null(RemoteTranscriptionAudio.TryPack(tagged));
        tagged[^5] = 0;
        "data"u8.CopyTo(tagged.AsSpan(input.Length));
        Assert.Null(RemoteTranscriptionAudio.TryPack(tagged));
    }

    [Fact]
    public void CollapsesOnlyExactSamplePairs()
    {
        var input = Wav(16000, 10001, 2);
        input[^1] ^= 1;
        Assert.Equal(input, Expand(RemoteTranscriptionAudio.TryPack(input)!, 1));
    }

    [Fact]
    public void NoncanonicalTinyOversizedAndIncompressibleInputsUseOriginalPath()
    {
        Assert.Null(RemoteTranscriptionAudio.TryPack([]));
        Assert.Null(RemoteTranscriptionAudio.TryPack(Wav(8000, 1)));
        Assert.Null(RemoteTranscriptionAudio.TryPack(Wav(44100)));
        Assert.Null(RemoteTranscriptionAudio.TryPack(Wav(8000, RemoteTranscriptionAudio.MaxWavBytes / 2)));
        var input = Wav();
        Assert.Null(RemoteTranscriptionAudio.TryPack(input.AsSpan(0, input.Length - 1)));
        foreach (var offset in new[] { 0, 4, 8, 12, 16, 20, 22, 24, 28, 32, 34, 36, 40 })
        {
            var broken = input.ToArray();
            broken[offset] ^= 1;
            Assert.Null(RemoteTranscriptionAudio.TryPack(broken));
        }
        new Random(824).NextBytes(input.AsSpan(44));
        Assert.Null(RemoteTranscriptionAudio.TryPack(input));
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("{}", false)]
    [InlineData("{\"audio_upload_encodings\":\"pcm16-zlib-v1\"}", false)]
    [InlineData("{\"audio_upload_encodings\":[null,1,\"pcm16-zlib-v11\"]}", false)]
    [InlineData("{\"audio_upload_encodings\":[null,\"pcm16-zlib-v1\"]}", true)]
    public void OnlyExplicitFormatAdvertisedInArrayEnablesPacking(string payload, bool expected)
    {
        using var doc = JsonDocument.Parse(payload);
        Assert.Equal(expected, RemoteTranscriptionAudio.SupportsPacking(doc.RootElement));
    }

    [Fact]
    public void InflatedFrameMatchesThePythonDecoderFixture()
    {
        // Compare the frame. Equivalent zlib streams can differ across platforms.
        var bytes = RemoteTranscriptionAudio.TryPack(Wav(16000, 2505, 2));
        Assert.NotNull(bytes);
        using var stream = new ZLibStream(new MemoryStream(bytes), CompressionMode.Decompress);
        var digest = System.Security.Cryptography.SHA256.HashData(stream);
        Assert.Equal("092F8CA1BAA86857C5BA5EBD2C108C3BA6729C638B6B03285BA36F6270A630A1", Convert.ToHexString(digest));
    }

    [Fact]
    public void HealthIsScopedToModelBaseUrlAndFreshness()
    {
        var now = DateTimeOffset.UtcNow;
        const string url = "https://inference.example.test/v1";
        var snapshot = new RemoteTranscriptionHealthSnapshot(true, true, false, 0, now, null, null, "", "")
        {
            PackedAudioAvailable = true, ProbedBaseUrl = url, ProbedModel = "small"
        };
        Assert.True(snapshot.CanPack(url + "/", "small", now.AddSeconds(90)));
        Assert.False(snapshot.CanPack(url, "large", now));
        Assert.False(snapshot.CanPack(url + "/other", "small", now));
        Assert.False(snapshot.CanPack(url, "small", now.AddSeconds(91)));
        Assert.False(snapshot.CanPack(url, "small", now.AddSeconds(-1)));
        Assert.False((snapshot with { Healthy = false }).CanPack(url, "small", now));
        Assert.False((snapshot with { OutageConfirmed = true }).CanPack(url, "small", now));
    }
}
