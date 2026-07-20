using System.Globalization;
using System.IO.Compression;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.Infrastructure.Services;

/// <summary>
/// Reads a Stellaris gamestate without depending on a fixed save schema.  The parser keeps the
/// dashboard projection deliberately conservative: unrecognised keys are ignored rather than
/// guessed, and callers receive warnings for every missing identity field.
/// </summary>
public static class StellarisSaveDashboardParser
{
    public const string ParserVersion = "gamestate-dashboard-v1";

    public static async Task<SaveDashboardSnapshot> ParseAsync(string savePath, string? sourceFileName = null, CancellationToken cancellationToken = default)
    {
        var text = await ReadGamestateAsync(savePath, cancellationToken).ConfigureAwait(false);
        var root = new ClausewitzParser(text).Parse();
        var warnings = new List<string>();
        var gameDate = FirstScalar(root, "date") ?? "";
        if (string.IsNullOrWhiteSpace(gameDate)) throw new InvalidDataException("gamestate 未包含可读取的 date 字段。");

        var playerId = PlayerCountryId(root);
        if (!playerId.HasValue) warnings.Add("存档未包含玩家 country 字段；无法确认玩家殖民地。");
        var player = FindPlayerCountry(root, playerId);
        var campaignId = DeepScalar(player, "saib_campaign_id") ?? "";
        var playerUid = Number(DeepScalar(player, "saib_uid"));
        if (string.IsNullOrWhiteSpace(campaignId)) warnings.Add("存档未包含 saib_campaign_id；若 SAIB2 已绑定，需由玩家确认战役归属。");

        var colonies = ReadColonies(root, playerId, warnings);
        var agendas = ReadAgendas(root);
        var industries = colonies
            .SelectMany(colony => colony.Buildings.Select((building, index) => new SaveIndustryFact(
                $"{colony.PlanetId}:building:{index}", "building", building, colony.PlanetId, colony.Output, colony.Upkeep))
                .Concat(colony.Districts.Select((district, index) => new SaveIndustryFact(
                    $"{colony.PlanetId}:district:{index}", "district", district, colony.PlanetId, colony.Output, colony.Upkeep))))
            .ToArray();

        return new SaveDashboardSnapshot(
            ParserVersion,
            string.IsNullOrWhiteSpace(sourceFileName) ? Path.GetFileName(savePath) : sourceFileName,
            NormaliseDate(gameDate),
            campaignId,
            playerId,
            playerUid,
            DateTimeOffset.UtcNow,
            colonies,
            agendas,
            industries,
            warnings);
    }

    private static async Task<string> ReadGamestateAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("Save file was not found.", path);
        if (file.Length > SavePreviewService.MaxGamestateBytes)
            throw new InvalidDataException("Save gamestate exceeds the 64 MiB safe local parsing limit.");

        var likelyZip = false;
        try
        {
            await using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var first = source.ReadByte();
            var second = source.ReadByte();
            likelyZip = first == 'P' && second == 'K';
            source.Position = 0;
            if (!likelyZip) return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: false);
            var entry = archive.Entries.FirstOrDefault(item => string.Equals(item.FullName, "gamestate", StringComparison.OrdinalIgnoreCase))
                ?? archive.Entries.FirstOrDefault(item => string.Equals(item.Name, "gamestate", StringComparison.OrdinalIgnoreCase));
            if (entry is null) throw new InvalidDataException("存档压缩包内未找到 gamestate。");
            if (entry.Length > SavePreviewService.MaxGamestateBytes)
                throw new InvalidDataException("Save gamestate exceeds the 64 MiB safe local parsing limit.");
            await using var stream = entry.Open();
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException) when (!likelyZip)
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
    }

    private static int? PlayerCountryId(Value root)
    {
        var player = FindBlock(root, "player");
        return Number(Scalar(Get(player, "country")))
            ?? Number(FirstScalar(root, "player_country"))
            ?? Number(FirstScalar(root, "player_country_id"));
    }

    private static Value? FindPlayerCountry(Value root, int? playerId)
    {
        if (!playerId.HasValue) return null;
        var countries = FindBlock(root, "country") ?? FindBlock(root, "countries");
        return countries?.Entries?.FirstOrDefault(entry => string.Equals(entry.Key, playerId.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))?.Value;
    }

    private static SaveColonyFact[] ReadColonies(Value root, int? playerId, List<string> warnings)
    {
        if (!playerId.HasValue) return [];
        var planets = FindBlock(root, "planets") ?? FindBlock(root, "planet");
        if (planets is null)
        {
            warnings.Add("存档未包含 planets 区段；无法读取殖民地深层数据。");
            return [];
        }

        var colonies = new List<SaveColonyFact>();
        foreach (var entry in (planets.Entries ?? []).Where(item => item.Value.Entries is not null))
        {
            var planet = entry.Value;
            var owner = Number(Scalar(Get(planet, "owner")) ?? DeepScalar(planet, "owner"));
            if (owner != playerId) continue;
            var name = Scalar(Get(planet, "name")) ?? Scalar(Get(planet, "planet_name")) ?? entry.Key;
            var system = Scalar(Get(planet, "solar_system")) ?? Scalar(Get(planet, "system")) ?? Scalar(Get(planet, "system_id")) ?? "";
            var specialization = Scalar(Get(planet, "planet_designation")) ?? Scalar(Get(planet, "designation")) ?? "";
            var buildings = Ids(Get(planet, "buildings"));
            var districts = Ids(Get(planet, "districts"));
            var output = Numbers(Get(planet, "output") ?? Get(planet, "planet_output"));
            var upkeep = Numbers(Get(planet, "upkeep") ?? Get(planet, "planet_upkeep"));
            colonies.Add(new SaveColonyFact(entry.Key, name, system, specialization, buildings, districts, output, upkeep));
        }
        return colonies.OrderBy(colony => colony.Name, StringComparer.Ordinal).ToArray();
    }

    private static SaveAgendaFact[] ReadAgendas(Value root)
    {
        var community = FindBlock(root, "galactic_community") ?? FindBlock(root, "galactic_council");
        if (community is null) return [];
        var agendaBlocks = FindBlocks(community, ["agenda", "resolutions", "active_resolutions", "senate"]);
        var items = new List<SaveAgendaFact>();
        foreach (var block in agendaBlocks)
        {
            foreach (var entry in (block.Entries ?? []).Where(item => item.Value.Entries is not null))
            {
                var item = entry.Value;
                var title = Scalar(Get(item, "name")) ?? Scalar(Get(item, "resolution")) ?? Scalar(Get(item, "key"));
                if (string.IsNullOrWhiteSpace(title)) continue;
                items.Add(new SaveAgendaFact(
                    entry.Key,
                    title,
                    Scalar(Get(item, "stage")) ?? Scalar(Get(item, "state")) ?? "已记录",
                    Scalar(Get(item, "support")) ?? Scalar(Get(item, "support_weight")) ?? "—",
                    Scalar(Get(item, "days_remaining")) ?? Scalar(Get(item, "end_date")) ?? "—",
                    Scalar(Get(item, "impact")) ?? Scalar(Get(item, "effect")) ?? "—",
                    Scalar(Get(item, "position")) ?? Scalar(Get(item, "vote")) ?? "—"));
            }
        }
        return items.DistinctBy(item => $"{item.Id}:{item.Title}", StringComparer.Ordinal).ToArray();
    }

    private static Dictionary<string, double> Numbers(Value? value)
    {
        if (value?.Entries is null) return new Dictionary<string, double>();
        return value.Entries
            .Select(entry => (entry.Key, Value: Number(Scalar(entry.Value))))
            .Where(item => item.Value.HasValue && !item.Key.StartsWith("__", StringComparison.Ordinal))
            .ToDictionary(item => item.Key, item => (double)item.Value!.Value, StringComparer.Ordinal);
    }

    private static string[] Ids(Value? value)
    {
        if (value?.Entries is null) return [];
        var ids = new List<string>();
        CollectIds(value, ids);
        return ids.Distinct(StringComparer.Ordinal).Take(200).ToArray();
    }

    private static void CollectIds(Value value, ICollection<string> ids)
    {
        foreach (var entry in value.Entries ?? [])
        {
            if (!entry.Key.StartsWith("__", StringComparison.Ordinal)
                && !int.TryParse(entry.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) ids.Add(entry.Key);
            if (entry.Value.Entries is not null) CollectIds(entry.Value, ids);
        }
    }

    private static string NormaliseDate(string value)
    {
        try { return GameDate.Parse(value).ToString(); }
        catch (FormatException) { return value.Trim('"'); }
    }

    private static string? FirstScalar(Value value, string key) => DeepScalar(value, key);
    private static string? DeepScalar(Value? value, string key)
    {
        if (value?.Entries is null) return null;
        foreach (var entry in value.Entries)
        {
            if (string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase) && Scalar(entry.Value) is { Length: > 0 } scalar) return scalar;
            if (DeepScalar(entry.Value, key) is { Length: > 0 } nested) return nested;
        }
        return null;
    }

    private static Value? FindBlock(Value? value, string key)
    {
        if (value?.Entries is null) return null;
        foreach (var entry in value.Entries)
        {
            if (string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase) && entry.Value.Entries is not null) return entry.Value;
            if (FindBlock(entry.Value, key) is { } nested) return nested;
        }
        return null;
    }

    private static List<Value> FindBlocks(Value value, IEnumerable<string> names)
    {
        var nameSet = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var result = new List<Value>();
        Visit(value);
        return result;
        void Visit(Value current)
        {
            foreach (var entry in current.Entries ?? [])
            {
                if (entry.Value.Entries is not null && nameSet.Contains(entry.Key)) result.Add(entry.Value);
                if (entry.Value.Entries is not null) Visit(entry.Value);
            }
        }
    }

    private static Value? Get(Value? value, string key) => value?.Entries?.LastOrDefault(entry => string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))?.Value;
    private static string? Scalar(Value? value) => value?.Scalar;
    private static int? Number(string? value) => int.TryParse(value?.Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private sealed record Entry(string Key, Value Value);
    private sealed record Value(string? Scalar, IReadOnlyList<Entry>? Entries)
    {
        public static Value Text(string value) => new(value, null);
        public static Value Block(IReadOnlyList<Entry> values) => new(null, values);
    }

    private sealed class ClausewitzParser(string source)
    {
        private int _index;

        public Value Parse() => Value.Block(ParseEntries('\0'));

        private List<Entry> ParseEntries(char closing)
        {
            var entries = new List<Entry>();
            var bare = 0;
            while (true)
            {
                SkipSpaceAndComments();
                if (_index >= source.Length || (closing != '\0' && source[_index] == closing))
                {
                    if (_index < source.Length && closing != '\0') _index++;
                    return entries;
                }
                var key = ReadToken();
                if (string.IsNullOrWhiteSpace(key)) { _index++; continue; }
                SkipSpaceAndComments();
                if (_index < source.Length && source[_index] == '=')
                {
                    _index++;
                    SkipSpaceAndComments();
                    entries.Add(new Entry(key, ReadValue()));
                }
                else entries.Add(new Entry($"__{bare++}", Value.Text(key)));
            }
        }

        private Value ReadValue()
        {
            if (_index < source.Length && source[_index] == '{')
            {
                _index++;
                return Value.Block(ParseEntries('}'));
            }
            return Value.Text(ReadToken());
        }

        private string ReadToken()
        {
            SkipSpaceAndComments();
            if (_index >= source.Length) return "";
            if (source[_index] == '"')
            {
                _index++;
                var buffer = new System.Text.StringBuilder();
                while (_index < source.Length)
                {
                    var character = source[_index++];
                    if (character == '"') break;
                    if (character == '\\' && _index < source.Length) character = source[_index++];
                    buffer.Append(character);
                }
                return buffer.ToString();
            }
            var start = _index;
            while (_index < source.Length && !char.IsWhiteSpace(source[_index]) && source[_index] is not '=' and not '{' and not '}' and not '#') _index++;
            return source[start.._index];
        }

        private void SkipSpaceAndComments()
        {
            while (_index < source.Length)
            {
                if (char.IsWhiteSpace(source[_index])) { _index++; continue; }
                if (source[_index] != '#') return;
                while (_index < source.Length && source[_index] != '\n') _index++;
            }
        }
    }
}
