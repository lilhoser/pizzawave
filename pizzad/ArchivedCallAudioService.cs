using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace pizzad;

public sealed class ArchivedCallAudioService(CallAudioService audio, ILogger<ArchivedCallAudioService> logger)
{
    private const string CredentialName = "pizzawave-archive-audio.json";
    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _archiveReads = new(4, 4);

    public async Task<MemoryStream?> OpenAsync(EngineCall call, CancellationToken ct)
    {
        var credentials = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
        if (string.IsNullOrEmpty(credentials))
            return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var entered = false;
        try
        {
            var settingsPath = Path.Combine(credentials, CredentialName);
            if (!File.Exists(settingsPath))
                return null;

            await using var settingsStream = File.OpenRead(settingsPath);
            var settings = await JsonSerializer.DeserializeAsync<ArchiveSettings>(settingsStream, SettingsJson, token);
            if (settings is null || !Path.IsPathFullyQualified(settings.CatalogPath) || !File.Exists(settings.CatalogPath))
                return null;

            var entry = ReadReceipt(settings.CatalogPath, call);
            if (entry is null || !IsArchivePacketPath(settings.Root, entry.Path))
                return null;

            await _archiveReads.WaitAsync(token);
            entered = true;
            var connection = new Renci.SshNet.ConnectionInfo(settings.Host, settings.Port, settings.User,
                new PasswordAuthenticationMethod(settings.User, settings.Password))
            {
                Timeout = TimeSpan.FromSeconds(5)
            };
            using var client = new SftpClient(connection) { OperationTimeout = TimeSpan.FromSeconds(5) };
            client.HostKeyReceived += (_, args) => args.CanTrust =
                string.Equals(args.FingerPrintSHA256, settings.HostKeySha256, StringComparison.Ordinal);
            await client.ConnectAsync(token);
            using var stream = await client.OpenAsync(entry.Path, FileMode.Open, FileAccess.Read, token);
            if (stream.Length != entry.PacketBytes)
                throw new InvalidDataException("Archived packet extent changed.");

            var packet = await CallstreamPayload.ReadAsync(stream, entry.SampleRate, token);
            if (!MatchesVerifiedAudio(call, packet, entry.SampleRate, entry.Samples, entry.PcmSha256))
                throw new InvalidDataException("Archived call identity or PCM changed.");
            return audio.CreateWavStream(packet.PcmS16Le, packet.SampleRate);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or JsonException or SqliteException or SshException or
                                   OperationCanceledException or ArgumentException or UnauthorizedAccessException or
                                   FormatException or OverflowException)
        {
            logger.LogWarning("Archived audio unavailable for call {CallId} ({ErrorType})", call.Id, ex.GetType().Name);
            return null;
        }
        finally
        {
            if (entered)
                _archiveReads.Release();
        }
    }

    private static ArchiveReceipt? ReadReceipt(string catalog, EngineCall call)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = catalog,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 2,
            Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT archive_path, sample_rate, samples, pcm_sha256, packet_bytes
            FROM verified_audio WHERE call_id = $call AND audio_path = $audio;
            """;
        command.Parameters.AddWithValue("$call", call.Id);
        command.Parameters.AddWithValue("$audio", call.AudioPath);
        using var result = command.ExecuteReader();
        return result.Read()
            ? new ArchiveReceipt(result.GetString(0), result.GetInt32(1), result.GetInt32(2),
                (byte[])result.GetValue(3), result.GetInt64(4))
            : null;
    }

    internal static bool IsArchivePacketPath(string root, string path)
    {
        var parts = path.Split('/');
        return parts.Length == 6 && parts[0] == root && root.Length > 0 && root.All(char.IsAsciiLetterOrDigit) &&
            parts[1].Length == 4 && parts[1].All(char.IsAsciiDigit) &&
            ValidNumber(parts[2], 1, 12) && ValidNumber(parts[3], 1, 31) && ValidNumber(parts[4], 0, 23) &&
            parts[5].Length > 4 && char.IsAsciiDigit(parts[5][0]) && parts[5].EndsWith(".bin", StringComparison.Ordinal) &&
            parts[5][..^4].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
    }

    private static bool ValidNumber(string value, int min, int max) =>
        value.Length is 1 or 2 && value.All(char.IsAsciiDigit) && int.TryParse(value, out var number) &&
        number >= min && number <= max;

    internal static bool MatchesVerifiedAudio(EngineCall call, CallstreamPayload packet, int sampleRate, int samples, byte[] pcmSha256)
    {
        var metadata = packet.Metadata;
        return string.Equals(metadata.SystemShortName.Trim(), call.SystemShortName.Trim(), StringComparison.Ordinal) &&
            metadata.StartTime == call.StartTime && metadata.StopTime == call.StopTime &&
            metadata.CallId == call.CallstreamCallId && metadata.Talkgroup == call.Talkgroup &&
            metadata.Frequency == call.Frequency && packet.SampleRate == sampleRate &&
            packet.PcmS16Le.Length == (long)samples * 2 &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(packet.PcmS16Le), pcmSha256);
    }

    private sealed record ArchiveSettings(string CatalogPath, string Host, int Port, string Root,
        string User, string Password, string HostKeySha256);

    private sealed record ArchiveReceipt(string Path, int SampleRate, int Samples, byte[] PcmSha256, long PacketBytes);
}
