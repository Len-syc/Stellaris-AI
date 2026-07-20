using System.Globalization;

namespace StellarisAIBridge.Core.Models;

public sealed record GameDate(int Year, int Month, int Day)
{
    public int Ordinal => (Year * 360) + ((Month - 1) * 30) + Day - 1;

    public static GameDate Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new FormatException("Stellaris date is empty.");
        var parts = value.Trim('"').Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out var year)
            || !int.TryParse(parts[1], CultureInfo.InvariantCulture, out var month)
            || !int.TryParse(parts[2], CultureInfo.InvariantCulture, out var day)
            || year is < 1 or > 9999 || month is < 1 or > 12 || day is < 1 or > 30)
        {
            throw new FormatException($"Invalid Stellaris date: {value}");
        }

        return new GameDate(year, month, day);
    }

    public override string ToString() => $"{Year:0000}.{Month:00}.{Day:00}";
}

public sealed record RelationState(
    int TargetCountryId,
    int? TargetUid = null,
    double Opinion = 0,
    double Trust = 0,
    bool Communications = false,
    bool Hostile = false,
    bool Friendly = false,
    bool Rival = false,
    bool Truce = false,
    bool Federation = false,
    bool Subject = false,
    bool AtWar = false,
    bool OpenBorders = false,
    bool NonAggressionPact = false,
    bool CommercialPact = false,
    bool ResearchAgreement = false,
    bool DefensivePact = false,
    bool GuaranteeIndependence = false,
    bool SupportIndependence = false,
    string MilitaryPower = "unknown",
    string EconomyPower = "unknown",
    string TechPower = "unknown");

public sealed record CountryState(
    int CountryId,
    int? Uid,
    string Name,
    bool IsPlayer,
    bool IsAi,
    bool Regular,
    string Government = "",
    string Authority = "",
    IReadOnlyList<string>? Ethics = null,
    IReadOnlyList<string>? Civics = null,
    string Origin = "",
    string Personality = "",
    IReadOnlyDictionary<string, double>? Resources = null,
    IReadOnlyDictionary<string, double>? MonthlyIncome = null,
    bool AtWar = false,
    IReadOnlyDictionary<int, RelationState>? Relations = null,
    IReadOnlyDictionary<int, IReadOnlySet<string>>? CasusBelli = null)
{
    public IReadOnlyList<string> SafeEthics => Ethics ?? Array.Empty<string>();
    public IReadOnlyList<string> SafeCivics => Civics ?? Array.Empty<string>();
    public IReadOnlyDictionary<string, double> SafeResources => Resources ?? EmptyNumbers;
    public IReadOnlyDictionary<string, double> SafeMonthlyIncome => MonthlyIncome ?? EmptyNumbers;
    public IReadOnlyDictionary<int, RelationState> SafeRelations => Relations ?? EmptyRelations;
    public IReadOnlyDictionary<int, IReadOnlySet<string>> SafeCasusBelli => CasusBelli ?? EmptyCasusBelli;

    private static readonly IReadOnlyDictionary<string, double> EmptyNumbers = new Dictionary<string, double>();
    private static readonly IReadOnlyDictionary<int, RelationState> EmptyRelations = new Dictionary<int, RelationState>();
    private static readonly IReadOnlyDictionary<int, IReadOnlySet<string>> EmptyCasusBelli = new Dictionary<int, IReadOnlySet<string>>();
}

public sealed record AdvisorPlanet(
    string PlanetUid,
    string Name = "",
    string SystemUid = "",
    double Population = 0,
    double Housing = 0,
    double Size = 0,
    double Devastation = 0,
    double FreeBuildingSlots = 0,
    double FreeDistrictSlots = 0,
    double Jobs = 0,
    double FreeJobs = 0,
    double Unemployment = 0,
    double? Stability = null,
    double? Happiness = null,
    double Amenities = 0,
    double Crime = 0,
    IReadOnlyDictionary<string, double>? Output = null,
    IReadOnlyDictionary<string, double>? ProductionModifiers = null);

public sealed record AdvisorFleet(string FleetUid, string Name = "", string SystemUid = "", double Power = 0, int Ships = 0, string Role = "unknown");
public sealed record AdvisorResearch(string Category, double Monthly = 0, string Current = "", double Progress = 0, string Capability = "");
public sealed record SystemState(string SystemUid, string Name = "", int? OwnerUid = null, bool HasColony = false, bool HasStarbase = false);
public sealed record TelemetryRecord(string RecordType, string SessionId, int Sequence, string GameDate, IReadOnlyDictionary<string, string> Fields);

public sealed record GameState(
    GameDate Date,
    string Source,
    int PlayerCountryId,
    int? PlayerUid,
    IReadOnlyDictionary<int, CountryState> CountriesById,
    bool Actionable = true,
    int ReadableAiCount = 0,
    int UidReadyCount = 0,
    int UidMissingCount = 0,
    IReadOnlyDictionary<string, object?>? ParseInfo = null,
    IReadOnlyList<string>? Warnings = null,
    string SessionId = "legacy",
    int SnapshotSeq = 0,
    string SnapshotKind = "save",
    DateTimeOffset? SnapshotWallTime = null,
    int LatestFullSeq = 0,
    IReadOnlyDictionary<string, SystemState>? Systems = null,
    string CampaignId = "",
    IReadOnlyDictionary<string, AdvisorPlanet>? AdvisorPlanets = null,
    IReadOnlyDictionary<string, AdvisorFleet>? AdvisorFleets = null,
    IReadOnlyDictionary<string, AdvisorResearch>? AdvisorResearch = null,
    IReadOnlyList<TelemetryRecord>? TelemetryRecords = null,
    string ProfileId = "")
{
    /// <summary>The local save-folder boundary used for persisted advisor data; falls back to the mod campaign before a profile is selected.</summary>
    public string ContextId => string.IsNullOrWhiteSpace(ProfileId) ? CampaignId : ProfileId;
    public IReadOnlyDictionary<int, CountryState> CountriesByUid => CountriesById.Values
        .Where(country => country.Uid.HasValue)
        .ToDictionary(country => country.Uid!.Value);
    public CountryState? Player => PlayerUid is int uid && CountriesByUid.TryGetValue(uid, out var country) ? country : null;
    public IReadOnlyDictionary<string, object?> SafeParseInfo => ParseInfo ?? EmptyObjects;
    public IReadOnlyDictionary<string, SystemState> SafeSystems => Systems ?? EmptySystems;
    public IReadOnlyDictionary<string, AdvisorPlanet> SafeAdvisorPlanets => AdvisorPlanets ?? EmptyPlanets;
    public IReadOnlyDictionary<string, AdvisorFleet> SafeAdvisorFleets => AdvisorFleets ?? EmptyFleets;
    public IReadOnlyDictionary<string, AdvisorResearch> SafeAdvisorResearch => AdvisorResearch ?? EmptyResearch;
    public IReadOnlyList<TelemetryRecord> SafeTelemetryRecords => TelemetryRecords ?? EmptyTelemetryRecords;

    private static readonly IReadOnlyDictionary<string, object?> EmptyObjects = new Dictionary<string, object?>();
    private static readonly IReadOnlyDictionary<string, SystemState> EmptySystems = new Dictionary<string, SystemState>();
    private static readonly IReadOnlyDictionary<string, AdvisorPlanet> EmptyPlanets = new Dictionary<string, AdvisorPlanet>();
    private static readonly IReadOnlyDictionary<string, AdvisorFleet> EmptyFleets = new Dictionary<string, AdvisorFleet>();
    private static readonly IReadOnlyDictionary<string, AdvisorResearch> EmptyResearch = new Dictionary<string, AdvisorResearch>();
    private static readonly IReadOnlyList<TelemetryRecord> EmptyTelemetryRecords = Array.Empty<TelemetryRecord>();
}

public sealed record AuditTrace(
    long Id,
    string SessionId,
    DateTimeOffset WallTime,
    string GameDate,
    string Kind,
    string Source,
    string Summary,
    IReadOnlyDictionary<string, object?> Data);

public sealed record BridgeStatus(
    string Status,
    bool Running,
    string GameDate,
    string CampaignId,
    int SnapshotSequence,
    string SnapshotKind,
    double? SnapshotAgeSeconds,
    int CountryCount,
    int ActiveTaskCount,
    bool Enabled,
    bool LiveProtocolSeen,
    bool LegacyProtocolSeen,
    string ProtocolError,
    int Planets,
    int Fleets,
    int Research,
    string SessionId = "");
