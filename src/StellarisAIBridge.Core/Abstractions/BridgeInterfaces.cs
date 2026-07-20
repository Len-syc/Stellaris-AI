using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Core.Protocol;

namespace StellarisAIBridge.Core.Abstractions;

public interface IBridgeService
{
    event EventHandler<GameState>? StateUpdated;
    event EventHandler<AuditTrace>? AuditTraceAdded;
    Task<bool> PollOnceAsync(CancellationToken cancellationToken = default);
    Task PrepareForProfileSwitchAsync(string nextProfileId, CancellationToken cancellationToken = default);
    Task CaptureCurrentSnapshotAsync(CancellationToken cancellationToken = default);
    Task<TelemetrySnapshotComparison?> GetLatestTelemetryComparisonAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StoredTelemetryFrame>> GetTelemetryHistoryAsync(int limit = 2000, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StoredTelemetryRecord>> GetTelemetryRecordsAsync(string? recordType = null, string? search = null, int limit = 500, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AuditTrace>> GetRecentTracesAsync(int limit, CancellationToken cancellationToken = default);
    Task<BridgeStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<AuditClearResult> ClearAuditAsync(CancellationToken cancellationToken = default);
}

public interface ILiveLogMonitor
{
    Task<LivePollResult> PollAsync(CancellationToken cancellationToken = default);
    void Reset();
}

public interface IGameStateRepository
{
    Task<bool> HasLiveSnapshotAtOrAfterAsync(string sessionId, int sequence, CancellationToken cancellationToken);
    Task SaveLiveSnapshotAsync(string sessionId, int sequence, string gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken);
    Task SaveAdvisorSnapshotAsync(string campaignId, string sessionId, int sequence, GameDate gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredSnapshot>> GetAdvisorSnapshotsAsync(string campaignId, int sinceOrdinal, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredSnapshot>> GetLatestAdvisorSnapshotsAsync(string campaignId, int limit, CancellationToken cancellationToken);
    Task AddAdvisorEventAsync(string campaignId, string sessionId, int? uid, int? targetUid, GameDate gameDate, string eventType, IReadOnlyDictionary<string, object?> payload, string dedupeKey, CancellationToken cancellationToken);
    Task SaveTelemetryFrameAsync(string campaignId, string sessionId, int sequence, GameDate gameDate, string kind, int recordCount, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken);
    Task SaveTelemetryRecordsAsync(string campaignId, IReadOnlyList<TelemetryRecord> records, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredTelemetryFrame>> GetTelemetryFramesAsync(string campaignId, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredTelemetryRecord>> GetTelemetryRecordsAsync(string campaignId, string? recordType, string? search, int limit, CancellationToken cancellationToken);
}

public interface IAuditRepository
{
    Task<long> AddTraceAsync(AuditTraceDraft trace, CancellationToken cancellationToken);
    Task<IReadOnlyList<AuditTrace>> GetRecentTracesAsync(int limit, CancellationToken cancellationToken);
    Task<int> ClearTracesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredAdvisorEvent>> GetAdvisorEventsAsync(string campaignId, int sinceOrdinal, int limit, CancellationToken cancellationToken);
}

public interface ISavePreviewService
{
    Task<SavePreview> PreviewAsync(string path, CancellationToken cancellationToken);
}

public sealed record SaveParseResult(
    SavePreview Preview,
    string ReportPath,
    SaveDashboardSnapshot? DashboardSnapshot = null,
    SaveIndexInfo? IndexInfo = null);

public interface IStellarisSaveIndexer
{
    Task<SaveIndexBuildResult> IndexAsync(
        string profileId,
        string archiveDirectory,
        string saveFilePath,
        int retentionCount,
        CancellationToken cancellationToken = default);
    Task<SavePreview> PreviewAsync(string saveFilePath, CancellationToken cancellationToken = default);
    Task<SaveIndexInfo> GetStatusAsync(string archiveDirectory, CancellationToken cancellationToken = default);
    Task<SaveIndexInfo> PruneAsync(string archiveDirectory, int retentionCount, CancellationToken cancellationToken = default);
}

public interface ISaveProfileService
{
    string SaveGamesRoot { get; }
    string ArchiveRoot { get; }
    SaveProfile? ActiveProfile { get; }
    event EventHandler<SaveProfile?>? ActiveProfileChanged;
    event EventHandler<SaveDashboardSnapshot>? DashboardSnapshotUpdated;
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task UpdateSaveGamesRootAsync(string saveGamesRoot, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SaveProfile>> ScanAsync(CancellationToken cancellationToken = default);
    Task<SaveProfile?> ActivateAsync(string profileId, CancellationToken cancellationToken = default);
    Task<SaveParseResult> ParseAndArchiveAsync(string profileId, string saveFilePath, CancellationToken cancellationToken = default);
    Task<SaveProfile?> SyncGameLogAsync(string profileId, SaveLogBinding binding, CancellationToken cancellationToken = default);
    Task<SaveCampaignBinding> ConfirmCampaignBindingAsync(string profileId, string campaignId, CancellationToken cancellationToken = default);
    Task<SaveDashboardSnapshot?> GetLatestDashboardSnapshotAsync(string profileId, CancellationToken cancellationToken = default);
    Task<SaveIndexInfo> GetIndexStatusAsync(string profileId, CancellationToken cancellationToken = default);
    Task PruneSaveIndexesAsync(CancellationToken cancellationToken = default);
    Task StoreSnapshotAsync(string profileId, string sessionId, int sequence, string gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken = default);
}

public sealed record StoredSnapshot(string SessionId, int Sequence, int Ordinal, string GameDate, IReadOnlyDictionary<string, object?> Payload);
public sealed record StoredAdvisorEvent(string GameDate, string EventType, int? Uid, int? TargetUid, IReadOnlyDictionary<string, object?> Payload);
public sealed record StoredTelemetryFrame(string SessionId, int Sequence, int Ordinal, string GameDate, string Kind, int RecordCount, DateTimeOffset WallTime, IReadOnlyDictionary<string, object?> Payload);
public sealed record StoredTelemetryRecord(string RecordType, string SessionId, int Sequence, string GameDate, IReadOnlyDictionary<string, string> Fields, DateTimeOffset WallTime);
public sealed record AuditTraceDraft(string SessionId, DateTimeOffset WallTime, string GameDate, string Kind, string Source, string Summary, IReadOnlyDictionary<string, object?> Data);
public sealed record TelemetryMetricDelta(string Key, string Label, double CurrentValue, double Delta);
public sealed record TelemetrySnapshotComparison(string CurrentGameDate, string PreviousGameDate, IReadOnlyList<TelemetryMetricDelta> ResourceDeltas, int CountryDelta, int PlanetDelta, int FleetDelta, int ResearchDelta);
public sealed record AuditClearResult(int TraceRows, IReadOnlyList<string> Files);
public sealed record SavePreview(string Date, int PlayerCountryId, int CountryCount, int ReadableAiCount, int UidReadyCount, int UidMissingCount, bool Actionable, IReadOnlyDictionary<string, object?> ParseInfo, IReadOnlyList<string> Warnings);
