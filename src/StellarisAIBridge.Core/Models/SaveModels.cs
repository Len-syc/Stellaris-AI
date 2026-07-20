using StellarisAIBridge.Core.Abstractions;

namespace StellarisAIBridge.Core.Models;

public enum SaveLogBindingStatus
{
    WaitingForLog,
    WaitingForSnapshot,
    Bound,
    Mismatch,
    Unavailable
}

public enum SaveIndexState
{
    Missing,
    Building,
    Ready,
    Failed,
    Stale
}

public sealed record SaveIndexVersion(
    string FileName,
    string GameDate,
    string SourceFileName,
    string Fingerprint,
    string ParserVersion,
    DateTimeOffset ParsedAt,
    long LengthBytes);

public sealed record SaveIndexInfo(
    SaveIndexState State,
    string ParserVersion,
    SaveIndexVersion? Current,
    IReadOnlyList<SaveIndexVersion> Versions,
    DateTimeOffset UpdatedAt,
    string? Message = null);

public sealed record SaveIndexBuildResult(
    SavePreview Preview,
    SaveDashboardSnapshot DashboardSnapshot,
    SaveIndexInfo IndexInfo);

public sealed record SaveFileEntry(
    string FileName,
    string AbsolutePath,
    string? GameDate,
    long LengthBytes,
    DateTimeOffset LastWriteTime);

public sealed record SaveSnapshotEntry(
    string FileName,
    string AbsolutePath,
    string? GameDate,
    int? Sequence,
    DateTimeOffset CreatedAt);

public sealed record SaveLogBinding(
    string ProfileId,
    string ObservedCampaignId,
    string SessionId,
    string GameDate,
    int SnapshotSequence,
    bool LiveProtocolSeen,
    DateTimeOffset SyncedAt);

/// <summary>
/// An explicit local acknowledgement that a save-folder profile belongs to a SAIB2 campaign.
/// Folder names are not a safe campaign identity by themselves.
/// </summary>
public sealed record SaveCampaignBinding(
    string ProfileId,
    string CampaignId,
    DateTimeOffset ConfirmedAt);

/// <summary>
/// The durable, player-facing projection of one full gamestate.  It intentionally keeps only
/// facts the dashboard can explain; the parser report retains diagnostics for unsupported data.
/// </summary>
public sealed record SaveDashboardSnapshot(
    string ParserVersion,
    string SourceFileName,
    string GameDate,
    string CampaignId,
    int? PlayerCountryId,
    int? PlayerUid,
    DateTimeOffset ParsedAt,
    IReadOnlyList<SaveColonyFact> Colonies,
    IReadOnlyList<SaveAgendaFact> Agendas,
    IReadOnlyList<SaveIndustryFact> Industries,
    IReadOnlyList<string> Warnings,
    bool IsAccepted = true);

public sealed record SaveColonyFact(
    string PlanetId,
    string Name,
    string SystemId,
    string Specialization,
    IReadOnlyList<string> Buildings,
    IReadOnlyList<string> Districts,
    IReadOnlyDictionary<string, double> Output,
    IReadOnlyDictionary<string, double> Upkeep);

public sealed record SaveAgendaFact(
    string Id,
    string Title,
    string Stage,
    string Support,
    string Remaining,
    string Impact,
    string Position);

public sealed record SaveIndustryFact(
    string Id,
    string Kind,
    string Name,
    string PlanetId,
    IReadOnlyDictionary<string, double> Output,
    IReadOnlyDictionary<string, double> Upkeep);

public sealed record SaveProfile(
    string Id,
    string FolderName,
    string AbsolutePath,
    string ArchiveDirectory,
    string ParseDirectory,
    string SnapshotDirectory,
    IReadOnlyList<SaveFileEntry> SaveFiles,
    IReadOnlyList<SaveSnapshotEntry> Snapshots,
    DateTimeOffset LastModified,
    SaveLogBinding? LogBinding,
    SaveLogBindingStatus LogBindingStatus,
    bool IsActive,
    string? Error = null,
    SaveCampaignBinding? CampaignBinding = null,
    string? CountryName = null)
{
    public string DisplayName => string.IsNullOrWhiteSpace(CountryName) ? FolderName : CountryName;
    public SaveFileEntry? LatestSave => SaveFiles.Count > 0 ? SaveFiles[0] : null;
    public int SaveFileCount => SaveFiles.Count;
    public int SnapshotCount => Snapshots.Count;
}
