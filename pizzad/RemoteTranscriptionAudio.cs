using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace pizzad;

/// <summary>Lossless transport for live mono PCM and tagged recorder WAVs.</summary>
public static class RemoteTranscriptionAudio
{
    public const string EncodingName = "pcm16-zlib-v1";
    public const int MaxWavBytes = 4 * 1024 * 1024;
    private const int HeaderSize = 44;

    public static bool SupportsPacking(System.Text.Json.JsonElement health) =>
        health.ValueKind == System.Text.Json.JsonValueKind.Object &&
        health.TryGetProperty("audio_upload_encodings", out var supported) &&
        supported.ValueKind == System.Text.Json.JsonValueKind.Array &&
        supported.EnumerateArray().Any(x => x.ValueKind == System.Text.Json.JsonValueKind.String &&
            x.ValueEquals(EncodingName));

    // The entire frame is protected by the zlib stream checksum. Its uncompressed
    // layout is the original WAV header, repeat count, low bytes, high bytes and any trailing RIFF chunks.
    // Never infer repeated samples from the sample rate alone.
    public static byte[]? TryPack(ReadOnlySpan<byte> wav)
    {
        if (wav.Length is <= HeaderSize or > MaxWavBytes || (wav.Length & 1) != 0 ||
            !wav[..4].SequenceEqual("RIFF"u8) ||
            BinaryPrimitives.ReadInt32LittleEndian(wav[4..]) != wav.Length - 8 ||
            !wav[8..16].SequenceEqual("WAVEfmt "u8) ||
            BinaryPrimitives.ReadInt32LittleEndian(wav[16..]) != 16 ||
            BinaryPrimitives.ReadInt16LittleEndian(wav[20..]) != 1 ||
            BinaryPrimitives.ReadInt16LittleEndian(wav[22..]) != 1 ||
            BinaryPrimitives.ReadInt16LittleEndian(wav[32..]) != 2 ||
            BinaryPrimitives.ReadInt16LittleEndian(wav[34..]) != 16 ||
            !wav[36..40].SequenceEqual("data"u8))
            return null;
        var rate = BinaryPrimitives.ReadInt32LittleEndian(wav[24..]);
        if (rate is not (8000 or 16000) || BinaryPrimitives.ReadInt32LittleEndian(wav[28..]) != rate * 2)
            return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(wav[40..]);
        if (length <= 0 || length > wav.Length - HeaderSize || (length & 1) != 0)
            return null;
        var pcm = wav.Slice(HeaderSize, length);
        var trailer = wav[(HeaderSize + length)..];
        if (!ValidTrailer(trailer))
            return null;
        var repeat = rate == 16000 && HasExactPairs(pcm) ? 2 : 1;
        var count = pcm.Length / (repeat * 2);
        var planes = ArrayPool<byte>.Shared.Rent(count * 2);
        try
        {
            for (int i = 0, offset = 0; i < count; i++, offset += repeat * 2)
            {
                planes[i] = pcm[offset];
                planes[i + count] = pcm[offset + 1];
            }
            using var output = new MemoryStream(count * 2 + trailer.Length);
            // Level 2 captures the main size gain over Fastest without the long
            // compression times of high levels on a busy receiver.
            using (var zlib = new ZLibStream(output, new ZLibCompressionOptions { CompressionLevel = 2 }, leaveOpen: true))
            {
                zlib.Write(wav[..HeaderSize]);
                zlib.WriteByte((byte)repeat);
                zlib.Write(planes, 0, count * 2);
                zlib.Write(trailer);
            }
            // Allow for the different MIME type and filename on short uploads.
            return output.Length + 64 < wav.Length ? output.ToArray() : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(planes, clearArray: true);
        }
    }

    // The recorder may append metadata such as an id3 chunk. Preserve its exact
    // contents and RIFF padding, and leave unfamiliar audio layouts on plain WAV.
    private static bool ValidTrailer(ReadOnlySpan<byte> remaining)
    {
        for (var count = 0; !remaining.IsEmpty; count++)
        {
            if (count >= 64 || remaining.Length < 8 || remaining[..4].SequenceEqual("data"u8) ||
                remaining[..4].SequenceEqual("fmt "u8))
                return false;
            var size = BinaryPrimitives.ReadInt32LittleEndian(remaining[4..]);
            if (size < 0 || size > remaining.Length - 8)
                return false;
            var paddedSize = size + (size & 1);
            if (paddedSize > remaining.Length - 8)
                return false;
            remaining = remaining[(8 + paddedSize)..];
        }
        return true;
    }

    private static bool HasExactPairs(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length % 4 != 0)
            return false;
        for (var i = 0; i < pcm.Length; i += 4)
            if (pcm[i] != pcm[i + 2] || pcm[i + 1] != pcm[i + 3])
                return false;
        return true;
    }
}
