using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.App.ViewModels;

public sealed partial class OverviewViewModel : ObservableObject
{
    private static readonly (string Key, string Label)[] ResourceCatalog =
    [
        ("energy", "能量币"), ("minerals", "矿物"), ("food", "食物"), ("consumer_goods", "消费品"),
        ("alloys", "合金"), ("unity", "凝聚力"), ("volatile_motes", "易爆微粒"), ("exotic_gases", "异星天然气"),
        ("rare_crystals", "稀有水晶"), ("sr_living_metal", "活体金属"), ("sr_zro", "泽洛"),
        ("sr_dark_matter", "暗物质"), ("nanites", "纳米机器人"), ("advanced_logic", "先进逻辑"),
    ];

    private readonly IBridgeService _bridge;
    private GameState? _state;
    [ObservableProperty] private string _connectionStatus = "正在连接日志…";
    [ObservableProperty] private string _snapshotAge = "尚无快照";
    [ObservableProperty] private string _gameDate = "—";
    [ObservableProperty] private int _countryCount;
    [ObservableProperty] private int _planetCount;
    [ObservableProperty] private int _fleetCount;
    [ObservableProperty] private int _researchCount;
    [ObservableProperty] private int _queueCount;
    [ObservableProperty] private string _empireName = "—";
    [ObservableProperty] private int _snapshotSequence;
    [ObservableProperty] private double _energy;
    [ObservableProperty] private double _minerals;
    [ObservableProperty] private double _food;
    [ObservableProperty] private double _consumerGoods;
    [ObservableProperty] private double _alloys;
    [ObservableProperty] private double _unity;
    [ObservableProperty] private double _energyIncome;
    [ObservableProperty] private double _alloysIncome;
    [ObservableProperty] private double _unityIncome;
    [ObservableProperty] private double _fleetPower;
    [ObservableProperty] private int _shipCount;
    [ObservableProperty] private string _protocolDetail = "等待 SAIB2 完整快照";
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private string _lastParsedAt = "—";
    [ObservableProperty] private int _snapshotRecordCount;
    [ObservableProperty] private int _parseErrorCount;
    [ObservableProperty] private string _selectedTrendMetric = "energy";
    [ObservableProperty] private Geometry _resourceTrendGeometry = Geometry.Empty;
    [ObservableProperty] private Geometry _resourceTrendAreaGeometry = Geometry.Empty;
    [ObservableProperty] private string _trendCurrentValue = "—";
    [ObservableProperty] private string _trendDeltaValue = "等待历史快照";
    [ObservableProperty] private string _trendRangeLabel = "—";
    [ObservableProperty] private string _trendStartLabel = "—";
    [ObservableProperty] private string _trendEndLabel = "—";
    [ObservableProperty] private string _trendStatus = "等待第一份本地资源快照";
    [ObservableProperty] private bool _hasTrendData;
    [ObservableProperty] private string _rawRecordType = "";
    [ObservableProperty] private string _rawSearch = "";
    [ObservableProperty] private string _rawStatus = "等待本地日志记录";
    [ObservableProperty] private int _criticalIssueCount;
    [ObservableProperty] private int _attentionIssueCount;
    [ObservableProperty] private int _watchIssueCount;
    [ObservableProperty] private string _operationsStatus = "等待第一份完整实时快照";

    public ObservableCollection<TelemetryResourceRow> Resources { get; } = [];
    public ObservableCollection<TelemetryPlanetRow> Planets { get; } = [];
    public ObservableCollection<TelemetryFleetRow> Fleets { get; } = [];
    public ObservableCollection<TelemetryResearchRow> Research { get; } = [];
    public ObservableCollection<TelemetryCountryRow> Countries { get; } = [];
    public ObservableCollection<TelemetryRelationRow> Relations { get; } = [];
    public ObservableCollection<TelemetrySystemRow> Systems { get; } = [];
    public ObservableCollection<TelemetryEventRow> Events { get; } = [];
    public ObservableCollection<TelemetryRawRow> RawRecords { get; } = [];
    public ObservableCollection<TelemetryTrendPoint> TrendPoints { get; } = [];
    public ObservableCollection<OperationsIssueRow> OperationsIssues { get; } = [];
    public ObservableCollection<OperationsPlanetRiskRow> OperationsPlanetRisks { get; } = [];
    public ObservableCollection<OperationsRunwayRow> OperationsRunways { get; } = [];
    public ObservableCollection<OperationsThreatRow> OperationsThreats { get; } = [];
    public ObservableCollection<OperationsChangeRow> OperationsChanges { get; } = [];
    public IReadOnlyList<TelemetryTrendMetric> TrendMetrics { get; } = ResourceCatalog.Select(resource => new TelemetryTrendMetric(resource.Key, resource.Label)).ToArray();
    public IReadOnlyList<string> RawRecordTypes { get; } = ["", "BEGIN", "COUNTRY", "PROFILE", "ETHIC", "RELATION", "TAG", "SYSTEM", "ADVISOR_PLANET", "ADVISOR_FLEET", "ADVISOR_RESEARCH", "EVENT", "RESULT", "AGREEMENT", "END"];

    public OverviewViewModel(IBridgeService bridge)
    {
        _bridge = bridge;
        _bridge.StateUpdated += (_, state) => _ = Application.Current.Dispatcher.InvokeAsync(() =>
        {
            ApplyState(state);
            _ = LoadTelemetryAsync();
        });
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsRefreshing) return;
        try
        {
            IsRefreshing = true;
            await _bridge.PollOnceAsync();
            Apply(await _bridge.GetStatusAsync());
            await LoadTelemetryAsync();
        }
        catch (Exception exception) { ConnectionStatus = $"本地日志读取异常：{exception.Message}"; }
        finally { IsRefreshing = false; }
    }

    [RelayCommand]
    private async Task FilterRawAsync() => await LoadRawRecordsAsync();

    public string SelectedTrendLabel => TrendMetrics.FirstOrDefault(metric => string.Equals(metric.Key, SelectedTrendMetric, StringComparison.Ordinal))?.Label ?? "资源";

    partial void OnSelectedTrendMetricChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedTrendLabel));
        RebuildTrend();
    }

    private void Apply(BridgeStatus status)
    {
        ConnectionStatus = status.ProtocolError.Length > 0 ? "日志字段异常" : status.LiveProtocolSeen ? "SAIB2 本地已连接" : "等待 SAIB2 日志";
        SnapshotAge = status.SnapshotAgeSeconds is { } age ? $"{age:F0} 秒前" : "尚无快照";
        GameDate = string.IsNullOrWhiteSpace(status.GameDate) ? "—" : status.GameDate;
        CountryCount = status.CountryCount;
        PlanetCount = status.Planets;
        FleetCount = status.Fleets;
        ResearchCount = status.Research;
        QueueCount = status.ActiveTaskCount;
        ParseErrorCount = string.IsNullOrWhiteSpace(status.ProtocolError) ? 0 : 1;
    }

    private void ApplyState(GameState state)
    {
        _state = state;
        var player = state.Player;
        EmpireName = player?.Name ?? "未知帝国";
        GameDate = state.Date.ToString();
        SnapshotSequence = state.SnapshotSeq;
        SnapshotAge = state.SnapshotWallTime is { } time ? $"{Math.Max(0, (DateTimeOffset.UtcNow - time).TotalSeconds):F0} 秒前" : "—";
        LastParsedAt = state.SnapshotWallTime?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
        SnapshotRecordCount = state.SafeTelemetryRecords.Count;
        ParseErrorCount = state.Warnings?.Count ?? 0;
        CountryCount = state.CountriesById.Count;
        PlanetCount = state.SafeAdvisorPlanets.Count;
        FleetCount = state.SafeAdvisorFleets.Count;
        ResearchCount = state.SafeAdvisorResearch.Count;
        ApplySnapshotResources(player);
        FleetPower = state.SafeAdvisorFleets.Values.Sum(fleet => fleet.Power);
        ShipCount = state.SafeAdvisorFleets.Values.Sum(fleet => fleet.Ships);
        ProtocolDetail = state.SafeTelemetryRecords.Count == 0
            ? "等待 SAIB2 记录写入 game.log"
            : $"本地解析 {state.SafeTelemetryRecords.Count:N0} 条记录 · {string.Join(" / ", state.SafeTelemetryRecords.GroupBy(record => record.RecordType).OrderBy(group => group.Key).Select(group => $"{group.Key} {group.Count()}"))}";
        RebuildCurrentTables(state);
        RebuildOperationsDashboard();
    }

    private async Task LoadTelemetryAsync()
    {
        try
        {
            var history = await _bridge.GetTelemetryHistoryAsync();
            BuildHistory(history);
            await LoadRawRecordsAsync();
        }
        catch (Exception exception) { RawStatus = $"本地遥测查询异常：{exception.Message}"; }
    }

    private async Task LoadRawRecordsAsync()
    {
        try
        {
            var rows = await _bridge.GetTelemetryRecordsAsync(string.IsNullOrWhiteSpace(RawRecordType) ? null : RawRecordType, RawSearch, 500);
            var events = await _bridge.GetTelemetryRecordsAsync("EVENT", null, 500);
            RawRecords.ReplaceWith(rows.Select(row => new TelemetryRawRow(row.RecordType, row.GameDate, row.Sequence, row.WallTime.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), string.Join(" · ", row.Fields.Select(field => $"{field.Key}={field.Value}")), string.Join(Environment.NewLine, row.Fields.OrderBy(field => field.Key).Select(field => $"{field.Key} = {field.Value}")))));
            Events.ReplaceWith(events.Select(row => new TelemetryEventRow(row.GameDate, row.Fields.GetValueOrDefault("type", "unknown"), row.Fields.GetValueOrDefault("actor", "—"), row.Fields.GetValueOrDefault("target", "—"), string.Join(Environment.NewLine, row.Fields.OrderBy(field => field.Key).Select(field => $"{field.Key} = {field.Value}")))));
            RawStatus = rows.Count == 0 ? "没有符合筛选条件的本地 SAIB2 记录。" : $"已载入 {rows.Count:N0} 条本地记录";
        }
        catch (Exception exception) { RawStatus = $"原始记录读取失败：{exception.Message}"; }
    }

    private void RebuildCurrentTables(GameState state)
    {
        var player = state.Player;
        Resources.ReplaceWith(ResourceCatalog.Select(resource => new TelemetryResourceRow(resource.Label, Value(player?.SafeResources, resource.Key), Value(player?.SafeMonthlyIncome, resource.Key))));
        Planets.ReplaceWith(state.SafeAdvisorPlanets.Values.OrderBy(planet => planet.Name).Select(planet => new TelemetryPlanetRow(planet.Name, planet.SystemUid, planet.Population, planet.Housing, planet.Size, planet.Stability, planet.Happiness, planet.Amenities, planet.Crime, planet.Jobs, planet.FreeJobs, planet.Unemployment, planet.FreeBuildingSlots, planet.FreeDistrictSlots, Fields(planet.Output, planet.ProductionModifiers))));
        Fleets.ReplaceWith(state.SafeAdvisorFleets.Values.OrderByDescending(fleet => fleet.Power).Select(fleet => new TelemetryFleetRow(fleet.Name, fleet.SystemUid, fleet.Power, fleet.Ships, fleet.Role)));
        Research.ReplaceWith(state.SafeAdvisorResearch.Values.OrderBy(research => research.Category).Select(research => new TelemetryResearchRow(research.Category, research.Monthly, research.Current, research.Progress, research.Capability)));
        Countries.ReplaceWith(state.CountriesById.Values.OrderByDescending(country => country.IsPlayer).ThenBy(country => country.Name).Select(country => new TelemetryCountryRow(country.Name, country.IsPlayer ? "玩家" : "AI", country.AtWar ? "战争中" : "和平", country.Government, country.Origin, country.Personality, string.Join("、", country.SafeEthics), Fields(country.SafeResources, country.SafeMonthlyIncome))));
        Relations.ReplaceWith(state.CountriesById.Values.SelectMany(country => country.SafeRelations.Values.Select(relation => new TelemetryRelationRow(country.Name, state.CountriesByUid.GetValueOrDefault(relation.TargetUid ?? relation.TargetCountryId)?.Name ?? $"帝国 {relation.TargetCountryId}", relation.Opinion, relation.Trust, relation.MilitaryPower, relation.EconomyPower, relation.TechPower, RelationTags(relation)))).OrderBy(row => row.Source).ThenBy(row => row.Target));
        Systems.ReplaceWith(state.SafeSystems.Values.OrderBy(system => system.Name).Select(system => new TelemetrySystemRow(system.Name, state.CountriesByUid.GetValueOrDefault(system.OwnerUid ?? -1)?.Name ?? "无", system.HasColony, system.HasStarbase)));
    }

    private void BuildHistory(IReadOnlyList<StoredTelemetryFrame> history)
    {
        _history = history;
        RebuildTrend();
        RebuildOperationsDashboard();
    }
    private IReadOnlyList<StoredTelemetryFrame> _history = [];

    private void RebuildTrend()
    {
        var samples = _history
            .Select(frame => TryTrendValue(frame.Payload, SelectedTrendMetric, out var value) ? new TrendSample(frame.GameDate, value) : null)
            .Where(sample => sample is not null)
            .Cast<TrendSample>()
            .TakeLast(72)
            .ToArray();
        var maximum = Math.Max(1, samples.Select(sample => sample.Value).DefaultIfEmpty(1).Max());
        TrendPoints.ReplaceWith(samples.Select(sample => new TelemetryTrendPoint(sample.GameDate, sample.Value, maximum)));

        HasTrendData = samples.Length > 0;
        if (samples.Length == 0)
        {
            ResourceTrendGeometry = Geometry.Empty;
            ResourceTrendAreaGeometry = Geometry.Empty;
            TrendCurrentValue = "—";
            TrendDeltaValue = "等待历史快照";
            TrendRangeLabel = "—";
            TrendStartLabel = "—";
            TrendEndLabel = "—";
            TrendStatus = "等待第一份包含该资源的本地快照";
            return;
        }

        var minimum = samples.Min(sample => sample.Value);
        maximum = samples.Max(sample => sample.Value);
        var first = samples[0];
        var last = samples[^1];
        ResourceTrendGeometry = BuildTrendGeometry(samples, minimum, maximum, false);
        ResourceTrendAreaGeometry = BuildTrendGeometry(samples, minimum, maximum, true);
        TrendCurrentValue = FormatMetric(last.Value);
        TrendDeltaValue = FormatSigned(last.Value - first.Value);
        TrendRangeLabel = $"{FormatMetric(minimum)} — {FormatMetric(maximum)}";
        TrendStartLabel = first.GameDate;
        TrendEndLabel = last.GameDate;
        TrendStatus = $"{samples.Length} 个本地快照 · 库存变化";
    }

    private static bool TryTrendValue(IReadOnlyDictionary<string, object?> payload, string metric, out double value)
    {
        value = 0;
        if (!payload.TryGetValue("resources", out var resourceValues)) return false;
        var resources = Object(resourceValues);
        if (!resources.TryGetValue(metric, out var resourceValue)) return false;
        value = Number(resourceValue);
        return true;
    }

    private static StreamGeometry BuildTrendGeometry(IReadOnlyList<TrendSample> samples, double minimum, double maximum, bool closeToBaseline)
    {
        const double width = 1000;
        const double height = 240;
        const double verticalPadding = 18;
        var spread = Math.Max(0.0001, maximum - minimum);
        Point PointAt(int index)
        {
            var x = samples.Count == 1 ? width / 2 : width * index / (samples.Count - 1d);
            var y = height - verticalPadding - ((samples[index].Value - minimum) / spread * (height - verticalPadding * 2));
            return new Point(x, y);
        }

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var first = PointAt(0);
            if (closeToBaseline)
            {
                context.BeginFigure(new Point(first.X, height), true, true);
                context.LineTo(first, true, false);
            }
            else context.BeginFigure(first, false, false);

            for (var index = 1; index < samples.Count; index++) context.LineTo(PointAt(index), true, false);
            if (closeToBaseline) context.LineTo(new Point(PointAt(samples.Count - 1).X, height), true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static string FormatMetric(double value) => Math.Abs(value) switch
    {
        >= 1_000_000_000 => $"{value / 1_000_000_000:0.##}B",
        >= 1_000_000 => $"{value / 1_000_000:0.##}M",
        >= 10_000 => $"{value / 1_000:0.##}K",
        _ => value.ToString("N1", CultureInfo.InvariantCulture)
    };

    private static string FormatSigned(double value) => $"{(value >= 0 ? "+" : "")}{FormatMetric(value)}";

    private void ApplySnapshotResources(CountryState? player)
    {
        Energy = Value(player?.SafeResources, "energy"); Minerals = Value(player?.SafeResources, "minerals"); Food = Value(player?.SafeResources, "food"); ConsumerGoods = Value(player?.SafeResources, "consumer_goods"); Alloys = Value(player?.SafeResources, "alloys"); Unity = Value(player?.SafeResources, "unity");
        EnergyIncome = Value(player?.SafeMonthlyIncome, "energy"); AlloysIncome = Value(player?.SafeMonthlyIncome, "alloys"); UnityIncome = Value(player?.SafeMonthlyIncome, "unity");
    }

    private void RebuildOperationsDashboard()
    {
        if (_state is null)
        {
            CriticalIssueCount = 0;
            AttentionIssueCount = 0;
            WatchIssueCount = 0;
            OperationsIssues.Clear();
            OperationsPlanetRisks.Clear();
            OperationsRunways.Clear();
            OperationsThreats.Clear();
            OperationsChanges.Clear();
            OperationsStatus = "等待第一份完整实时快照";
            return;
        }

        var comparison = _history.TakeLast(2).ToArray();
        var dashboard = OperationsDashboardBuilder.Build(
            _state,
            comparison.Length == 2 ? comparison[0].Payload : null,
            comparison.Length == 2 ? comparison[1].Payload : null);

        CriticalIssueCount = dashboard.CriticalCount;
        AttentionIssueCount = dashboard.AttentionCount;
        WatchIssueCount = dashboard.WatchCount;
        OperationsStatus = dashboard.Issues.Count == 0
            ? "当前已导出的运营数据未发现需要处理的异常"
            : $"{dashboard.Issues.Count:N0} 项待处理事项 · 规则已在每项明细中展开";

        OperationsIssues.ReplaceWith(dashboard.Issues.Take(40).Select(issue => new OperationsIssueRow(
            SeverityLabel(issue.Severity), issue.Domain, issue.Title, issue.Entity, issue.Detail, issue.Timing)));
        OperationsPlanetRisks.ReplaceWith(dashboard.PlanetRisks.Take(20).Select(risk => new OperationsPlanetRiskRow(
            SeverityLabel(risk.Severity), risk.Name, risk.System, risk.Population, risk.Unemployment, risk.FreeJobs, risk.FreeHousing,
            risk.Stability, risk.Amenities, risk.Crime, risk.Pressure)));
        OperationsRunways.ReplaceWith(dashboard.Runways.Take(14).Select(runway => new OperationsRunwayRow(
            SeverityLabel(runway.Severity), ResourceLabel(runway.ResourceKey), runway.Stockpile, runway.MonthlyChange, runway.Timing,
            runway.Strategic ? "战略资源" : "常规资源")));
        OperationsThreats.ReplaceWith(dashboard.Threats.Take(12).Select(threat => new OperationsThreatRow(
            SeverityLabel(threat.Severity), threat.Empire, threat.Status, threat.MilitaryPower, threat.Opinion, threat.Trust, threat.Detail)));
        OperationsChanges.ReplaceWith(dashboard.Changes.Take(12).Select(change => new OperationsChangeRow(
            change.Category, change.Title, change.Detail)));
    }

    private static double Value(IReadOnlyDictionary<string, double>? values, string key) => values is not null && values.TryGetValue(key, out var value) ? value : 0;
    private static string SeverityLabel(OperationsSeverity severity) => severity switch
    {
        OperationsSeverity.Critical => "紧急",
        OperationsSeverity.Attention => "关注",
        OperationsSeverity.Watch => "观察",
        _ => "稳定"
    };
    private static string ResourceLabel(string key) => ResourceCatalog.FirstOrDefault(resource => string.Equals(resource.Key, key, StringComparison.Ordinal)).Label ?? key;
    private static string Fields(IReadOnlyDictionary<string, double>? first, IReadOnlyDictionary<string, double>? second) => string.Join(Environment.NewLine, (first ?? new Dictionary<string, double>()).Concat(second ?? new Dictionary<string, double>()).OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} = {pair.Value:N2}"));
    private static string RelationTags(RelationState relation) => string.Join(" · ", new[] { relation.AtWar ? "战争" : "", relation.Rival ? "宿敌" : "", relation.Friendly ? "友好" : "", relation.Hostile ? "敌对" : "", relation.Truce ? "停战" : "", relation.Federation ? "联邦" : "", relation.Subject ? "附庸" : "", relation.OpenBorders ? "开放边境" : "", relation.NonAggressionPact ? "互不侵犯" : "", relation.CommercialPact ? "商业协定" : "", relation.ResearchAgreement ? "科研协定" : "", relation.DefensivePact ? "防御协定" : "" }.Where(tag => tag.Length > 0));
    private static IReadOnlyDictionary<string, object?> Object(object? value) => value is IReadOnlyDictionary<string, object?> dictionary ? dictionary : value is JsonElement { ValueKind: JsonValueKind.Object } element ? element.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value) : new Dictionary<string, object?>();
    private static double Number(object? value) => value switch { double number => number, int number => number, long number => number, decimal number => (double)number, JsonElement { ValueKind: JsonValueKind.Number } element => element.GetDouble(), _ when double.TryParse(value?.ToString(), out var parsed) => parsed, _ => 0 };
    private sealed record TrendSample(string GameDate, double Value);
}

public sealed record TelemetryResourceRow(string Name, double Stockpile, double Monthly);
public sealed record TelemetryPlanetRow(string Name, string System, double Population, double Housing, double Size, double? Stability, double? Happiness, double Amenities, double Crime, double Jobs, double FreeJobs, double Unemployment, double FreeBuildings, double FreeDistricts, string Details);
public sealed record TelemetryFleetRow(string Name, string System, double Power, int Ships, string Role);
public sealed record TelemetryResearchRow(string Category, double Monthly, string Current, double Progress, string Capability);
public sealed record TelemetryCountryRow(string Name, string Role, string War, string Government, string Origin, string Personality, string Ethics, string Details);
public sealed record TelemetryRelationRow(string Source, string Target, double Opinion, double Trust, string Military, string Economy, string Technology, string Tags);
public sealed record TelemetrySystemRow(string Name, string Owner, bool HasColony, bool HasStarbase);
public sealed record TelemetryEventRow(string Date, string Type, string Actor, string Target, string Details);
public sealed record TelemetryRawRow(string Type, string Date, int Sequence, string ReceivedAt, string Summary, string Details);
public sealed record TelemetryTrendPoint(string Date, double Value, double Maximum);
public sealed record TelemetryTrendMetric(string Key, string Label);
public sealed record OperationsIssueRow(string Severity, string Domain, string Title, string Entity, string Detail, string Timing);
public sealed record OperationsPlanetRiskRow(string Severity, string Name, string System, double Population, double Unemployment, double FreeJobs, double FreeHousing, double? Stability, double Amenities, double Crime, string Pressure);
public sealed record OperationsRunwayRow(string Severity, string Resource, double Stockpile, double MonthlyChange, string Timing, string Kind);
public sealed record OperationsThreatRow(string Severity, string Empire, string Status, string MilitaryPower, double Opinion, double Trust, string Detail);
public sealed record OperationsChangeRow(string Category, string Title, string Detail);

internal static class OverviewCollectionExtensions
{
    public static void ReplaceWith<T>(this ObservableCollection<T> destination, IEnumerable<T> items)
    {
        destination.Clear();
        foreach (var item in items) destination.Add(item);
    }
}
