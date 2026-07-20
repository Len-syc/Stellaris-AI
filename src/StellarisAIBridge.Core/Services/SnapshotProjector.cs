using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.Core.Services;

/// <summary>
/// Projects a live game state into the stable JSON shape consumed by snapshots,
/// telemetry comparisons, and external tools. It deliberately has no model or
/// advisor responsibilities.
/// </summary>
public static class SnapshotProjector
{
    public static IReadOnlyDictionary<string, object?> Project(GameState state)
    {
        var player = state.Player;
        if (player is null)
        {
            return new Dictionary<string, object?>
            {
                ["date"] = state.Date.ToString(),
                ["campaign_id"] = state.CampaignId,
                ["missing"] = new[] { "player" }
            };
        }

        var diplomacy = player.SafeRelations.Select(pair =>
        {
            state.CountriesById.TryGetValue(pair.Key, out var target);
            var relation = pair.Value;
            return new Dictionary<string, object?>
            {
                ["uid"] = target?.Uid, ["name"] = target?.Name ?? "", ["opinion"] = relation.Opinion, ["trust"] = relation.Trust,
                ["communications"] = relation.Communications, ["hostile"] = relation.Hostile, ["friendly"] = relation.Friendly,
                ["rival"] = relation.Rival, ["truce"] = relation.Truce, ["federation"] = relation.Federation, ["subject"] = relation.Subject,
                ["at_war"] = relation.AtWar, ["non_aggression_pact"] = relation.NonAggressionPact,
                ["commercial_pact"] = relation.CommercialPact, ["research_agreement"] = relation.ResearchAgreement,
                ["defensive_pact"] = relation.DefensivePact, ["guarantee_independence"] = relation.GuaranteeIndependence,
                ["support_independence"] = relation.SupportIndependence, ["military_power"] = relation.MilitaryPower,
                ["economy_power"] = relation.EconomyPower, ["tech_power"] = relation.TechPower
            };
        }).ToArray();

        return new Dictionary<string, object?>
        {
            ["date"] = state.Date.ToString(), ["campaign_id"] = state.CampaignId, ["session_id"] = state.SessionId,
            ["country_count"] = state.CountriesById.Count,
            ["empire_identity"] = new Dictionary<string, object?> { ["name"] = player.Name, ["government"] = player.Government, ["authority"] = player.Authority, ["ethics"] = player.SafeEthics, ["civics"] = player.SafeCivics, ["origin"] = player.Origin, ["personality"] = player.Personality },
            ["economy"] = new Dictionary<string, object?> { ["resources"] = player.SafeResources, ["income"] = player.SafeMonthlyIncome },
            ["planets"] = state.SafeAdvisorPlanets.Values.Select(planet => new Dictionary<string, object?> { ["planet_uid"] = planet.PlanetUid, ["name"] = planet.Name, ["system_uid"] = planet.SystemUid, ["population"] = planet.Population, ["housing"] = planet.Housing, ["size"] = planet.Size, ["devastation"] = planet.Devastation, ["free_building_slots"] = planet.FreeBuildingSlots, ["free_district_slots"] = planet.FreeDistrictSlots, ["jobs"] = planet.Jobs, ["free_jobs"] = planet.FreeJobs, ["unemployment"] = planet.Unemployment, ["stability"] = planet.Stability, ["happiness"] = planet.Happiness, ["amenities"] = planet.Amenities, ["crime"] = planet.Crime, ["output"] = planet.Output, ["production_modifiers"] = planet.ProductionModifiers }).ToArray(),
            ["fleets"] = state.SafeAdvisorFleets.Values.Select(fleet => new Dictionary<string, object?> { ["fleet_uid"] = fleet.FleetUid, ["name"] = fleet.Name, ["system_uid"] = fleet.SystemUid, ["power"] = fleet.Power, ["ships"] = fleet.Ships, ["role"] = fleet.Role }).ToArray(),
            ["research"] = state.SafeAdvisorResearch.ToDictionary(pair => pair.Key, pair => (object?)new Dictionary<string, object?> { ["category"] = pair.Value.Category, ["monthly"] = pair.Value.Monthly, ["current"] = pair.Value.Current, ["progress"] = pair.Value.Progress, ["capability"] = pair.Value.Capability }),
            ["diplomacy"] = diplomacy,
            ["wars"] = diplomacy.Where(item => item["at_war"] is true).ToArray()
        };
    }
}
