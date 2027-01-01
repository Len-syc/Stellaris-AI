using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StellarisAIBridge.App.Services;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.App.ViewModels;

public sealed partial class SettingsViewModel(
    IBridgeSettingsStore settings,
    GlobalHotkeyService globalHotkey,
    SavePreviewDialogService preview,
    ISaveProfileService saveProfiles) : ObservableObject
{
    [ObservableProperty] private string _logDirectory = "";
    [ObservableProperty] private string _wikiRoot = "";
    [ObservableProperty] private string _hotkey = "";
    [ObservableProperty] private double _pollSeconds;
    [ObservableProperty] private int _snapshotRetentionCount = 10;
    [ObservableProperty] private int _saveIndexRetentionCount = 5;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _savePreviewStatus = "可从任意 .sav 文件执行只读预览，不会改写原存档。";

    public Task LoadAsync()
    {
        var options = settings.Current;
        LogDirectory = options.LogDirectory;
        WikiRoot = options.WikiRoot;
        Hotkey = options.AdvisorHotkey;
        PollSeconds = options.SnapshotPollSeconds;
        SnapshotRetentionCount = options.SnapshotRetentionCount;
        SaveIndexRetentionCount = options.SaveIndexRetentionCount;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        IsBusy = true;
        try
        {
            if (!GlobalHotkeyService.IsValidGesture(Hotkey))
                throw new InvalidOperationException("全局热键格式无效；请使用例如 Ctrl+Shift+A 的组合。");

            var wikiRoot = WikiRoot.Trim();
            if (wikiRoot.Length > 0 && !System.IO.Path.IsPathFullyQualified(wikiRoot))
                throw new InvalidOperationException("Wiki 目录必须是绝对路径；留空则沿用安装位置或环境变量。");

            var previous = settings.Current;
            var wikiRootChanged = !string.Equals(wikiRoot, previous.WikiRoot, StringComparison.OrdinalIgnoreCase);
            var options = new BridgeOptions
            {
                Enabled = previous.Enabled,
                NavigationCollapsed = previous.NavigationCollapsed,
                TechnologyTreeRoot = previous.TechnologyTreeRoot,
                SaveGamesRoot = previous.SaveGamesRoot,
                WikiRoot = wikiRoot,
                LogDirectory = LogDirectory,
                SnapshotPollSeconds = PollSeconds,
                SnapshotTimeoutSeconds = previous.SnapshotTimeoutSeconds,
                SnapshotRetentionCount = SnapshotRetentionCount,
                SaveIndexRetentionCount = SaveIndexRetentionCount,
                AdvisorHotkey = Hotkey
            };
            await settings.SaveAsync(options);
            await saveProfiles.PruneSaveIndexesAsync();
            await LoadAsync();
            Status = globalHotkey.Update(Hotkey)
                ? "设置已保存。"
                : $"设置已保存，但全局热键注册失败（Windows 错误 {globalHotkey.LastError}）；请更换组合键。";
            if (wikiRootChanged) Status += " Wiki 目录将在重新启动应用后生效；不会自动迁移数据。";
        }
        catch (Exception exception)
        {
            Status = $"保存失败：{exception.Message}";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task PreviewSaveAsync()
    {
        IsBusy = true;
        try
        {
            var result = await preview.PickAndPreviewAsync();
            if (result is not null)
                SavePreviewStatus = $"{result.Date} · 国家 {result.CountryCount} · 可读 AI {result.ReadableAiCount} · 可用 UID {result.UidReadyCount} · 可操作：{result.Actionable}";
        }
        catch (Exception exception)
        {
            SavePreviewStatus = $"预览失败：{exception.Message}";
        }
        finally { IsBusy = false; }
    }
}
