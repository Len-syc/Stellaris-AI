using StellarisAIBridge.Core.Models;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class OperationsDashboardBuilderTests
{
    [Fact]
    public void BuildSurfacesPlanetRunwayAndWarPressureWithVisibleInputs()
    {
        var player = new CountryState(
            1,
            1,
            "联合地球",
            true,
            false,
            true,
            Resources: new Dictionary<string, double> { ["energy"] = 24, ["volatile_motes"] = 8 },
            MonthlyIncome: new Dictionary<string, double> { ["energy"] = -6, ["volatile_motes"] = -2 },
            Relations: new Dictionary<int, RelationState>
            {
                [2] = new RelationState(2, 2, Opinion: -80, Trust: 0, Hostile: true, AtWar: true, MilitaryPower: "superior")
            });
        var enemy = new CountryState(2, 2, "克拉维斯霸权", false, true, true);
        var planet = new AdvisorPlanet(
            "planet-1",
            "新上海",
            "太阳",
            Population: 42,
            Housing: 0,
            FreeJobs: 0,
            Unemployment: 6,
            Stability: 38,
            Amenities: -4,
            Crime: 78,
            FreeBuildingSlots: 1);
        var state = new GameState(
            new GameDate(2250, 1, 1),
            "test",
            1,
            1,
            new Dictionary<int, CountryState> { [1] = player, [2] = enemy },
            AdvisorPlanets: new Dictionary<string, AdvisorPlanet> { [planet.PlanetUid] = planet });

        var dashboard = OperationsDashboardBuilder.Build(state);

        Assert.Contains(dashboard.Issues, issue => issue.Title == "失业人口需要处理" && issue.Entity == "新上海" && issue.Severity == OperationsSeverity.Critical);
        Assert.Contains(dashboard.Issues, issue => issue.Title == "稳定度低于安全线" && issue.Entity == "新上海");
        Assert.Contains(dashboard.Issues, issue => issue.Title == "已有空闲建设容量" && issue.Entity == "新上海");
        Assert.Contains(dashboard.Issues, issue => issue.Title == "正在交战" && issue.Entity == "克拉维斯霸权");
        Assert.Contains(dashboard.Runways, runway => runway.ResourceKey == "energy" && runway.MonthsRemaining == 4 && runway.Severity == OperationsSeverity.Critical);
        Assert.Contains(dashboard.Runways, runway => runway.ResourceKey == "volatile_motes" && runway.Strategic && runway.Severity == OperationsSeverity.Critical);
        Assert.Equal("6 人失业 · 稳定度 38 · 犯罪 78 · 舒适度缺口 4 · 无空余住房 · 无空闲岗位 · 可用建设容量 1", Assert.Single(dashboard.PlanetRisks).Pressure);
    }

    [Fact]
    public void BuildSummarizesOnlyMaterialSnapshotChanges()
    {
        var state = new GameState(
            new GameDate(2250, 1, 1),
            "test",
            1,
            1,
            new Dictionary<int, CountryState>
            {
                [1] = new CountryState(1, 1, "联合地球", true, false, true)
            });
        var before = new Dictionary<string, object?>
        {
            ["planet_count"] = 3,
            ["fleet_count"] = 4,
            ["resources"] = new Dictionary<string, object?> { ["energy"] = 1_000d, ["alloys"] = 200d }
        };
        var after = new Dictionary<string, object?>
        {
            ["planet_count"] = 4,
            ["fleet_count"] = 4,
            ["resources"] = new Dictionary<string, object?> { ["energy"] = 1_120d, ["alloys"] = 202d }
        };

        var dashboard = OperationsDashboardBuilder.Build(state, before, after);

        Assert.Contains(dashboard.Changes, change => change.Title == "殖民地数" && change.Detail.StartsWith("+1", StringComparison.Ordinal));
        Assert.Contains(dashboard.Changes, change => change.Title == "能源币" && change.Detail.StartsWith("+120", StringComparison.Ordinal));
        Assert.DoesNotContain(dashboard.Changes, change => change.Title == "合金");
    }

    [Fact]
    public void BuildUsesOnlyPresentSupplyEntitiesAndAcceptedSaveAgendas()
    {
        var player = new CountryState(1, 1, "联合地球", true, false, true,
            Resources: new Dictionary<string, double> { ["minerals"] = 100 },
            MonthlyIncome: new Dictionary<string, double> { ["minerals"] = 12 });
        var planet = new AdvisorPlanet("101", "矿业世界", "9", Output: new Dictionary<string, double> { ["minerals"] = 25 });
        var state = new GameState(new GameDate(2250, 5, 12), "test", 1, 1,
            new Dictionary<int, CountryState> { [1] = player },
            AdvisorPlanets: new Dictionary<string, AdvisorPlanet> { ["101"] = planet });
        var save = new SaveDashboardSnapshot("test", "fixture", "2250.05.12", "campaign-alpha", 1, 1, DateTimeOffset.UtcNow,
            [new SaveColonyFact("101", "矿业世界", "9", "planet_mining", ["building_mining_network_1"], [], new Dictionary<string, double>(), new Dictionary<string, double>())],
            [new SaveAgendaFact("1", "resolution_galactic_market", "voting", "62%", "90", "market_fee", "support")], [], []);

        var dashboard = OperationsDashboardBuilder.Build(state, saveSnapshot: save);

        Assert.Contains(dashboard.SupplyNodes, node => node.Id == "mining:101" && node.Name == "矿业世界");
        Assert.DoesNotContain(dashboard.SupplyNodes, node => node.Id.StartsWith("forge:", StringComparison.Ordinal));
        Assert.Equal("resolution_galactic_market", Assert.Single(dashboard.Agendas).Title);
    }
}
