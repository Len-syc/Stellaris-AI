using System.Text.Json;
using StellarisAIBridge.App.Services;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class DashboardStateServiceTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void BuildStateProjectsOnlyObservedDashboardFactsIntoJsonSafeState()
    {
        var player = new CountryState(
            1, 1, "联合地球", true, false, true,
            Resources: new Dictionary<string, double> { ["energy"] = 120, ["volatile_motes"] = 3, ["minerals"] = 80, ["alloys"] = 40 },
            MonthlyIncome: new Dictionary<string, double> { ["energy"] = 15, ["volatile_motes"] = -1, ["minerals"] = 12, ["alloys"] = 8 });
        var mining = new AdvisorPlanet("p-mining", "矿业世界", "Sol", Output: new Dictionary<string, double> { ["minerals"] = 12 });
        var forge = new AdvisorPlanet("p-forge", "铸造世界", "Sol", Output: new Dictionary<string, double> { ["alloys"] = 8 });
        var state = new GameState(
            new GameDate(2250, 3, 2), "campaign-test", 4, 1,
            new Dictionary<int, CountryState> { [1] = player },
            AdvisorPlanets: new Dictionary<string, AdvisorPlanet> { [mining.PlanetUid] = mining, [forge.PlanetUid] = forge },
            SnapshotKind: "full");
        var frames = new[]
        {
            Frame(3, new Dictionary<string, object?> { ["income"] = new Dictionary<string, object?> { ["energy"] = 10d, ["volatile_motes"] = -0.5d, ["minerals"] = 8d, ["alloys"] = 6d }, ["planet_count"] = 2 }),
            Frame(4, new Dictionary<string, object?> { ["income"] = new Dictionary<string, object?> { ["energy"] = 15d, ["volatile_motes"] = -1d, ["minerals"] = 12d, ["alloys"] = 8d }, ["planet_count"] = 3 })
        };
        var save = new SaveDashboardSnapshot("test", "fixture", "2250.03.02", "campaign-test", 4, 1, DateTimeOffset.UtcNow,
            [], [new SaveAgendaFact("agenda-1", "galactic_market", "voting", "62%", "90", "market_fee", "support")], [], []);

        var dashboard = DashboardStateService.BuildState(state, frames, save, "全部链路", false, [], 7);

        Assert.Equal(7, dashboard.Revision);
        Assert.Equal("2250.03.02", dashboard.Context.GameDate);
        Assert.Contains(dashboard.Priorities, item => item.Title == "易爆微粒 正在消耗库存");
        Assert.Contains(dashboard.SupplyNodes, item => item.Id == "mining:p-mining");
        Assert.Contains(dashboard.SupplyNodes, item => item.Id == "runway:volatile_motes" && item.IsBottleneck);
        Assert.Equal("galactic_market", Assert.Single(dashboard.Agendas).Title);
        var energy = Assert.Single(dashboard.ResourceChart.Series, item => item.Key == "energy");
        Assert.True(energy.IsVisible);
        Assert.Equal(2, energy.Points.Count);
        Assert.NotEmpty(dashboard.Timeline);

        var json = JsonSerializer.Serialize(dashboard, WebJson);
        Assert.Contains("\"resourceChart\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Geometry", json, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStateAppliesHostOwnedFiltersAndResourceVisibility()
    {
        var player = new CountryState(1, 1, "联合地球", true, false, true,
            Resources: new Dictionary<string, double> { ["volatile_motes"] = 2, ["energy"] = 50 },
            MonthlyIncome: new Dictionary<string, double> { ["volatile_motes"] = -1, ["energy"] = 3 });
        var state = new GameState(new GameDate(2250, 3, 2), "campaign-test", 4, 1, new Dictionary<int, CountryState> { [1] = player });
        var frames = new[] { Frame(4, new Dictionary<string, object?> { ["income"] = new Dictionary<string, object?> { ["volatile_motes"] = -1d, ["energy"] = 3d } }) };

        var dashboard = DashboardStateService.BuildState(state, frames, null, "合金供给", true, ["energy"], 8);

        Assert.Equal("合金供给", dashboard.Options.SupplyMode);
        Assert.True(dashboard.Options.BottlenecksOnly);
        Assert.All(dashboard.SupplyNodes, item => Assert.True(item.IsBottleneck));
        Assert.Contains(dashboard.ResourceChart.Series, item => item.Key == "energy" && item.IsVisible);
        Assert.DoesNotContain(dashboard.ResourceChart.Series, item => item.Key == "volatile_motes" && item.IsVisible);
    }

    private static StoredTelemetryFrame Frame(int sequence, IReadOnlyDictionary<string, object?> payload) => new(
        "session-test", sequence, sequence, $"2250.03.{sequence:00}", "full", 1, DateTimeOffset.UtcNow, payload);
}
