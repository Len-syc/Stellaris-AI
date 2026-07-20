namespace StellarisAIBridge.App.Models;

/// <summary>JSON-safe projection for the save-management WebView.</summary>
public sealed record SaveManagerWebState(
    string Title,
    string Status,
    string SaveGamesRoot,
    string SearchText,
    string SortMode,
    IReadOnlyList<string> SortModes,
    bool IsRefreshing,
    bool IsActivating,
    IReadOnlyList<SaveProfileWebItem> Profiles,
    SaveProfileWebDetail? SelectedProfile,
    SaveActivationWebRequest? PendingActivation);

public sealed record SaveProfileWebItem(
    string Id,
    string Name,
    string BindingStatus,
    string? GameDate,
    string? LatestSaveName,
    int SaveFileCount,
    int SnapshotCount,
    string LastModified,
    bool IsActive,
    string? Error);

public sealed record SaveProfileWebDetail(
    string Id,
    string Name,
    string BindingStatus,
    string PreviewStatus,
    string? LatestSaveName,
    string? LatestGameDate,
    int SaveFileCount,
    int SnapshotCount,
    bool IsActive,
    bool CanSyncLog,
    bool CanConfirmCampaignBinding,
    bool CanReparse,
    IReadOnlyList<SaveTimelineWebItem> Timeline);

public sealed record SaveTimelineWebItem(string Date, string Kind, string Detail, bool IsSnapshot);

public sealed record SaveActivationWebRequest(string ProfileId, string ProfileName);
