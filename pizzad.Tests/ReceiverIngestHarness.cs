using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace pizzad.Tests;

internal sealed class ReceiverIngestHarness : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly string _directory;
    private readonly string _databasePath;

    private ReceiverIngestHarness(ServiceProvider services, EngineConfig config, string directory)
    {
        _services = services;
        _directory = directory;
        _databasePath = config.Storage.DatabasePath;
        AudioRoot = config.Storage.AudioRoot;
        Database = services.GetRequiredService<EngineDatabase>();
        Pipeline = services.GetRequiredService<EnginePipeline>();
        Control = services.GetRequiredService<IngestControlService>();
        Receivers = services.GetRequiredService<ReceiverDiversity>();
        Listener = services.GetRequiredService<CallstreamListener>();
    }

    internal EngineDatabase Database { get; }
    internal EnginePipeline Pipeline { get; }
    internal IngestControlService Control { get; }
    internal ReceiverDiversity Receivers { get; }
    internal CallstreamListener Listener { get; }
    internal string AudioRoot { get; }

    internal static async Task<ReceiverIngestHarness> CreateAsync(EngineConfig config)
    {
        var settings = config.Clone();
        var directory = Directory.CreateTempSubdirectory("pizzawave-receiver-ingest-").FullName;
        settings.ConfigPath = Path.Combine(directory, "pizzad.json");
        settings.Storage.DatabasePath = Path.Combine(directory, "calls.db");
        settings.Storage.AudioRoot = Path.Combine(directory, "audio");
        settings.Storage.AppDataRoot = Path.Combine(directory, "appdata");
        settings.TrunkRecorder.TalkgroupCatalogPath = Path.Combine(settings.Storage.AppDataRoot, "talkgroups.json");
        settings.Setup.Completed = true;
        settings.Transcription.Provider = "remote-faster-whisper";
        settings.Transcription.OpenAiBaseUrl = string.Empty;
        settings.Transcription.OpenAiApiKey = string.Empty;

        ServiceProvider? services = null;
        try
        {
            Directory.CreateDirectory(settings.Storage.AppDataRoot);
            var registrations = new ServiceCollection();
            registrations.AddLogging();
            registrations.AddSingleton(settings);
            registrations.AddSingleton<EngineDatabase>();
            registrations.AddSingleton<EventStream>();
            registrations.AddSingleton<CredentialStore>();
            registrations.AddSingleton<IngestControlService>();
            registrations.AddSingleton<ReceiverDiversity>();
            registrations.AddSingleton<EngineAlertService>();
            registrations.AddSingleton<TalkgroupCatalogService>();
            registrations.AddSingleton<TalkgroupResolver>();
            registrations.AddSingleton<CallAudioService>();
            registrations.AddSingleton<ConversationSegmentLinkageService>();
            registrations.AddSingleton<PoliceCodeService>();
            registrations.AddSingleton<TranscriptLocationService>();
            registrations.AddSingleton<CallAnchorExtractionService>();
            registrations.AddSingleton<TranscriptPostProcessingService>();
            registrations.AddSingleton<EmbeddingService>();
            registrations.AddSingleton<IncidentReconciliationService>();
            registrations.AddSingleton<RemoteBandwidthEstimatorService>();
            registrations.AddHttpClient<GeocodingService>();
            registrations.AddSingleton<AutomaticInsightsService>();
            registrations.AddSingleton<IncidentTargetMembershipShadowService>();
            registrations.AddSingleton<LiveTrActivityMonitor>();
            registrations.AddSingleton<EnginePipeline>();
            registrations.AddHttpClient(nameof(RemoteTranscriptionUploader));
            registrations.AddSingleton<RemoteTranscriptionUploader>();
            registrations.AddSingleton<RemoteTranscriptionHealthService>();
            registrations.AddSingleton<CallstreamListener>();
            services = registrations.BuildServiceProvider();

            await services.GetRequiredService<EngineDatabase>().InitializeAsync(CancellationToken.None);
            var harness = new ReceiverIngestHarness(services, settings, directory);
            // The new database has no pending work to recover. Leave the queue without consumers.
            harness.Control.CompleteStartupRecovery();
            return harness;
        }
        catch
        {
            await CleanUpAsync(services, settings.Storage.DatabasePath, directory);
            throw;
        }
    }

    // Tests that start the listener own stopping it before disposing the harness.
    public ValueTask DisposeAsync() => CleanUpAsync(_services, _databasePath, _directory);

    private static async ValueTask CleanUpAsync(ServiceProvider? services, string databasePath, string directory)
    {
        if (services is not null)
            await services.DisposeAsync();

        using var poolKey = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());
        SqliteConnection.ClearPool(poolKey);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}
