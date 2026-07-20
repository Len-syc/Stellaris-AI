using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.App.ViewModels;

public sealed partial class SaveManagerViewModel : ObservableObject
{
    private readonly ISaveProfileService _profiles;
    private readonly IBridgeService _bridge;
    private readonly IPiWebHost _piWebHost;
    private IReadOnlyList<SaveProfile> _allProfiles = [];
    private bool _activeProfileRefreshQueued;

    [ObservableProperty] private SaveProfile? _selectedProfile;
    [ObservableProperty] private SaveFileEntry? _selectedSaveFile;
    [ObservableProperty] private SaveProfile? _pendingActivation;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _sortMode = "最近修改";
    [ObservableProperty] private string _status = "正在读取本地存档目录…";
    [ObservableProperty] private string _previewStatus = "选择一个保存点即可检查存档数据。";
    [ObservableProperty] private string _saveGamesRootInput = "";
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isActivating;

    public ObservableCollection<SaveProfile> Profiles { get; } = [];
    public ObservableCollection<SaveTimelineEntry> TimelineEntries { get; } = [];
    public IReadOnlyList<string> SortModes { get; } = ["最近修改", "游戏日期", "快照数量"];
    public string SaveGamesRoot => _profiles.SaveGamesRoot;
    public string ArchiveRoot => _profiles.ArchiveRoot;
    public bool HasProfiles => Profiles.Count > 0;
    public bool HasSaveGamesRootChange => !SamePath(SaveGamesRootInput, SaveGamesRoot);
    public bool HasSelection => SelectedProfile is not null;
    public bool IsActivationConfirmationVisible => PendingActivation is not null;
    public bool HasActiveProfile => _profiles.ActiveProfile is not null;
    public string CurrentSaveName => _profiles.ActiveProfile?.DisplayName ?? "未选择存档";
    public string CurrentSaveStatus => _profiles.ActiveProfile is null
        ? "进入聊天前请选择存档"
        : $"{BindingStatusText(_profiles.ActiveProfile.LogBindingStatus)} · {_profiles.ActiveProfile.SnapshotCount} 个快照";
    public string SelectedBindingStatus => SelectedProfile is null ? "未选择存档" : BindingStatusText(SelectedProfile.LogBindingStatus);
    public string SelectedFolderLabel => SelectedProfile is null ? "—" : $"存档文件夹 · {SelectedProfile.AbsolutePath}";
    public string SelectedArchiveLabel => SelectedProfile is null ? "—" : $"本地归档 · {SelectedProfile.ArchiveDirectory}";
    public string SelectedSnapshotLabel => SelectedProfile is null ? "—" : $"{SelectedProfile.SnapshotCount} 个快照";

    public SaveManagerViewModel(ISaveProfileService profiles, IBridgeService bridge, IPiWebHost piWebHost)
    {
        _profiles = profiles;
        _bridge = bridge;
        _piWebHost = piWebHost;
        SaveGamesRootInput = _profiles.SaveGamesRoot;
        _profiles.ActiveProfileChanged += (_, profile) =>
        {
            QueueActiveProfileRefresh();
            _ = SyncPiContextAsync(profile);
        };
    }

    public async Task InitializeAsync() => await RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsRefreshing) return;
        var selectedId = SelectedProfile?.Id;
        try
        {
            IsRefreshing = true;
            _allProfiles = await _profiles.ScanAsync();
            ApplyFilterAndSort();
            SelectedProfile = Profiles.FirstOrDefault(profile => string.Equals(profile.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                ?? Profiles.FirstOrDefault(profile => profile.IsActive)
                ?? Profiles.FirstOrDefault();
            Status = Profiles.Count == 0
                ? $"未在 {SaveGamesRoot} 发现存档文件夹。"
                : $"已扫描 {Profiles.Count} 个存档文件夹 · 原始 .sav 文件只读。";
        }
        catch (Exception exception)
        {
            Status = $"无法读取存档目录：{exception.Message}";
        }
        finally
        {
            IsRefreshing = false;
            OnPropertyChanged(nameof(SaveGamesRoot));
            OnPropertyChanged(nameof(HasSaveGamesRootChange));
            OnPropertyChanged(nameof(HasProfiles));
            OnPropertyChanged(nameof(CurrentSaveName));
            OnPropertyChanged(nameof(CurrentSaveStatus));
        }
    }

    [RelayCommand(CanExecute = nameof(CanSetActive))]
    private void SetActive()
    {
        if (SelectedProfile is not { IsActive: false } selected || IsActivating) return;
        PendingActivation = selected;
    }

    private bool CanSetActive() => SelectedProfile is { IsActive: false } && !IsActivating;

    [RelayCommand]
    private void CancelActivation()
    {
        if (!IsActivating) PendingActivation = null;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmActivation))]
    private async Task ConfirmActivationAsync()
    {
        if (PendingActivation is not { } requested || IsActivating) return;
        try
        {
            IsActivating = true;
            Status = $"正在切换并加载 {requested.DisplayName}…";
            var previousProfileId = _profiles.ActiveProfile?.Id;
            if (!string.Equals(previousProfileId, requested.Id, StringComparison.OrdinalIgnoreCase))
            {
                await _piWebHost.StopRunsAsync();
                await _bridge.PrepareForProfileSwitchAsync(requested.Id);
            }
            var active = await _profiles.ActivateAsync(requested.Id);
            PendingActivation = null;
            if (active is null)
            {
                Status = "所选存档已不存在，请刷新目录后重试。";
                return;
            }
            await _piWebHost.SetContextAsync(active);
            string snapshotStatus;
            try
            {
                await _bridge.CaptureCurrentSnapshotAsync();
                snapshotStatus = "已获取当前完整快照。";
            }
            catch (Exception exception)
            {
                snapshotStatus = $"暂未获取快照：{exception.Message}";
            }
            await RefreshAsync();
            Status = $"已切换到存档 {active.DisplayName}；{snapshotStatus}";
        }
        catch (Exception exception)
        {
            Status = $"切换存档失败：{exception.Message}";
        }
        finally { IsActivating = false; }
    }

    private bool CanConfirmActivation() => PendingActivation is not null && !IsActivating;

    [RelayCommand]
    private async Task SyncGameLogAsync()
    {
        if (SelectedProfile is null) return;
        if (!SelectedProfile.IsActive)
        {
            Status = "请先将此存档设为当前存档，再同步 game.log。";
            return;
        }
        try
        {
            await _bridge.PollOnceAsync();
            var bridge = await _bridge.GetStatusAsync();
            if (!bridge.LiveProtocolSeen
                || !string.Equals(bridge.SnapshotKind, "full", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(bridge.CampaignId)
                || string.IsNullOrWhiteSpace(bridge.SessionId))
            {
                Status = "切换存档后，正在等待该存档生成新的完整 SAIB2 快照；请进入该存档并稍候，再同步 game.log。";
                return;
            }
            var binding = new SaveLogBinding(SelectedProfile.Id, bridge.CampaignId, bridge.SessionId, bridge.GameDate, bridge.SnapshotSequence, bridge.LiveProtocolSeen, DateTimeOffset.UtcNow);
            await _profiles.SyncGameLogAsync(SelectedProfile.Id, binding);
            Status = bridge.LiveProtocolSeen
                ? $"已记录当前 game.log 绑定；新的完整快照会写入 {SelectedProfile.SnapshotDirectory}。"
                : "尚未检测到可用的 SAIB2 game.log 记录；已保留绑定等待下次同步。";
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            Status = $"同步 game.log 失败：{exception.Message}";
        }
    }

    [RelayCommand]
    private async Task ConfirmCampaignBindingAsync()
    {
        if (SelectedProfile is not { IsActive: true, LogBinding: { ObservedCampaignId: { Length: > 0 } campaignId } } profile)
        {
            Status = "请先选择当前存档并同步可用的 SAIB2 game.log。";
            return;
        }
        try
        {
            await _profiles.ConfirmCampaignBindingAsync(profile.Id, campaignId);
            await RefreshAsync();
            Status = $"已确认“{profile.DisplayName}”与 SAIB2 战役 {campaignId} 的本地绑定；已重新解析最新存档。";
        }
        catch (Exception exception)
        {
            Status = $"确认战役绑定失败：{exception.Message}";
        }
    }

    [RelayCommand]
    private async Task ReparseAsync()
    {
        if (SelectedProfile is null || SelectedSaveFile is null) return;
        try
        {
            var profile = SelectedProfile;
            var save = SelectedSaveFile;
            PreviewStatus = "正在解析存档并写入本地报告…";
            var result = await _profiles.ParseAndArchiveAsync(profile.Id, save.AbsolutePath);
            var preview = result.Preview;
            PreviewStatus = preview.Actionable
                ? $"解析完成 · {preview.Date} · {preview.CountryCount} 个国家 · 报告已写入 {result.ReportPath}"
                : $"解析完成，但缺少可用 saib_uid：{string.Join(" ", preview.Warnings)} · 报告已写入 {result.ReportPath}";
        }
        catch (Exception exception)
        {
            PreviewStatus = $"存档解析异常：{exception.Message}";
        }
    }

    [RelayCommand]
    private void OpenSaveFolder() => OpenDirectory(SelectedProfile?.AbsolutePath);

    [RelayCommand]
    private void OpenSaveRoot() => OpenDirectory(SaveGamesRoot);

    [RelayCommand]
    private void BrowseSaveGamesRoot()
    {
        var initialDirectory = Directory.Exists(SaveGamesRootInput) ? SaveGamesRootInput : SaveGamesRoot;
        var dialog = new OpenFolderDialog
        {
            Title = "选择 Stellaris 存档根目录",
            InitialDirectory = Directory.Exists(initialDirectory) ? initialDirectory : null
        };
        if (dialog.ShowDialog() == true) SaveGamesRootInput = dialog.FolderName;
    }

    [RelayCommand(CanExecute = nameof(CanApplySaveGamesRoot))]
    private async Task ApplySaveGamesRootAsync()
    {
        if (!CanApplySaveGamesRoot()) return;
        try
        {
            await _profiles.UpdateSaveGamesRootAsync(SaveGamesRootInput);
            SaveGamesRootInput = _profiles.SaveGamesRoot;
            await RefreshAsync();
            Status = $"已切换存档目录：{SaveGamesRoot}。请从此目录中选择当前存档。";
        }
        catch (Exception exception)
        {
            Status = $"无法使用此存档目录：{exception.Message}";
        }
    }

    private bool CanApplySaveGamesRoot() => !IsRefreshing && !IsActivating && HasSaveGamesRootChange && !string.IsNullOrWhiteSpace(SaveGamesRootInput);

    [RelayCommand]
    private void OpenSnapshotFolder()
    {
        if (SelectedProfile is null) return;
        Directory.CreateDirectory(SelectedProfile.SnapshotDirectory);
        OpenDirectory(SelectedProfile.SnapshotDirectory);
    }

    [RelayCommand]
    private void OpenParseFolder()
    {
        if (SelectedProfile is null) return;
        Directory.CreateDirectory(SelectedProfile.ParseDirectory);
        OpenDirectory(SelectedProfile.ParseDirectory);
    }

    partial void OnSearchTextChanged(string value) => ApplyFilterAndSort();
    partial void OnSortModeChanged(string value) => ApplyFilterAndSort();
    partial void OnSaveGamesRootInputChanged(string value)
    {
        OnPropertyChanged(nameof(HasSaveGamesRootChange));
        ApplySaveGamesRootCommand.NotifyCanExecuteChanged();
    }
    partial void OnSelectedProfileChanged(SaveProfile? value)
    {
        SelectedSaveFile = value?.LatestSave;
        PreviewStatus = value is null
            ? "选择一个存档以检查保存点。"
            : value.Error is { Length: > 0 }
                ? $"存档目录读取异常：{value.Error}"
                : value.LatestSave is null
                    ? "此文件夹没有 .sav 保存点。"
                    : "选择“重新解析存档”以验证保存点中的 saib_uid。";
        RebuildTimeline(value);
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedBindingStatus));
        OnPropertyChanged(nameof(SelectedFolderLabel));
        OnPropertyChanged(nameof(SelectedArchiveLabel));
        OnPropertyChanged(nameof(SelectedSnapshotLabel));
        SetActiveCommand.NotifyCanExecuteChanged();
    }
    partial void OnPendingActivationChanged(SaveProfile? value)
    {
        OnPropertyChanged(nameof(IsActivationConfirmationVisible));
        ConfirmActivationCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsActivatingChanged(bool value)
    {
        SetActiveCommand.NotifyCanExecuteChanged();
        ConfirmActivationCommand.NotifyCanExecuteChanged();
        ApplySaveGamesRootCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsRefreshingChanged(bool value) => ApplySaveGamesRootCommand.NotifyCanExecuteChanged();

    private void ApplyFilterAndSort()
    {
        var filtered = _allProfiles.Where(profile =>
            string.IsNullOrWhiteSpace(SearchText)
            || profile.DisplayName.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase)
            || profile.FolderName.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase));
        filtered = SortMode switch
        {
            "游戏日期" => filtered.OrderByDescending(profile => profile.LatestSave?.GameDate ?? ""),
            "快照数量" => filtered.OrderByDescending(profile => profile.SnapshotCount).ThenByDescending(profile => profile.LastModified),
            _ => filtered.OrderByDescending(profile => profile.LastModified)
        };
        var ordered = filtered.OrderByDescending(profile => profile.IsActive).ToArray();
        Profiles.Clear();
        foreach (var profile in ordered) Profiles.Add(profile);
        OnPropertyChanged(nameof(HasProfiles));
    }

    private void RebuildTimeline(SaveProfile? profile)
    {
        TimelineEntries.Clear();
        if (profile is null) return;
        foreach (var save in profile.SaveFiles.Take(4).OrderBy(item => item.GameDate ?? "9999.99.99"))
            TimelineEntries.Add(new SaveTimelineEntry(save.GameDate ?? "未知日期", "保存点", save.FileName, false));
        foreach (var snapshot in profile.Snapshots.Take(4).OrderBy(item => item.GameDate ?? "9999.99.99"))
            TimelineEntries.Add(new SaveTimelineEntry(snapshot.GameDate ?? "未知日期", "快照", snapshot.FileName, true));
        if (profile.LogBinding is { } binding)
            TimelineEntries.Add(new SaveTimelineEntry(binding.GameDate, "game.log", binding.SessionId, false));
    }

    private static string BindingStatusText(SaveLogBindingStatus status) => status switch
    {
        SaveLogBindingStatus.Bound => "已完成绑定",
        SaveLogBindingStatus.WaitingForSnapshot => "等待生成快照",
        SaveLogBindingStatus.Mismatch => "game.log 会话不匹配",
        SaveLogBindingStatus.Unavailable => "存档不可用",
        _ => "等待 game.log"
    };

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
        try { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase); }
    }

    private void OpenDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            Status = "目录不可用，请刷新存档列表后重试。";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path!) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            Status = $"无法打开目录：{exception.Message}";
        }
    }

    private void QueueActiveProfileRefresh()
    {
        _ = Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (_activeProfileRefreshQueued) return;
            _activeProfileRefreshQueued = true;
            _ = RefreshAfterActiveProfileChangeAsync();
        });
    }

    private async Task SyncPiContextAsync(SaveProfile? profile)
    {
        try
        {
            await _piWebHost.SetContextAsync(profile);
        }
        catch (Exception exception)
        {
            await Application.Current.Dispatcher.InvokeAsync(() =>
                Status = $"Pi 存档上下文同步失败：{exception.Message}");
        }
    }

    private async Task RefreshAfterActiveProfileChangeAsync()
    {
        try
        {
            OnPropertyChanged(nameof(HasActiveProfile));
            OnPropertyChanged(nameof(CurrentSaveName));
            OnPropertyChanged(nameof(CurrentSaveStatus));
            await RefreshAsync();
        }
        finally { _activeProfileRefreshQueued = false; }
    }
}

public sealed record SaveTimelineEntry(string Date, string Kind, string Detail, bool IsSnapshot);
