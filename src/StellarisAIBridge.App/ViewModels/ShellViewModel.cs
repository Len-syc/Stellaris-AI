using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.App.ViewModels;

public sealed partial class ShellViewModel : ObservableObject
{
    public OverviewViewModel Overview { get; }
    public PiAdvisorViewModel Advisor { get; }
    public SaveManagerViewModel SaveManager { get; }
    public KnowledgeViewModel Knowledge { get; }
    public AuditViewModel Audit { get; }
    public SettingsViewModel Settings { get; }
    public DashboardViewModel Dashboard { get; }

    [ObservableProperty] private object _currentPage;
    [ObservableProperty] private string _currentTitle = "存档管理";

    public ShellViewModel(
        OverviewViewModel overview,
        PiAdvisorViewModel advisor,
        SaveManagerViewModel saveManager,
        KnowledgeViewModel knowledge,
        AuditViewModel audit,
        SettingsViewModel settings,
        DashboardViewModel dashboard,
        IBridgeSettingsStore bridgeSettings)
    {
        Overview = overview;
        Advisor = advisor;
        SaveManager = saveManager;
        Knowledge = knowledge;
        Audit = audit;
        Settings = settings;
        Dashboard = dashboard;
        _currentPage = saveManager;
    }

    public async Task InitializeAsync()
    {
        await SaveManager.InitializeAsync();
        await Task.WhenAll(Overview.RefreshAsync(), Dashboard.RefreshAsync(), Audit.RefreshAsync(), Settings.LoadAsync());
        if (SaveManager.HasActiveProfile) Switch(Advisor, "AI");
        else
        {
            SaveManager.Status = "开始帝国对话前，请先选择一个存档以隔离聊天历史和快照。";
            Switch(SaveManager, "存档管理");
        }
    }

    [RelayCommand] private async Task ShowOverviewAsync() { Switch(Dashboard, "帝国态势"); await Dashboard.RefreshAsync(); }
    [RelayCommand]
    private async Task ShowAdvisorAsync()
    {
        if (!SaveManager.HasActiveProfile)
        {
            await SaveManager.RefreshAsync();
            if (!SaveManager.HasActiveProfile)
            {
                SaveManager.Status = "开始帝国对话前，请先选择一个存档以隔离聊天历史和快照。";
                Switch(SaveManager, "存档管理");
                return;
            }
        }
        Switch(Advisor, "AI");
    }
    [RelayCommand] private async Task ShowSaveManagerAsync() { Switch(SaveManager, "存档管理"); await SaveManager.RefreshAsync(); }
    [RelayCommand]
    private async Task ShowKnowledgeAsync()
    {
        Switch(Knowledge, "银河规则档案库");
        await Knowledge.RefreshAsync();
    }
    [RelayCommand] private async Task ShowAuditAsync() { Switch(Audit, "帝国情报追踪"); await Audit.RefreshAsync(); }
    [RelayCommand] private async Task ShowSettingsAsync() { Switch(Settings, "舰桥配置"); await Settings.LoadAsync(); }

    private void Switch(object page, string title)
    {
        CurrentPage = page;
        CurrentTitle = title;
    }
}
