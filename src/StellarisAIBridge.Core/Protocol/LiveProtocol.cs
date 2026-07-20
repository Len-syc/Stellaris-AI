using System.Globalization;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.Core.Protocol;

public sealed record LivePollResult(
    IReadOnlyList<GameState> States,
    IReadOnlyList<IReadOnlyDictionary<string, string>> Events,
    bool ProtocolSeen = false,
    bool LegacySeen = false,
    bool SessionChanged = false,
    IReadOnlyList<string>? Discarded = null,
    string ProtocolError = "",
    bool ValidBeginSeen = false,
    IReadOnlyList<TelemetryRecord>? Records = null)
{
    public IReadOnlyList<string> SafeDiscarded => Discarded ?? Array.Empty<string>();
    public IReadOnlyList<TelemetryRecord> SafeRecords => Records ?? Array.Empty<TelemetryRecord>();
}

public sealed class LiveStateAssembler
{
    private static readonly string[] CountryResources = ["energy", "minerals", "food", "consumer_goods", "alloys", "unity", "volatile_motes", "exotic_gases", "rare_crystals", "sr_living_metal", "sr_zro", "sr_dark_matter", "nanites", "advanced_logic"];
    private static readonly string[] PlanetModifierResources = ["energy", "minerals", "food", "consumer_goods", "alloys", "physics_research", "society_research", "engineering_research", "unity", "trade", "volatile_motes", "exotic_gases", "rare_crystals", "sr_living_metal", "sr_zro", "minor_artifacts", "advanced_logic"];
    private static readonly string[] PlayerRoles = ["player", "human", "1"];
    private static readonly string[] PowerLevels = ["pathetic", "inferior", "equivalent", "superior", "overwhelming"];
    private readonly Dictionary<(string Session, int Sequence), SnapshotBuffer> _buffers = [];
    private readonly Dictionary<string, int> _lastSequence = new(StringComparer.Ordinal);
    private readonly TimeSpan _timeout;

    public LiveStateAssembler(TimeSpan? timeout = null) => _timeout = timeout ?? TimeSpan.FromSeconds(10);
    public GameState? CurrentState { get; private set; }
    public string CurrentSession { get; private set; } = "";

    public void Reset()
    {
        _buffers.Clear();
        _lastSequence.Clear();
        CurrentState = null;
        CurrentSession = "";
    }

    public LivePollResult Feed(string line)
    {
        var discarded = new List<string>();
        var events = new List<IReadOnlyDictionary<string, string>>();
        var records = new List<TelemetryRecord>();
        var parsed = ParseProtocolLine(line);
        var legacy = line.Contains("SAIB_STATE|", StringComparison.Ordinal);
        if (parsed is null)
        {
            return new LivePollResult([], events, false, legacy, false, discarded);
        }

        var (type, fields) = parsed.Value;
        var record = new TelemetryRecord(type, Get(fields, "session"), Integer(Get(fields, "seq"), -1), Get(fields, "date"), new Dictionary<string, string>(fields, StringComparer.Ordinal));
        records.Add(record);
        if (!TryIdentity(fields, out var session, out var sequence))
        {
            return new LivePollResult([], events, true, legacy, false, discarded, string.IsNullOrWhiteSpace(Get(fields, "session")) || string.IsNullOrWhiteSpace(Get(fields, "seq")) ? "mod_log_fields_empty" : "", false, records);
        }

        var key = (session, sequence);
        if (type == "RESULT")
        {
            events.Add(WithRecordType(fields, "RESULT"));
            return new LivePollResult([], events, true, legacy, false, discarded, "", false, records);
        }

        if (type == "BEGIN")
        {
            try
            {
                var kind = Get(fields, "kind", "full").ToLowerInvariant();
                if (kind is not ("full" or "delta"))
                {
                    throw new InvalidDataException($"Invalid snapshot kind: {kind}");
                }

                _buffers[key] = new SnapshotBuffer(session, sequence, kind, GameDate.Parse(Get(fields, "date")), DateTimeOffset.UtcNow, Get(fields, "campaign"));
                _buffers[key].RawRecords.Add(record);
                return new LivePollResult([], events, true, legacy, false, discarded, "", true, records);
            }
            catch (Exception exception) when (exception is FormatException or InvalidDataException)
            {
                discarded.Add(exception.Message);
                return new LivePollResult([], events, true, legacy, false, discarded, "", false, records);
            }
        }

        if (!_buffers.TryGetValue(key, out var buffer))
        {
            discarded.Add($"{type}: no matching BEGIN");
            return new LivePollResult([], events, true, legacy, false, discarded, "", false, records);
        }

        if (string.IsNullOrWhiteSpace(record.GameDate))
        {
            record = record with { GameDate = buffer.Date.ToString() };
            records[0] = record;
        }

        if (type == "END")
        {
            buffer.RawRecords.Add(record);
            _buffers.Remove(key);
            var expected = Integer(Get(fields, "records"), -1);
            if (expected >= 0 && expected != buffer.Records && expected != buffer.Records + 2 && expected != buffer.Records + 3)
            {
                discarded.Add($"record count mismatch: {session}/{sequence} expected={expected} actual={buffer.Records}");
                return new LivePollResult([], events, true, legacy, false, discarded, "", false, records);
            }

            if (sequence <= _lastSequence.GetValueOrDefault(session, -1))
            {
                discarded.Add($"duplicate/out-of-order snapshot: {session}/{sequence}");
                return new LivePollResult([], events, true, legacy, false, discarded, "", false, records);
            }

            var state = Commit(buffer);
            if (state is null)
            {
                discarded.Add($"incomplete snapshot: {session}/{sequence}");
                return new LivePollResult([], events, true, legacy, false, discarded, "", false, records);
            }

            if (expected >= 0 && expected != buffer.Records)
            {
                state = state with { ParseInfo = new Dictionary<string, object?>(state.SafeParseInfo) { ["record_count_expected"] = expected, ["record_count_offset"] = expected - buffer.Records, ["record_types"] = buffer.RecordTypes() } };
            }

            var changed = !string.IsNullOrWhiteSpace(CurrentSession) && !string.Equals(CurrentSession, session, StringComparison.Ordinal);
            CurrentSession = session;
            CurrentState = state;
            _lastSequence[session] = sequence;
            events.AddRange(buffer.Events);
            return new LivePollResult([state], events, true, legacy, changed, discarded, "", false, records);
        }

        buffer.Records++;
        buffer.RawRecords.Add(record);
        switch (type)
        {
            case "COUNTRY": AddByInt(buffer.Countries, fields, "uid"); break;
            case "PROFILE":
                if (TryInt(Get(fields, "uid"), out var profileUid) && !string.IsNullOrWhiteSpace(Get(fields, "field")))
                {
                    if (!buffer.Profiles.TryGetValue(profileUid, out var profile)) buffer.Profiles[profileUid] = profile = new(StringComparer.Ordinal);
                    profile[Get(fields, "field")] = Get(fields, "text");
                }
                break;
            case "ETHIC":
                if (TryInt(Get(fields, "uid"), out var ethicUid) && !string.IsNullOrWhiteSpace(Get(fields, "value")))
                {
                    if (!buffer.Ethics.TryGetValue(ethicUid, out var ethics)) buffer.Ethics[ethicUid] = ethics = new(StringComparer.Ordinal);
                    ethics.Add(Get(fields, "value"));
                }
                break;
            case "RELATION": AddByPair(buffer.Relations, fields, "actor", "target"); break;
            case "TAG":
                if (TryPair(fields, "actor", "target", out var tagKey) && !string.IsNullOrWhiteSpace(Get(fields, "value")))
                {
                    if (!buffer.Tags.TryGetValue(tagKey, out var tags)) buffer.Tags[tagKey] = tags = new(StringComparer.Ordinal);
                    tags.Add(Get(fields, "value"));
                }
                break;
            case "SYSTEM": AddByString(buffer.Systems, fields, "system_uid"); break;
            case "ADVISOR_PLANET": AddByString(buffer.Planets, fields, "planet_uid"); break;
            case "ADVISOR_FLEET": AddByString(buffer.Fleets, fields, "fleet_uid"); break;
            case "ADVISOR_RESEARCH": AddByString(buffer.Research, fields, "category"); break;
            case "EVENT": buffer.Events.Add(WithRecordType(fields, "EVENT", buffer.Records)); break;
        }

        return new LivePollResult([], events, true, legacy, false, discarded, "", false, records);
    }

    public IReadOnlyList<string> Expire(DateTimeOffset? now = null)
    {
        var cutoff = now ?? DateTimeOffset.UtcNow;
        var expired = _buffers.Where(pair => cutoff - pair.Value.OpenedAt > _timeout).Select(pair => pair.Key).ToArray();
        foreach (var item in expired) _buffers.Remove(item);
        return expired.Select(item => $"snapshot timeout: {item.Session}/{item.Sequence}").ToArray();
    }

    public static (string Type, Dictionary<string, string> Fields)? ParseProtocolLine(string line)
    {
        const string marker = "SAIB2|";
        var markerIndex = line.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0) return null;
        var parts = line[(markerIndex + marker.Length)..].Trim().Split('|');
        if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) return null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < parts.Length; index++)
        {
            var equals = parts[index].IndexOf('=');
            if (equals < 0) continue;
            var name = parts[index][..equals].Trim();
            var value = parts[index][(equals + 1)..];
            if (name == "text")
            {
                fields[name] = string.Join('|', new[] { value }.Concat(parts.Skip(index + 1))).Trim();
                break;
            }

            fields[name] = value.Trim().Trim('"');
        }

        return (parts[0].Trim().ToUpperInvariant(), fields);
    }

    private GameState? Commit(SnapshotBuffer buffer)
    {
        var delta = buffer.Kind == "delta";
        if (delta && (CurrentState is null || CurrentState.SessionId != buffer.Session)) return null;
        var countries = delta ? CloneCountries(CurrentState!.CountriesById) : new Dictionary<int, CountryState>();
        var planets = delta ? new Dictionary<string, AdvisorPlanet>(CurrentState!.SafeAdvisorPlanets) : new Dictionary<string, AdvisorPlanet>();
        var fleets = delta ? new Dictionary<string, AdvisorFleet>(CurrentState!.SafeAdvisorFleets) : new Dictionary<string, AdvisorFleet>();
        var research = delta ? new Dictionary<string, AdvisorResearch>(CurrentState!.SafeAdvisorResearch) : new Dictionary<string, AdvisorResearch>();
        var systems = delta ? new Dictionary<string, SystemState>(CurrentState!.SafeSystems) : new Dictionary<string, SystemState>();
        int? playerUid = delta ? CurrentState!.PlayerUid : null;

        foreach (var (uid, raw) in buffer.Countries)
        {
            countries.TryGetValue(uid, out var prior);
            var profile = buffer.Profiles.GetValueOrDefault(uid) ?? new(StringComparer.Ordinal);
            var isPlayer = raw.ContainsKey("role")
                ? PlayerRoles.Contains(Get(raw, "role"), StringComparer.OrdinalIgnoreCase)
                : prior?.IsPlayer ?? false;
            var resources = new Dictionary<string, double>(prior?.SafeResources ?? new Dictionary<string, double>(), StringComparer.Ordinal);
            var income = new Dictionary<string, double>(prior?.SafeMonthlyIncome ?? new Dictionary<string, double>(), StringComparer.Ordinal);
            foreach (var resource in CountryResources)
            {
                resources[resource] = Number(Get(raw, resource), resources.GetValueOrDefault(resource));
                income[resource] = Number(Get(raw, $"{resource}_income"), income.GetValueOrDefault(resource));
            }

            countries[uid] = new CountryState(uid, uid, profile.GetValueOrDefault("name", prior?.Name ?? $"Empire {uid}"), isPlayer, !isPlayer, true,
                profile.GetValueOrDefault("government", prior?.Government ?? ""), profile.GetValueOrDefault("authority", prior?.Authority ?? ""),
                buffer.Ethics.GetValueOrDefault(uid)?.Order().ToArray() ?? prior?.SafeEthics, prior?.SafeCivics,
                profile.GetValueOrDefault("origin", prior?.Origin ?? ""), profile.GetValueOrDefault("personality", prior?.Personality ?? ""), resources, income,
                raw.ContainsKey("war") ? Boolean(Get(raw, "war")) : prior?.AtWar ?? false,
                CloneRelations(prior?.SafeRelations), CloneCasus(prior?.SafeCasusBelli));
            if (isPlayer) playerUid = uid;
        }

        foreach (var (key, raw) in buffer.Relations)
        {
            if (!countries.TryGetValue(key.Actor, out var actor) || !countries.ContainsKey(key.Target)) continue;
            var tags = buffer.Tags.GetValueOrDefault(key) ?? new(StringComparer.Ordinal);
            var relations = new Dictionary<int, RelationState>(actor.SafeRelations)
            {
                [key.Target] = new RelationState(key.Target, key.Target, Number(Get(raw, "opinion")), Number(Get(raw, "trust")), true,
                    tags.Contains("hostile"), tags.Contains("friendly"), tags.Contains("rival"), tags.Contains("truce"), tags.Contains("federation"), tags.Contains("subject"), tags.Contains("war"),
                    tags.Contains("open_borders"), tags.Contains("non_aggression_pact"), tags.Contains("commercial_pact"), tags.Contains("research_agreement"), tags.Contains("defensive_pact"), tags.Contains("guarantee_independence"), tags.Contains("support_independence"),
                    PowerTag(tags, "military"), PowerTag(tags, "economy"), PowerTag(tags, "technology"))
            };
            countries[key.Actor] = actor with { Relations = relations };
        }

        if (playerUid is null || !countries.ContainsKey(playerUid.Value)) return null;
        foreach (var (key, raw) in buffer.Systems) systems[key] = new SystemState(key, Get(raw, "name"), NullableInt(Get(raw, "owner")), Boolean(Get(raw, "colony")), Boolean(Get(raw, "starbase")));
        foreach (var (key, raw) in buffer.Planets) planets[key] = CreatePlanet(key, raw);
        foreach (var (key, raw) in buffer.Fleets) fleets[key] = new AdvisorFleet(key, Get(raw, "text"), Get(raw, "system_uid"), Number(Get(raw, "power")), Integer(Get(raw, "ships")), Get(raw, "role", "unknown"));
        foreach (var (key, raw) in buffer.Research) research[key] = new AdvisorResearch(key, Number(Get(raw, "monthly")), Get(raw, "text"), Number(Get(raw, "progress")), Get(raw, "capability"));
        var ai = countries.Values.Count(country => country.IsAi && country.Regular);
        return new GameState(buffer.Date, "live_log", playerUid.Value, playerUid, countries, true, ai, ai, 0,
            new Dictionary<string, object?> { ["protocol"] = 2, ["records"] = buffer.Records, ["kind"] = buffer.Kind }, [], buffer.Session, buffer.Sequence, buffer.Kind, DateTimeOffset.UtcNow,
            delta ? CurrentState!.LatestFullSeq : buffer.Sequence, systems, string.IsNullOrWhiteSpace(buffer.Campaign) ? $"legacy:{buffer.Session}" : buffer.Campaign, planets, fleets, research, buffer.RawRecords.ToArray());
    }

    private static AdvisorPlanet CreatePlanet(string key, IReadOnlyDictionary<string, string> raw)
    {
        var output = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var resource in new[] { "energy", "minerals", "food", "consumer_goods", "alloys" }) if (!string.IsNullOrEmpty(Get(raw, $"{resource}_income"))) output[resource] = Number(Get(raw, $"{resource}_income"));
        var modifiers = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var resource in PlanetModifierResources) if (!string.IsNullOrEmpty(Get(raw, $"{resource}_produces_mult"))) modifiers[resource] = Number(Get(raw, $"{resource}_produces_mult"));
        var happiness = NullableNumber(Get(raw, "happiness"));
        return new AdvisorPlanet(key, Get(raw, "text"), Get(raw, "system_uid"), Number(Get(raw, "population")), Number(Get(raw, "housing")), Number(Get(raw, "size")), Number(Get(raw, "devastation")), Number(Get(raw, "free_building_slots")), Number(Get(raw, "free_district_slots")), Number(Get(raw, "jobs")), Number(Get(raw, "free_jobs")), Number(Get(raw, "unemployment")), NullableNumber(Get(raw, "stability")), happiness is < 0 ? null : happiness, Number(Get(raw, "amenities")), Number(Get(raw, "crime")), output, modifiers);
    }

    private static Dictionary<int, CountryState> CloneCountries(IReadOnlyDictionary<int, CountryState> source) => source.ToDictionary(pair => pair.Key, pair => pair.Value with { Resources = new Dictionary<string, double>(pair.Value.SafeResources), MonthlyIncome = new Dictionary<string, double>(pair.Value.SafeMonthlyIncome), Relations = CloneRelations(pair.Value.SafeRelations), CasusBelli = CloneCasus(pair.Value.SafeCasusBelli) });
    private static Dictionary<int, RelationState> CloneRelations(IReadOnlyDictionary<int, RelationState>? source) => source is null ? [] : new(source);
    private static Dictionary<int, IReadOnlySet<string>> CloneCasus(IReadOnlyDictionary<int, IReadOnlySet<string>>? source) => source is null ? [] : source.ToDictionary(pair => pair.Key, pair => (IReadOnlySet<string>)new HashSet<string>(pair.Value, StringComparer.Ordinal));
    private static void AddByInt(Dictionary<int, Dictionary<string, string>> destination, Dictionary<string, string> fields, string key) { if (TryInt(Get(fields, key), out var value)) destination[value] = fields; }
    private static void AddByString(Dictionary<string, Dictionary<string, string>> destination, Dictionary<string, string> fields, string key) { var value = Get(fields, key); if (!string.IsNullOrWhiteSpace(value)) destination[value] = fields; }
    private static void AddByPair(Dictionary<(int Actor, int Target), Dictionary<string, string>> destination, Dictionary<string, string> fields, string first, string second) { if (TryPair(fields, first, second, out var value)) destination[value] = fields; }
    private static bool TryIdentity(IReadOnlyDictionary<string, string> fields, out string session, out int sequence)
    {
        session = Get(fields, "session");
        sequence = -1;
        return !string.IsNullOrWhiteSpace(session) && TryInt(Get(fields, "seq"), out sequence) && sequence >= 0;
    }
    private static bool TryPair(IReadOnlyDictionary<string, string> fields, string first, string second, out (int Actor, int Target) value) { if (TryInt(Get(fields, first), out var actor) && TryInt(Get(fields, second), out var target)) { value = (actor, target); return true; } value = default; return false; }
    private static Dictionary<string, string> WithRecordType(IReadOnlyDictionary<string, string> fields, string recordType, int? index = null) { var copy = new Dictionary<string, string>(fields, StringComparer.Ordinal) { ["_record_type"] = recordType }; if (index.HasValue) copy["_record_index"] = index.Value.ToString(CultureInfo.InvariantCulture); return copy; }
    private static string Get(IReadOnlyDictionary<string, string> fields, string key, string fallback = "") => fields.TryGetValue(key, out var value) ? value : fallback;
    private static bool TryInt(string value, out int result) => int.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    private static int Integer(string value, int fallback = 0) => TryInt(value, out var result) ? result : fallback;
    private static int? NullableInt(string value) => TryInt(value, out var result) ? result : null;
    private static double Number(string value, double fallback = 0) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : fallback;
    private static double? NullableNumber(string value) => string.IsNullOrWhiteSpace(value) ? null : Number(value);
    private static bool Boolean(string value) => value is "1" or "yes" or "true" or "True" or "YES";
    private static string PowerTag(HashSet<string> tags, string category) => PowerLevels.FirstOrDefault(value => tags.Contains($"{category}_{value}")) ?? "unknown";

    private sealed class SnapshotBuffer(string session, int sequence, string kind, GameDate date, DateTimeOffset openedAt, string campaign)
    {
        public string Session { get; } = session;
        public int Sequence { get; } = sequence;
        public string Kind { get; } = kind;
        public GameDate Date { get; } = date;
        public DateTimeOffset OpenedAt { get; } = openedAt;
        public string Campaign { get; } = campaign;
        public int Records { get; set; }
        public Dictionary<int, Dictionary<string, string>> Countries { get; } = [];
        public Dictionary<int, Dictionary<string, string>> Profiles { get; } = [];
        public Dictionary<int, HashSet<string>> Ethics { get; } = [];
        public Dictionary<(int Actor, int Target), Dictionary<string, string>> Relations { get; } = [];
        public Dictionary<(int Actor, int Target), HashSet<string>> Tags { get; } = [];
        public Dictionary<string, Dictionary<string, string>> Systems { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Planets { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Fleets { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Research { get; } = new(StringComparer.Ordinal);
        public List<IReadOnlyDictionary<string, string>> Events { get; } = [];
        public List<TelemetryRecord> RawRecords { get; } = [];
        public Dictionary<string, int> RecordTypes() => new() { ["COUNTRY"] = Countries.Count, ["PROFILE"] = Profiles.Values.Sum(profile => profile.Count), ["ETHIC"] = Ethics.Values.Sum(ethics => ethics.Count), ["RELATION"] = Relations.Count, ["TAG"] = Tags.Values.Sum(tags => tags.Count), ["SYSTEM"] = Systems.Count, ["ADVISOR_PLANET"] = Planets.Count, ["ADVISOR_FLEET"] = Fleets.Count, ["ADVISOR_RESEARCH"] = Research.Count, ["EVENT"] = Events.Count };
    }
}
