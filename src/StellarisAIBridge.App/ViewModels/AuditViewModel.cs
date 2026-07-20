using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.App.Services;

namespace StellarisAIBridge.App.ViewModels;

public sealed partial class AuditViewModel : ObservableObject
{
    private readonly IBridgeService _bridge;
    private readonly ISaveProfileService _saveProfiles;
    [ObservableProperty] private AuditTrace? _selectedTrace;
    [ObservableProperty] private string _selectedJson = "选择一条审计记录查看本地 JSON。";
    [ObservableProperty] private bool _clearConfirmationVisible;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _selectedKind = "";
    public ObservableCollection<AuditTrace> Traces { get; } = [];
    private ObservableCollection<AuditTrace> AllTraces { get; } = [];

    public AuditViewModel(IBridgeService bridge, ISaveProfileService saveProfiles)
    {
        _bridge = bridge;
        _saveProfiles = saveProfiles;
        _saveProfiles.ActiveProfileChanged += (_, _) => _ = Application.Current.Dispatcher.InvokeAsync(RefreshAsync);
        _bridge.AuditTraceAdded += (_, trace) => _ = Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (AllTraces.Count >= 200) AllTraces.RemoveAt(AllTraces.Count - 1);
            AllTraces.Insert(0, trace);
            ApplyFilter();
        });
    }

    public async Task RefreshAsync()
    {
        try
        {
            var entries = await _bridge.GetRecentTracesAsync(200);
            AllTraces.Clear();
            foreach (var trace in entries) AllTraces.Add(trace);
            ApplyFilter();
        }
        catch (Exception exception) { Status = $"刷新失败：{exception.Message}"; }
    }

    [RelayCommand] private void RequestClear() => ClearConfirmationVisible = true;
    [RelayCommand] private void CancelClear() => ClearConfirmationVisible = false;
    [RelayCommand] private void FilterTraceKind(string? kind) => SelectedKind = string.Equals(SelectedKind, kind, StringComparison.Ordinal) ? "" : kind ?? "";
    [RelayCommand] private async Task ExportAsync()
    {
        try
        {
            IEnumerable<AuditTrace> traces = SelectedTrace is null ? Traces : [SelectedTrace];
            var file = await AuditExportService.ExportAsync(traces);
            if (file is not null) Status = $"已导出到：{file}";
        }
        catch (Exception exception) { Status = $"导出失败：{exception.Message}"; }
    }
    [RelayCommand] private async Task ConfirmClearAsync()
    {
        try
        {
            var result = await _bridge.ClearAuditAsync();
            Traces.Clear();
            AllTraces.Clear();
            SelectedTrace = null;
            ClearConfirmationVisible = false;
            Status = $"已清理 {result.TraceRows} 条记录；删除文件：{string.Join("、", result.Files)}";
        }
        catch (Exception exception) { Status = $"清理失败：{exception.Message}"; }
    }

    partial void OnSelectedTraceChanged(AuditTrace? value) => SelectedJson = value is null ? "选择一条审计记录查看本地 JSON。" : JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
    partial void OnSelectedKindChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        Traces.Clear();
        var campaignId = _saveProfiles.ActiveProfile?.Id;
        foreach (var trace in AllTraces.Where(trace => MatchesCampaign(trace, campaignId) && (string.IsNullOrWhiteSpace(SelectedKind) || trace.Kind.Contains(SelectedKind, StringComparison.OrdinalIgnoreCase)))) Traces.Add(trace);
    }

    private static bool MatchesCampaign(AuditTrace trace, string? campaignId)
    {
        if (string.IsNullOrWhiteSpace(campaignId)) return false;
        // New records preserve the game's campaign_id separately from the local save context.
        // Prefer the latter so that a profile whose folder name differs from the mod ID still
        // sees its own trace history; retain the legacy campaign_id check for old databases.
        return Matches("context_id") || Matches("profile_id") || Matches("campaign_id");

        bool Matches(string key) => trace.Data.TryGetValue(key, out var value)
            && string.Equals(value?.ToString(), campaignId, StringComparison.OrdinalIgnoreCase);
    }
}
