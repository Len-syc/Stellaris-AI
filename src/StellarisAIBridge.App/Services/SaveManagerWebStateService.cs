using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using StellarisAIBridge.App.Models;
using StellarisAIBridge.App.ViewModels;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.App.Services;

/// <summary>
/// Converts the existing save-manager ViewModel into a narrow WebView read model.
/// Commands are still executed by the ViewModel so no save-management rule moves to JavaScript.
/// </summary>
public sealed class SaveManagerWebStateService
{
    private readonly SaveManagerViewModel _viewModel;

    public SaveManagerWebState Current { get; private set; }
    public event EventHandler<SaveManagerWebState>? StateChanged;

    public SaveManagerWebStateService(SaveManagerViewModel viewModel)
    {
        _viewModel = viewModel;
        Current = BuildState();
        _viewModel.PropertyChanged += OnViewModelChanged;
        _viewModel.Profiles.CollectionChanged += OnCollectionChanged;
        _viewModel.TimelineEntries.CollectionChanged += OnCollectionChanged;
    }

    public async Task RefreshAsync() => await _viewModel.RefreshAsync();

    public void SetSearch(string? search) => _viewModel.SearchText = search?.Trim() ?? string.Empty;

    public void SetSortMode(string? sortMode)
    {
        if (string.IsNullOrWhiteSpace(sortMode) || !_viewModel.SortModes.Contains(sortMode, StringComparer.Ordinal))
            throw new InvalidOperationException("不支持的存档排序方式。");
        _viewModel.SortMode = sortMode;
    }

    public void SelectProfile(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            _viewModel.SelectedProfile = null;
            return;
        }

        var profile = _viewModel.Profiles.FirstOrDefault(item => string.Equals(item.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null) throw new InvalidOperationException("找不到所选存档，请刷新列表后重试。");
        _viewModel.SelectedProfile = profile;
    }

    public void RequestActivation()
    {
        if (!_viewModel.SetActiveCommand.CanExecute(null))
            throw new InvalidOperationException("当前无法切换到该存档。");
        _viewModel.SetActiveCommand.Execute(null);
    }

    public async Task ConfirmActivationAsync()
    {
        if (!_viewModel.ConfirmActivationCommand.CanExecute(null))
            throw new InvalidOperationException("当前没有待确认的存档切换。");
        await _viewModel.ConfirmActivationCommand.ExecuteAsync(null);
    }

    public void CancelActivation() => _viewModel.CancelActivationCommand.Execute(null);

    public async Task SyncGameLogAsync()
    {
        if (!_viewModel.SyncGameLogCommand.CanExecute(null))
            throw new InvalidOperationException("请先选择当前存档，再同步 game.log。");
        await _viewModel.SyncGameLogCommand.ExecuteAsync(null);
    }

    public async Task ConfirmCampaignBindingAsync()
    {
        if (!_viewModel.ConfirmCampaignBindingCommand.CanExecute(null))
            throw new InvalidOperationException("当前存档没有可确认的战役绑定。");
        await _viewModel.ConfirmCampaignBindingCommand.ExecuteAsync(null);
    }

    public async Task ReparseAsync()
    {
        if (!_viewModel.ReparseCommand.CanExecute(null))
            throw new InvalidOperationException("当前存档没有可重新解析的保存点。");
        await _viewModel.ReparseCommand.ExecuteAsync(null);
    }

    public void SetSaveGamesRoot(string? root) => _viewModel.SaveGamesRootInput = root?.Trim() ?? string.Empty;

    public void BrowseSaveGamesRoot()
    {
        if (_viewModel.BrowseSaveGamesRootCommand.CanExecute(null))
            _viewModel.BrowseSaveGamesRootCommand.Execute(null);
    }

    public async Task ApplySaveGamesRootAsync()
    {
        if (!_viewModel.ApplySaveGamesRootCommand.CanExecute(null))
            throw new InvalidOperationException("请输入一个新的存档目录后再应用。");
        await _viewModel.ApplySaveGamesRootCommand.ExecuteAsync(null);
    }

    public void OpenDirectory(string? target)
    {
        switch (target)
        {
            case "save": _viewModel.OpenSaveFolderCommand.Execute(null); break;
            case "snapshots": _viewModel.OpenSnapshotFolderCommand.Execute(null); break;
            case "reports": _viewModel.OpenParseFolderCommand.Execute(null); break;
            case "root": _viewModel.OpenSaveRootCommand.Execute(null); break;
            default: throw new InvalidOperationException("不支持的目录操作。");
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs eventArgs) => Publish();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs) => Publish();

    private void Publish()
    {
        Current = BuildState();
        StateChanged?.Invoke(this, Current);
    }

    private SaveManagerWebState BuildState()
    {
        var selected = _viewModel.SelectedProfile;
        var items = _viewModel.Profiles.Select(profile => new SaveProfileWebItem(
            profile.Id,
            profile.DisplayName,
            BindingStatus(profile.LogBindingStatus),
            profile.LatestSave?.GameDate,
            profile.LatestSave?.FileName,
            profile.SaveFileCount,
            profile.SnapshotCount,
            profile.LastModified.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            profile.IsActive,
            profile.Error)).ToArray();

        SaveProfileWebDetail? detail = null;
        if (selected is not null)
        {
            detail = new SaveProfileWebDetail(
                selected.Id,
                selected.DisplayName,
                BindingStatus(selected.LogBindingStatus),
                _viewModel.PreviewStatus,
                selected.LatestSave?.FileName,
                selected.LatestSave?.GameDate,
                selected.SaveFileCount,
                selected.SnapshotCount,
                selected.IsActive,
                selected.IsActive,
                selected.IsActive && !string.IsNullOrWhiteSpace(selected.LogBinding?.ObservedCampaignId),
                selected.LatestSave is not null,
                _viewModel.TimelineEntries.Select(item => new SaveTimelineWebItem(item.Date, item.Kind, item.Detail, item.IsSnapshot)).ToArray());
        }

        return new SaveManagerWebState(
            "存档管理",
            _viewModel.Status,
            _viewModel.SaveGamesRootInput,
            _viewModel.SearchText,
            _viewModel.SortMode,
            _viewModel.SortModes.ToArray(),
            _viewModel.IsRefreshing,
            _viewModel.IsActivating,
            items,
            detail,
            _viewModel.PendingActivation is { } pending ? new SaveActivationWebRequest(pending.Id, pending.DisplayName) : null);
    }

    private static string BindingStatus(SaveLogBindingStatus status) => status switch
    {
        SaveLogBindingStatus.Bound => "已绑定 game.log",
        SaveLogBindingStatus.WaitingForSnapshot => "等待生成快照",
        SaveLogBindingStatus.Mismatch => "game.log 会话不匹配",
        SaveLogBindingStatus.Unavailable => "存档不可用",
        _ => "等待 game.log"
    };
}
