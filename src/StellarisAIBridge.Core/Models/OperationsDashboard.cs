using System.Text.Json;
using System.Globalization;

namespace StellarisAIBridge.Core.Models;

/// <summary>
/// A deterministic, player-facing reading of the current empire state. It deliberately
/// reports observable pressure and deadlines rather than prescribing game actions.
/// </summary>
public enum OperationsSeverity
{
    Critical,
    Attention,
    Watch,
    Stable
}

public sealed record OperationsIssue(
    OperationsSeverity Severity,
    string Domain,
    string Title,
    string Entity,
    string Detail,
    string Timing,
    double Score);

public sealed record OperationsPlanetRisk(
    OperationsSeverity Severity,
    string Name,
    string System,
    double Population,
    double Unemployment,
    double FreeJobs,
    double FreeHousing,
    double? Stability,
    double Amenities,
    double Crime,
    string Pressure,
    double Score);

public sealed record OperationsRunway(
    OperationsSeverity Severity,
    string ResourceKey,
    double Stockpile,
    double MonthlyChange,
    double MonthsRemaining,
    string Timing,
    bool Strategic);

public sealed record OperationsThreat(
    OperationsSeverity Severity,
    string Empire,
    string Status,
    string MilitaryPower,
    double Opinion,
    double Trust,
    string Detail,
    double Score);

public sealed record OperationsChange(string Category, string Title, string Detail, double Magnitude);

public sealed record OperationsSupplyNode(
    string Id,
    string Stage,
    string Name,
    string Metric,
    string Detail,
    OperationsSeverity Severity,
    string Source,
    string GameDate);

public sealed record OperationsAgenda(
    string Id,
    string Title,
    string Stage,
    string Support,
    string Remaining,
    string Impact,
    string Position,
    string Source,
    string GameDate);

public sealed record OperationsDashboard(
    IReadOnlyList<OperationsIssue> Issues,
    IReadOnlyList<OperationsPlanetRisk> PlanetRisks,
    IReadOnlyList<OperationsRunway> Runways,
    IReadOnlyList<OperationsThreat> Threats,
    IReadOnlyList<OperationsChange> Changes)
{
    public IReadOnlyList<OperationsSupplyNode> SupplyNodes { get; init; } = [];
    public IReadOnlyList<OperationsAgenda> Agendas { get; init; } = [];
    public int CriticalCount => Issues.Count(issue => issue.Severity == OperationsSeverity.Critical);
    public int AttentionCount => Issues.Count(issue => issue.Severity == OperationsSeverity.Attention);
    public int WatchCount => Issues.Count(issue => issue.Severity == OperationsSeverity.Watch);
}

public static class OperationsDashboardBuilder
{
    private static readonly HashSet<string> StrategicResources = new(StringComparer.Ordinal)
    {
        "volatile_motes", "exotic_gases", "rare_crystals", "sr_living_metal", "sr_zro", "sr_dark_matter", "nanites", "advanced_logic"
    };

    private static readonly Dictionary<string, string> ResourceNames = new(StringComparer.Ordinal)
    {
        ["energy"] = "能源币", ["minerals"] = "矿物", ["food"] = "食物", ["consumer_goods"] = "消费品", ["alloys"] = "合金", ["unity"] = "凝聚力",
        ["volatile_motes"] = "易爆微粒", ["exotic_gases"] = "异星天然气", ["rare_crystals"] = "稀有水晶", ["sr_living_metal"] = "活体金属",
        ["sr_zro"] = "泽珞", ["sr_dark_matter"] = "暗物质", ["nanites"] = "纳米机器人", ["advanced_logic"] = "先进逻辑"
    };

    /// <summary>
    /// Rules are intentionally small and explainable: unemployed population, social pressure,
    /// exhausted capacity, negative-resource runway, war, and hostile/superior neighbours all
    /// create entries with their raw inputs shown.
    /// </summary>
    public static OperationsDashboard Build(
        GameState state,
        IReadOnlyDictionary<string, object?>? previousTelemetry = null,
        IReadOnlyDictionary<string, object?>? latestTelemetry = null,
        SaveDashboardSnapshot? saveSnapshot = null)
    {
        var issues = new List<OperationsIssue>();
        var risks = new List<OperationsPlanetRisk>();
        var runways = BuildRunways(state, issues);
        BuildPlanetPressure(state, issues, risks);
        var threats = BuildThreats(state, issues);
        var changes = BuildChanges(previousTelemetry, latestTelemetry);

        return new OperationsDashboard(
            issues.OrderByDescending(issue => issue.Score).ThenBy(issue => issue.Title).ToArray(),
            risks.OrderByDescending(risk => risk.Score).ThenBy(risk => risk.Name).ToArray(),
            runways.OrderBy(runway => runway.MonthsRemaining).ThenBy(runway => runway.ResourceKey).ToArray(),
            threats.OrderByDescending(threat => threat.Score).ThenBy(threat => threat.Empire).ToArray(),
            changes.OrderByDescending(change => change.Magnitude).ThenBy(change => change.Title).ToArray())
        {
            SupplyNodes = BuildSupplyNodes(state, runways, saveSnapshot),
            Agendas = saveSnapshot?.Agendas.Select(agenda => new OperationsAgenda(
                agenda.Id, agenda.Title, agenda.Stage, agenda.Support, agenda.Remaining, agenda.Impact, agenda.Position,
                "存档", saveSnapshot.GameDate)).ToArray() ?? []
        };
    }

    private static List<OperationsSupplyNode> BuildSupplyNodes(GameState state, IReadOnlyList<OperationsRunway> runways, SaveDashboardSnapshot? saveSnapshot)
    {
        var nodes = new List<OperationsSupplyNode>();
        AddPlanetNode("mining", "资源产地", "minerals", "矿物", OperationsSeverity.Stable);
        var strategic = runways.FirstOrDefault(runway => runway.Strategic);
        if (strategic is not null)
        {
            var resource = ResourceNames.GetValueOrDefault(strategic.ResourceKey, strategic.ResourceKey);
            nodes.Add(new OperationsSupplyNode(
                $"runway:{strategic.ResourceKey}", "精炼环节", resource,
                $"{resource} {strategic.MonthlyChange:+0.0;-0.0;0} / 月",
                $"库存 {strategic.Stockpile:N0} · {strategic.Timing}", strategic.Severity, "SAIB2", state.Date.ToString()));
        }
        AddPlanetNode("forge", "工业环节", "alloys", "合金", OperationsSeverity.Stable);
        var fleet = state.SafeAdvisorFleets.Values.OrderByDescending(item => item.Power).FirstOrDefault();
        if (fleet is not null && (fleet.Power > 0 || fleet.Ships > 0))
            nodes.Add(new OperationsSupplyNode($"fleet:{fleet.FleetUid}", "消耗去向", string.IsNullOrWhiteSpace(fleet.Name) ? fleet.FleetUid : fleet.Name,
                $"战力 {fleet.Power:N0} · 舰船 {fleet.Ships:N0}", string.IsNullOrWhiteSpace(fleet.SystemUid) ? "军事舰队" : $"位置 {fleet.SystemUid}", OperationsSeverity.Stable, "SAIB2", state.Date.ToString()));
        AddPlanetNode("cities", "消耗去向", "consumer_goods", "消费品", OperationsSeverity.Stable);
        AddPlanetNode("science", "科研星球", "physics_research", "科研", OperationsSeverity.Stable, ["physics_research", "society_research", "engineering_research"]);
        var research = state.SafeAdvisorResearch.Values.OrderByDescending(item => item.Monthly).FirstOrDefault();
        if (research is not null && research.Monthly > 0)
            nodes.Add(new OperationsSupplyNode($"research:{research.Category}", "研究统筹", research.Category,
                $"{research.Monthly:N1} / 月", string.IsNullOrWhiteSpace(research.Current) ? "当前研究未导出" : $"当前：{research.Current} · {research.Progress:P0}", OperationsSeverity.Stable, "SAIB2", state.Date.ToString()));
        return nodes;

        void AddPlanetNode(string id, string stage, string preferredResource, string label, OperationsSeverity fallback, IReadOnlyList<string>? candidates = null)
        {
            var keys = candidates ?? [preferredResource];
            var planet = state.SafeAdvisorPlanets.Values
                .Select(item => new { Planet = item, Output = keys.Sum(key => item.Output?.GetValueOrDefault(key) ?? 0) })
                .Where(item => item.Output > 0)
                .OrderByDescending(item => item.Output)
                .FirstOrDefault();
            if (planet is null) return;
            var name = string.IsNullOrWhiteSpace(planet.Planet.Name) ? planet.Planet.PlanetUid : planet.Planet.Name;
            var details = saveSnapshot?.Colonies.FirstOrDefault(colony => string.Equals(colony.PlanetId, planet.Planet.PlanetUid, StringComparison.Ordinal));
            var savedDetail = details is { Buildings.Count: > 0 } ? $" · 存档建筑 {details.Buildings.Count:N0}" : "";
            nodes.Add(new OperationsSupplyNode($"{id}:{planet.Planet.PlanetUid}", stage, name,
                $"{label} +{planet.Output:N1} / 月", $"{(string.IsNullOrWhiteSpace(planet.Planet.SystemUid) ? "玩家殖民地" : planet.Planet.SystemUid)}{savedDetail}", fallback, details is null ? "SAIB2" : "SAIB2 + 存档", state.Date.ToString()));
        }
    }

    private static List<OperationsRunway> BuildRunways(GameState state, List<OperationsIssue> issues)
    {
        var player = state.Player;
        if (player is null) return [];

        var runways = new List<OperationsRunway>();
        foreach (var (resource, monthly) in player.SafeMonthlyIncome.Where(pair => pair.Value < 0))
        {
            var stockpile = player.SafeResources.GetValueOrDefault(resource);
            var months = Math.Max(0, stockpile / -monthly);
            var strategic = StrategicResources.Contains(resource);
            var severity = SeverityForRunway(months, strategic);
            var timing = months < 1 ? "不足 1 个月" : $"约 {Math.Floor(months):N0} 个月";
            var runway = new OperationsRunway(severity, resource, stockpile, monthly, months, timing, strategic);
            runways.Add(runway);

            if (severity is OperationsSeverity.Critical or OperationsSeverity.Attention)
            {
                var label = ResourceNames.GetValueOrDefault(resource, resource);
                issues.Add(new OperationsIssue(
                    severity,
                    strategic ? "战略资源" : "经济续航",
                    $"{label} 正在消耗库存",
                    "帝国库存",
                    $"库存 {stockpile:N0}，月度变化 {monthly:N1}，按当前速度可维持 {timing}。",
                    timing,
                    (severity == OperationsSeverity.Critical ? 920 : 610) + (strategic ? 40 : 0) + Math.Min(80, -monthly)));
            }
        }

        return runways;
    }

    private static void BuildPlanetPressure(GameState state, List<OperationsIssue> issues, List<OperationsPlanetRisk> risks)
    {
        foreach (var planet in state.SafeAdvisorPlanets.Values)
        {
            var name = string.IsNullOrWhiteSpace(planet.Name) ? planet.PlanetUid : planet.Name;
            var factors = new List<string>();
            var score = 0d;
            var severity = OperationsSeverity.Stable;

            if (planet.Unemployment > 0)
            {
                var level = planet.Unemployment >= 5 ? OperationsSeverity.Critical : OperationsSeverity.Attention;
                severity = Max(severity, level);
                score += 450 + planet.Unemployment * 60;
                factors.Add($"{planet.Unemployment:N0} 人失业");
                issues.Add(new OperationsIssue(
                    level,
                    "人口与岗位",
                    "失业人口需要处理",
                    name,
                    $"失业 {planet.Unemployment:N0}；空闲岗位 {planet.FreeJobs:N0}；空余住房 {planet.Housing:N0}。",
                    "现在",
                    700 + planet.Unemployment * 60));
            }

            if (planet.Stability is { } stability && stability < 50)
            {
                var level = stability < 40 ? OperationsSeverity.Critical : OperationsSeverity.Attention;
                severity = Max(severity, level);
                score += (50 - stability) * 18;
                factors.Add($"稳定度 {stability:N0}");
                issues.Add(new OperationsIssue(
                    level,
                    "殖民地秩序",
                    "稳定度低于安全线",
                    name,
                    $"稳定度 {stability:N1}；犯罪 {planet.Crime:N1}；舒适度 {planet.Amenities:N1}。",
                    "现在",
                    720 + (50 - stability) * 18));
            }

            if (planet.Crime >= 50)
            {
                var level = planet.Crime >= 75 ? OperationsSeverity.Critical : OperationsSeverity.Attention;
                severity = Max(severity, level);
                score += (planet.Crime - 40) * 9;
                factors.Add($"犯罪 {planet.Crime:N0}");
                issues.Add(new OperationsIssue(
                    level,
                    "殖民地秩序",
                    "犯罪率需要关注",
                    name,
                    $"犯罪 {planet.Crime:N1}；稳定度 {planet.Stability?.ToString("N1", CultureInfo.InvariantCulture) ?? "未导出"}。",
                    "现在",
                    590 + (planet.Crime - 40) * 9));
            }

            if (planet.Amenities < 0)
            {
                severity = Max(severity, OperationsSeverity.Attention);
                score += Math.Abs(planet.Amenities) * 12;
                factors.Add($"舒适度缺口 {Math.Abs(planet.Amenities):N0}");
                issues.Add(new OperationsIssue(
                    OperationsSeverity.Attention,
                    "殖民地秩序",
                    "舒适度出现缺口",
                    name,
                    $"舒适度 {planet.Amenities:N1}；稳定度 {planet.Stability?.ToString("N1", CultureInfo.InvariantCulture) ?? "未导出"}。",
                    "现在",
                    560 + Math.Abs(planet.Amenities) * 12));
            }

            if (planet.Population > 0 && planet.Housing <= 0)
            {
                severity = Max(severity, OperationsSeverity.Watch);
                score += 90;
                factors.Add("无空余住房");
                issues.Add(new OperationsIssue(
                    OperationsSeverity.Watch,
                    "人口容量",
                    "空余住房已耗尽",
                    name,
                    $"人口 {planet.Population:N1}；空余住房 {planet.Housing:N1}；空闲岗位 {planet.FreeJobs:N1}。",
                    "下一次人口增长前",
                    360));
            }

            if (planet.Population > 0 && planet.FreeJobs <= 0)
            {
                severity = Max(severity, OperationsSeverity.Watch);
                score += 80;
                factors.Add("无空闲岗位");
                if (planet.Unemployment <= 0)
                {
                    issues.Add(new OperationsIssue(
                        OperationsSeverity.Watch,
                        "人口容量",
                        "空闲岗位已耗尽",
                        name,
                        $"人口 {planet.Population:N1}；空闲岗位 {planet.FreeJobs:N1}；空余住房 {planet.Housing:N1}。",
                        "下一次人口增长前",
                        330));
                }
            }

            if ((planet.FreeBuildingSlots > 0 || planet.FreeDistrictSlots > 0) && (planet.Unemployment > 0 || planet.FreeJobs <= 0))
            {
                severity = Max(severity, OperationsSeverity.Watch);
                score += 70;
                var capacity = planet.FreeBuildingSlots + planet.FreeDistrictSlots;
                factors.Add($"可用建设容量 {capacity:N0}");
                issues.Add(new OperationsIssue(
                    OperationsSeverity.Watch,
                    "建设容量",
                    "已有空闲建设容量",
                    name,
                    $"空建筑槽 {planet.FreeBuildingSlots:N0}；空区划槽 {planet.FreeDistrictSlots:N0}；失业 {planet.Unemployment:N0}；空闲岗位 {planet.FreeJobs:N0}。",
                    "现在",
                    340 + capacity * 5));
            }

            if (severity != OperationsSeverity.Stable)
            {
                risks.Add(new OperationsPlanetRisk(
                    severity,
                    name,
                    planet.SystemUid,
                    planet.Population,
                    planet.Unemployment,
                    planet.FreeJobs,
                    planet.Housing,
                    planet.Stability,
                    planet.Amenities,
                    planet.Crime,
                    string.Join(" · ", factors),
                    score));
            }
        }
    }

    private static List<OperationsThreat> BuildThreats(GameState state, List<OperationsIssue> issues)
    {
        var player = state.Player;
        if (player is null) return [];

        var threats = new List<OperationsThreat>();
        foreach (var relation in player.SafeRelations.Values)
        {
            var target = state.CountriesByUid.GetValueOrDefault(relation.TargetUid ?? relation.TargetCountryId);
            var targetName = string.IsNullOrWhiteSpace(target?.Name) ? $"帝国 {relation.TargetCountryId}" : target.Name;
            var power = PowerScore(relation.MilitaryPower);
            var hostile = relation.AtWar || relation.Hostile || relation.Rival;
            if (!hostile && power < 4) continue;

            var severity = relation.AtWar
                ? OperationsSeverity.Critical
                : hostile && power >= 4 ? OperationsSeverity.Attention
                : hostile ? OperationsSeverity.Watch
                : OperationsSeverity.Stable;
            var status = relation.AtWar ? "交战" : relation.Hostile ? "敌对" : relation.Rival ? "宿敌" : "军力关注";
            var detail = $"军力：{PowerLabel(relation.MilitaryPower)}；好感 {relation.Opinion:N0}；信任 {relation.Trust:N0}";
            var score = (relation.AtWar ? 900 : hostile ? 360 : 110) + power * 90 - Math.Min(0, relation.Opinion);
            threats.Add(new OperationsThreat(severity, targetName, status, PowerLabel(relation.MilitaryPower), relation.Opinion, relation.Trust, detail, score));

            if (severity is OperationsSeverity.Critical or OperationsSeverity.Attention)
            {
                issues.Add(new OperationsIssue(
                    severity,
                    "外交与战事",
                    relation.AtWar ? "正在交战" : "敌对强权需要关注",
                    targetName,
                    detail,
                    relation.AtWar ? "现在" : "持续观察",
                    score));
            }
        }
        return threats;
    }

    private static List<OperationsChange> BuildChanges(IReadOnlyDictionary<string, object?>? previous, IReadOnlyDictionary<string, object?>? latest)
    {
        if (previous is null || latest is null) return [];
        var changes = new List<OperationsChange>();
        foreach (var (key, label) in new[]
        {
            ("country_count", "已知帝国数"), ("planet_count", "殖民地数"), ("fleet_count", "舰队数"), ("ship_count", "舰艇数"), ("research_count", "科研领域数")
        })
        {
            var delta = Number(latest.GetValueOrDefault(key)) - Number(previous.GetValueOrDefault(key));
            if (Math.Abs(delta) < 0.001) continue;
            changes.Add(new OperationsChange("帝国变化", label, $"{Signed(delta)}（与上一个本地快照相比）", Math.Abs(delta)));
        }

        var beforeResources = Object(previous.GetValueOrDefault("resources"));
        var afterResources = Object(latest.GetValueOrDefault("resources"));
        foreach (var key in afterResources.Keys.Union(beforeResources.Keys, StringComparer.Ordinal))
        {
            var delta = Number(afterResources.GetValueOrDefault(key)) - Number(beforeResources.GetValueOrDefault(key));
            var baseline = Math.Max(1, Math.Abs(Number(beforeResources.GetValueOrDefault(key))));
            if (Math.Abs(delta) < 1 || Math.Abs(delta) / baseline < 0.05) continue;
            var label = ResourceNames.GetValueOrDefault(key, key);
            changes.Add(new OperationsChange("库存变化", label, $"{Signed(delta)}（与上一个本地快照相比）", Math.Abs(delta)));
        }
        return changes;
    }

    private static OperationsSeverity SeverityForRunway(double months, bool strategic) => months switch
    {
        <= 6 => OperationsSeverity.Critical,
        <= 24 when strategic => OperationsSeverity.Attention,
        <= 12 => OperationsSeverity.Attention,
        _ => OperationsSeverity.Watch
    };

    private static OperationsSeverity Max(OperationsSeverity first, OperationsSeverity second) => (OperationsSeverity)Math.Min((int)first, (int)second);
    private static int PowerScore(string power) => power.ToLowerInvariant() switch { "overwhelming" => 5, "superior" => 4, "equivalent" => 3, "inferior" => 2, "pathetic" => 1, _ => 0 };
    private static string PowerLabel(string power) => power.ToLowerInvariant() switch { "overwhelming" => "压倒性", "superior" => "优于我方", "equivalent" => "相当", "inferior" => "弱于我方", "pathetic" => "远弱于我方", _ => "未知" };
    private static string Signed(double value) => $"{(value >= 0 ? "+" : "")}{value:N0}";
    private static IReadOnlyDictionary<string, object?> Object(object? value) => value is IReadOnlyDictionary<string, object?> values
        ? values
        : value is JsonElement { ValueKind: JsonValueKind.Object } element
            ? element.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value, StringComparer.Ordinal)
            : new Dictionary<string, object?>();
    private static double Number(object? value) => value switch
    {
        double number => number, float number => number, int number => number, long number => number, decimal number => (double)number,
        JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out var number) => number,
        _ when double.TryParse(value?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) => number,
        _ => 0
    };
}
