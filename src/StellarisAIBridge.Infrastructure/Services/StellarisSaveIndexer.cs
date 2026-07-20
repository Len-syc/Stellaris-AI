using System.Globalization;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.Infrastructure.Services;

/// <summary>
/// Builds compact, read-only SQLite projections directly from a Stellaris gamestate stream.
/// The parser materializes at most one entity block at a time and never creates a full-save AST.
/// </summary>
public sealed class StellarisSaveIndexer : IStellarisSaveIndexer, IDisposable
{
    public const string ParserVersion = "stellaris-index-v1";
    public const int IndexSchemaVersion = 1;
    public const long MaxGamestateBytes = 512L * 1024 * 1024;

    private const string ManifestFileName = "index-manifest.json";
    private const string StatusFileName = "index-status.json";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private static readonly Regex SafeDate = new("[^0-9.]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<SaveIndexBuildResult> IndexAsync(
        string profileId,
        string archiveDirectory,
        string saveFilePath,
        int retentionCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveFilePath);
        retentionCount = Math.Clamp(retentionCount, 1, 20);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryPath = null;
        try
        {
            var totalTimer = Stopwatch.StartNew();
            var source = new FileInfo(Path.GetFullPath(saveFilePath));
            if (!source.Exists) throw new FileNotFoundException("Save file was not found.", source.FullName);

            var parsedDirectory = Path.Combine(Path.GetFullPath(archiveDirectory), "parsed");
            var indexesDirectory = Path.Combine(parsedDirectory, "indexes");
            Directory.CreateDirectory(indexesDirectory);

            var phaseTimer = Stopwatch.StartNew();
            var fingerprint = await HashFileAsync(source.FullName, cancellationToken).ConfigureAwait(false);
            var hashSeconds = phaseTimer.Elapsed.TotalSeconds;
            var manifest = await ReadManifestAsync(parsedDirectory, cancellationToken).ConfigureAwait(false);
            var existing = manifest.Versions.FirstOrDefault(item =>
                string.Equals(item.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.ParserVersion, ParserVersion, StringComparison.Ordinal)
                && File.Exists(Path.Combine(indexesDirectory, item.FileName)));
            if (existing is not null)
            {
                manifest = manifest with { CurrentFile = existing.FileName };
                manifest = await PruneManifestAsync(parsedDirectory, manifest, retentionCount, cancellationToken).ConfigureAwait(false);
                var info = ToInfo(manifest, SaveIndexState.Ready, null);
                await WriteStatusAsync(parsedDirectory, info, cancellationToken).ConfigureAwait(false);
                return await ReadExistingResultAsync(Path.Combine(indexesDirectory, existing.FileName), info, cancellationToken).ConfigureAwait(false);
            }

            await WriteStatusAsync(parsedDirectory, ToInfo(manifest, SaveIndexState.Building, $"正在解析 {source.Name}"), cancellationToken).ConfigureAwait(false);

            temporaryPath = Path.Combine(indexesDirectory, $".building-{Guid.NewGuid():N}.sqlite3");
            IndexProjection projection;
            long gamestateBytes;
            await using (var saveStream = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan))
            using (var archive = new ZipArchive(saveStream, ZipArchiveMode.Read, leaveOpen: false))
            {
                var entry = archive.Entries.FirstOrDefault(item => string.Equals(item.FullName.Replace('\\', '/').TrimStart('/'), "gamestate", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("ZIP is missing gamestate.");
                if (entry.Length <= 0) throw new InvalidDataException("The gamestate entry is empty.");
                if (entry.Length > MaxGamestateBytes)
                    throw new InvalidDataException("Save gamestate exceeds the 512 MiB streaming parse limit.");
                gamestateBytes = entry.Length;

                await using var gamestate = entry.Open();
                using var reader = new StreamReader(
                    gamestate,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false),
                    detectEncodingFromByteOrderMarks: true,
                    bufferSize: 1024 * 1024,
                    leaveOpen: false);
                using var writer = new IndexWriter(temporaryPath);
                var parser = new StreamingProjectionParser(reader, writer, cancellationToken);
                phaseTimer.Restart();
                projection = parser.Parse();
                var parseSeconds = phaseTimer.Elapsed.TotalSeconds;
                phaseTimer.Restart();
                var localization = StellarisLocalizationResolver.Resolve(writer.NameKeys);
                writer.ApplyLocalization(localization);
                var localizationSeconds = phaseTimer.Elapsed.TotalSeconds;

                var preview = projection.ToPreview(source.Length, gamestateBytes);
                preview = preview with
                {
                    ParseInfo = preview.ParseInfo.Concat(new Dictionary<string, object?>
                    {
                        ["hash_seconds"] = Math.Round(hashSeconds, 3),
                        ["parse_seconds"] = Math.Round(parseSeconds, 3),
                        ["localization_seconds"] = Math.Round(localizationSeconds, 3),
                        ["total_seconds"] = Math.Round(totalTimer.Elapsed.TotalSeconds, 3)
                    }).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal)
                };
                var dashboard = projection.ToDashboard(source.Name);
                writer.WriteMetadata(new Dictionary<string, string?>
                {
                    ["parser_version"] = ParserVersion,
                    ["schema_version"] = IndexSchemaVersion.ToString(CultureInfo.InvariantCulture),
                    ["profile_id"] = profileId,
                    ["source_file_name"] = source.Name,
                    ["source_length"] = source.Length.ToString(CultureInfo.InvariantCulture),
                    ["gamestate_length"] = gamestateBytes.ToString(CultureInfo.InvariantCulture),
                    ["fingerprint"] = fingerprint,
                    ["game_date"] = projection.GameDate,
                    ["game_version"] = projection.GameVersion,
                    ["campaign_id"] = projection.CampaignId,
                    ["player_country_id"] = projection.PlayerCountryId?.ToString(CultureInfo.InvariantCulture),
                    ["parsed_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    ["preview_json"] = JsonSerializer.Serialize(preview, Json),
                    ["dashboard_json"] = JsonSerializer.Serialize(dashboard, Json)
                });
                writer.Commit();
            }

            var parsedAt = DateTimeOffset.UtcNow;
            var safeDate = SafeDate.Replace(string.IsNullOrWhiteSpace(projection.GameDate) ? "unknown" : projection.GameDate, "_");
            var indexName = $"{safeDate}-{fingerprint[..12].ToLowerInvariant()}-schema{IndexSchemaVersion}.sqlite3";
            var finalPath = Path.Combine(indexesDirectory, indexName);
            File.Move(temporaryPath, finalPath, true);
            temporaryPath = null;

            var version = new SaveIndexVersion(
                indexName,
                projection.GameDate,
                source.Name,
                fingerprint,
                ParserVersion,
                parsedAt,
                new FileInfo(finalPath).Length);
            manifest = manifest with
            {
                SchemaVersion = IndexSchemaVersion,
                ParserVersion = ParserVersion,
                CurrentFile = indexName,
                Versions = new[] { version }
                    .Concat(manifest.Versions.Where(item => !string.Equals(item.FileName, indexName, StringComparison.OrdinalIgnoreCase)))
                    .ToArray()
            };
            manifest = await PruneManifestAsync(parsedDirectory, manifest, retentionCount, cancellationToken).ConfigureAwait(false);
            var ready = ToInfo(manifest, SaveIndexState.Ready, null);
            await WriteStatusAsync(parsedDirectory, ready, cancellationToken).ConfigureAwait(false);
            return await ReadExistingResultAsync(finalPath, ready, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException or JsonException)
        {
            try
            {
                var parsedDirectory = Path.Combine(Path.GetFullPath(archiveDirectory), "parsed");
                var manifest = await ReadManifestAsync(parsedDirectory, CancellationToken.None).ConfigureAwait(false);
                await WriteStatusAsync(parsedDirectory, ToInfo(manifest, SaveIndexState.Failed, exception.Message), CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            throw;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
                catch (IOException) { }
            }
            _gate.Release();
        }
    }

    public async Task<SavePreview> PreviewAsync(string saveFilePath, CancellationToken cancellationToken = default)
    {
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "StellarisAIBridgePreview");
        Directory.CreateDirectory(temporaryRoot);
        var temporaryDatabase = Path.Combine(temporaryRoot, $"preview-{Guid.NewGuid():N}.sqlite3");
        try
        {
            var source = new FileInfo(Path.GetFullPath(saveFilePath));
            await using var saveStream = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
            using var archive = new ZipArchive(saveStream, ZipArchiveMode.Read, leaveOpen: false);
            var entry = archive.GetEntry("gamestate") ?? archive.Entries.FirstOrDefault(item => string.Equals(item.Name, "gamestate", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("ZIP is missing gamestate.");
            if (entry.Length > MaxGamestateBytes) throw new InvalidDataException("Save gamestate exceeds the 512 MiB streaming parse limit.");
            await using var gamestate = entry.Open();
            using var reader = new StreamReader(gamestate, Encoding.UTF8, true, 1024 * 1024, false);
            using var writer = new IndexWriter(temporaryDatabase);
            var projection = new StreamingProjectionParser(reader, writer, cancellationToken).Parse();
            return projection.ToPreview(source.Length, entry.Length);
        }
        finally
        {
            try { if (File.Exists(temporaryDatabase)) File.Delete(temporaryDatabase); }
            catch (IOException) { }
        }
    }

    public async Task<SaveIndexInfo> GetStatusAsync(string archiveDirectory, CancellationToken cancellationToken = default)
    {
        var parsedDirectory = Path.Combine(Path.GetFullPath(archiveDirectory), "parsed");
        var statusPath = Path.Combine(parsedDirectory, StatusFileName);
        if (File.Exists(statusPath))
        {
            try
            {
                await using var stream = File.OpenRead(statusPath);
                if (await JsonSerializer.DeserializeAsync<SaveIndexInfo>(stream, Json, cancellationToken).ConfigureAwait(false) is { } status)
                    return status;
            }
            catch (JsonException) { }
        }
        return ToInfo(await ReadManifestAsync(parsedDirectory, cancellationToken).ConfigureAwait(false), SaveIndexState.Ready, null);
    }

    public async Task<SaveIndexInfo> PruneAsync(string archiveDirectory, int retentionCount, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var parsedDirectory = Path.Combine(Path.GetFullPath(archiveDirectory), "parsed");
            var manifest = await ReadManifestAsync(parsedDirectory, cancellationToken).ConfigureAwait(false);
            manifest = await PruneManifestAsync(parsedDirectory, manifest, Math.Clamp(retentionCount, 1, 20), cancellationToken).ConfigureAwait(false);
            var info = ToInfo(manifest, SaveIndexState.Ready, null);
            await WriteStatusAsync(parsedDirectory, info, cancellationToken).ConfigureAwait(false);
            return info;
        }
        finally { _gate.Release(); }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IndexManifest> ReadManifestAsync(string parsedDirectory, CancellationToken cancellationToken)
    {
        var path = Path.Combine(parsedDirectory, ManifestFileName);
        if (!File.Exists(path)) return IndexManifest.Empty;
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<IndexManifest>(stream, Json, cancellationToken).ConfigureAwait(false) ?? IndexManifest.Empty;
        }
        catch (JsonException) { return IndexManifest.Empty; }
    }

    private static async Task<IndexManifest> PruneManifestAsync(string parsedDirectory, IndexManifest manifest, int retentionCount, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(parsedDirectory);
        var ordered = manifest.Versions
            .OrderByDescending(item => string.Equals(item.FileName, manifest.CurrentFile, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(item => item.ParsedAt)
            .ToArray();
        var retained = ordered.Take(retentionCount).ToList();
        var indexesDirectory = Path.Combine(parsedDirectory, "indexes");
        foreach (var removed in ordered.Skip(retentionCount))
        {
            var path = Path.Combine(indexesDirectory, Path.GetFileName(removed.FileName));
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException) { retained.Add(removed); }
            catch (UnauthorizedAccessException) { retained.Add(removed); }
        }
        var normalized = manifest with
        {
            CurrentFile = retained.Any(item => string.Equals(item.FileName, manifest.CurrentFile, StringComparison.OrdinalIgnoreCase))
                ? manifest.CurrentFile
                : retained.FirstOrDefault()?.FileName,
            Versions = retained
        };
        await WriteJsonAtomicAsync(Path.Combine(parsedDirectory, ManifestFileName), normalized, cancellationToken).ConfigureAwait(false);
        return normalized;
    }

    private static SaveIndexInfo ToInfo(IndexManifest manifest, SaveIndexState requestedState, string? message)
    {
        var current = manifest.Versions.FirstOrDefault(item => string.Equals(item.FileName, manifest.CurrentFile, StringComparison.OrdinalIgnoreCase));
        var state = requestedState == SaveIndexState.Ready && current is null ? SaveIndexState.Missing : requestedState;
        return new SaveIndexInfo(state, manifest.ParserVersion, current, manifest.Versions, DateTimeOffset.UtcNow, message);
    }

    private static Task WriteStatusAsync(string parsedDirectory, SaveIndexInfo status, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(parsedDirectory);
        return WriteJsonAtomicAsync(Path.Combine(parsedDirectory, StatusFileName), status, cancellationToken);
    }

    private static async Task WriteJsonAtomicAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, value, Json, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task<SaveIndexBuildResult> ReadExistingResultAsync(string databasePath, SaveIndexInfo info, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM metadata WHERE key IN ('preview_json','dashboard_json')";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        string? previewJson = null;
        string? dashboardJson = null;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            if (key == "preview_json") previewJson = reader.GetString(1);
            if (key == "dashboard_json") dashboardJson = reader.GetString(1);
        }
        var preview = previewJson is null ? throw new InvalidDataException("Index is missing preview metadata.") : JsonSerializer.Deserialize<SavePreview>(previewJson, Json)
            ?? throw new InvalidDataException("Index preview metadata is invalid.");
        var dashboard = dashboardJson is null ? throw new InvalidDataException("Index is missing dashboard metadata.") : JsonSerializer.Deserialize<SaveDashboardSnapshot>(dashboardJson, Json)
            ?? throw new InvalidDataException("Index dashboard metadata is invalid.");
        return new SaveIndexBuildResult(preview, dashboard, info);
    }

    public void Dispose() => _gate.Dispose();

    private sealed record IndexManifest(int SchemaVersion, string ParserVersion, string? CurrentFile, IReadOnlyList<SaveIndexVersion> Versions)
    {
        public static IndexManifest Empty { get; } = new(IndexSchemaVersion, StellarisSaveIndexer.ParserVersion, null, []);
    }

    private sealed class IndexWriter : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly SqliteTransaction _transaction;
        private readonly SqliteCommand _entity;
        private readonly SqliteCommand _metric;
        private bool _committed;

        public HashSet<string> NameKeys { get; } = new(StringComparer.Ordinal);

        public IndexWriter(string path)
        {
            _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
            _connection.Open();
            using (var setup = _connection.CreateCommand())
            {
                setup.CommandText = """
                    PRAGMA journal_mode=DELETE;
                    PRAGMA synchronous=NORMAL;
                    PRAGMA foreign_keys=ON;
                    CREATE TABLE metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE entities(
                        dataset TEXT NOT NULL,
                        id TEXT NOT NULL,
                        name TEXT NOT NULL,
                        name_key TEXT,
                        owner_id TEXT,
                        parent_id TEXT,
                        system_id TEXT,
                        sort_value REAL,
                        data_json TEXT NOT NULL,
                        PRIMARY KEY(dataset, id));
                    CREATE INDEX ix_entities_dataset_name ON entities(dataset, name COLLATE NOCASE);
                    CREATE INDEX ix_entities_owner ON entities(dataset, owner_id);
                    CREATE INDEX ix_entities_system ON entities(dataset, system_id);
                    CREATE TABLE metrics(
                        dataset TEXT NOT NULL,
                        entity_id TEXT NOT NULL,
                        key TEXT NOT NULL,
                        value REAL,
                        text_value TEXT,
                        PRIMARY KEY(dataset, entity_id, key));
                    CREATE INDEX ix_metrics_dataset_key ON metrics(dataset, key);
                    """;
                setup.ExecuteNonQuery();
            }
            _transaction = _connection.BeginTransaction();
            _entity = _connection.CreateCommand();
            _entity.Transaction = _transaction;
            _entity.CommandText = """
                INSERT OR REPLACE INTO entities(dataset,id,name,name_key,owner_id,parent_id,system_id,sort_value,data_json)
                VALUES($dataset,$id,$name,$nameKey,$owner,$parent,$system,$sort,$json)
                """;
            foreach (var parameter in new[] { "$dataset", "$id", "$name", "$nameKey", "$owner", "$parent", "$system", "$sort", "$json" })
                _entity.Parameters.Add(new SqliteParameter(parameter, null));
            _metric = _connection.CreateCommand();
            _metric.Transaction = _transaction;
            _metric.CommandText = "INSERT OR REPLACE INTO metrics(dataset,entity_id,key,value,text_value) VALUES($dataset,$id,$key,$value,$text)";
            foreach (var parameter in new[] { "$dataset", "$id", "$key", "$value", "$text" })
                _metric.Parameters.Add(new SqliteParameter(parameter, null));
        }

        public void WriteEntity(string dataset, string id, NameValue name, string? owner, string? parent, string? system, double? sort, object data)
        {
            if (!string.IsNullOrWhiteSpace(name.Key)) NameKeys.Add(name.Key);
            _entity.Parameters["$dataset"].Value = dataset;
            _entity.Parameters["$id"].Value = id;
            _entity.Parameters["$name"].Value = string.IsNullOrWhiteSpace(name.Display) ? id : name.Display;
            _entity.Parameters["$nameKey"].Value = (object?)name.Key ?? DBNull.Value;
            _entity.Parameters["$owner"].Value = (object?)owner ?? DBNull.Value;
            _entity.Parameters["$parent"].Value = (object?)parent ?? DBNull.Value;
            _entity.Parameters["$system"].Value = (object?)system ?? DBNull.Value;
            _entity.Parameters["$sort"].Value = (object?)sort ?? DBNull.Value;
            _entity.Parameters["$json"].Value = JsonSerializer.Serialize(data, Json);
            _entity.ExecuteNonQuery();
        }

        public void WriteMetric(string dataset, string entityId, string key, double? value, string? text = null)
        {
            _metric.Parameters["$dataset"].Value = dataset;
            _metric.Parameters["$id"].Value = entityId;
            _metric.Parameters["$key"].Value = key;
            _metric.Parameters["$value"].Value = (object?)value ?? DBNull.Value;
            _metric.Parameters["$text"].Value = (object?)text ?? DBNull.Value;
            _metric.ExecuteNonQuery();
        }

        public void WriteMetadata(IReadOnlyDictionary<string, string?> values)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = "INSERT OR REPLACE INTO metadata(key,value) VALUES($key,$value)";
            command.Parameters.AddWithValue("$key", "");
            command.Parameters.AddWithValue("$value", "");
            foreach (var (key, value) in values)
            {
                command.Parameters["$key"].Value = key;
                command.Parameters["$value"].Value = value ?? "";
                command.ExecuteNonQuery();
            }
        }

        public void ApplyLocalization(Dictionary<string, string> localization)
        {
            if (localization.Count == 0) return;
            using (var index = _connection.CreateCommand())
            {
                index.Transaction = _transaction;
                index.CommandText = "CREATE INDEX IF NOT EXISTS ix_entities_name_key ON entities(name_key)";
                index.ExecuteNonQuery();
            }
            using var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = "UPDATE entities SET name=$name WHERE name_key=$key AND (name=id OR name=name_key OR name='')";
            command.Parameters.AddWithValue("$name", "");
            command.Parameters.AddWithValue("$key", "");
            foreach (var (key, value) in localization)
            {
                command.Parameters["$name"].Value = value;
                command.Parameters["$key"].Value = key;
                command.ExecuteNonQuery();
            }
        }

        public void Commit()
        {
            _transaction.Commit();
            _committed = true;
        }

        public void Dispose()
        {
            _entity.Dispose();
            _metric.Dispose();
            if (!_committed) _transaction.Rollback();
            _transaction.Dispose();
            _connection.Dispose();
        }
    }

    private sealed class StreamingProjectionParser(TextReader reader, IndexWriter writer, CancellationToken cancellationToken)
    {
        private readonly ClausewitzTokenizer _tokens = new(reader);
        private readonly IndexProjection _projection = new();
        private int _steps;

        public IndexProjection Parse()
        {
            while (_tokens.Peek().Kind != TokenKind.End)
            {
                CheckCancellation();
                var key = _tokens.Next();
                if (key.Kind is TokenKind.OpenBrace or TokenKind.CloseBrace) { SkipUnexpected(key); continue; }
                if (_tokens.Peek().Kind != TokenKind.Equals) continue;
                _tokens.Next();
                switch (key.Text)
                {
                    case "version": _projection.GameVersion = ReadScalarOrSkip(); break;
                    case "name": _projection.SaveName = ReadScalarOrSkip(); break;
                    case "date": _projection.GameDate = NormaliseDate(ReadScalarOrSkip()); break;
                    case "player": ReadPlayer(); break;
                    case "country": ReadEntities("countries", [], ProjectCountry); break;
                    case "planets": ReadEntities("planets", ["planet"], ProjectPlanet); break;
                    case "colony": ReadEntities("colonies", [], ProjectColony); break;
                    case "galactic_object": ReadEntities("systems", [], ProjectSystem); break;
                    case "fleet": ReadEntities("fleets", [], ProjectFleet); break;
                    case "ships": ReadEntities("ships", [], ProjectShip); break;
                    case "starbase_mgr": ReadEntities("starbases", ["starbases"], ProjectStarbase); break;
                    case "leaders": ReadEntities("leaders", [], ProjectLeader); break;
                    case "war": ReadEntities("wars", [], ProjectWar); break;
                    case "situations": ReadEntities("situations", [], ProjectSituation); break;
                    case "megastructures": ReadEntities("points-of-interest", [], (id, node) => ProjectPointOfInterest(id, node, "megastructure")); break;
                    case "archaeological_sites": ReadEntities("points-of-interest", [], (id, node) => ProjectPointOfInterest(id, node, "archaeological-site")); break;
                    case "astral_rifts": ReadEntities("points-of-interest", [], (id, node) => ProjectPointOfInterest(id, node, "astral-rift")); break;
                    case "federation": ReadEntities("diplomacy", [], (id, node) => ProjectDiplomacyObject($"federation:{id}", node, "federation")); break;
                    case "galactic_community": ReadSingleton("diplomacy", "galactic-community", "galactic-community"); break;
                    case "market": ReadSingleton("economy", "galactic-market", "market"); break;
                    case "galaxy": ReadSingleton("galaxy", "galaxy", "galaxy"); break;
                    default: SkipValue(); break;
                }
            }
            return _projection;
        }

        private void ReadPlayer()
        {
            var value = ReadValue();
            _projection.PlayerCountryId = Integer(value.FirstDeep("country"));
        }

        private void ReadEntities(string dataset, string[] wrappers, Action<string, CwValue> project)
        {
            if (_tokens.Peek().Kind != TokenKind.OpenBrace) { SkipValue(); return; }
            ReadEntityContainer(wrappers, project, 0);
        }

        private void ReadEntityContainer(string[] wrappers, Action<string, CwValue> project, int depth)
        {
            Expect(TokenKind.OpenBrace);
            var bare = 0;
            while (_tokens.Peek().Kind is not TokenKind.CloseBrace and not TokenKind.End)
            {
                CheckCancellation();
                var keyToken = _tokens.Next();
                if (keyToken.Kind == TokenKind.OpenBrace)
                {
                    SkipBlockBody();
                    bare++;
                    continue;
                }
                if (_tokens.Peek().Kind != TokenKind.Equals) continue;
                _tokens.Next();
                var key = keyToken.Text;
                if (IsEntityId(key) && _tokens.Peek().Kind == TokenKind.OpenBrace)
                {
                    project(key, ReadValue());
                    continue;
                }
                if (depth < 4 && wrappers.Contains(key) && _tokens.Peek().Kind == TokenKind.OpenBrace)
                {
                    ReadEntityContainer([], project, depth + 1);
                    continue;
                }
                SkipValue();
            }
            if (_tokens.Peek().Kind == TokenKind.CloseBrace) _tokens.Next();
        }

        private void ReadSingleton(string dataset, string id, string kind)
        {
            var node = ReadValue();
            var name = ReadName(node, id);
            var data = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["kind"] = kind,
                ["name"] = name.Display,
                ["name_key"] = name.Key,
                ["fields"] = SelectedFields(node, CommonKeys, 100)
            };
            writer.WriteEntity(dataset, id, name, null, null, null, null, data);
        }

        private void ProjectCountry(string id, CwValue node)
        {
            _projection.CountryCount++;
            var selected = SelectedFields(node, CountryKeys, 300);
            var isPlayer = _projection.PlayerCountryId?.ToString(CultureInfo.InvariantCulture) == id;
            var isAi = node.Direct("ai")?.Entries is not null;
            if (isAi) _projection.ReadableAiCount++;
            var uid = Integer(First(selected, "saib_uid"));
            if (uid.HasValue)
            {
                _projection.UidReadyCount++;
                if (isPlayer) _projection.PlayerUid = uid;
            }
            var campaign = First(selected, "saib_campaign_id");
            if (isPlayer && !string.IsNullOrWhiteSpace(campaign)) _projection.CampaignId = campaign;

            var name = ReadName(node, id);
            var capital = First(selected, "capital");
            var military = Number(First(selected, "military_power"));
            var economy = Number(First(selected, "economy_power"));
            var technology = Number(First(selected, "tech_power")) ?? Number(First(selected, "technology_power"));
            var data = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["name"] = name.Display,
                ["name_key"] = name.Key,
                ["is_player"] = isPlayer,
                ["is_ai"] = isAi,
                ["capital_planet_id"] = capital,
                ["authority"] = First(selected, "authority"),
                ["government"] = First(selected, "government"),
                ["origin"] = First(selected, "origin"),
                ["personality"] = First(selected, "personality"),
                ["ethics"] = Values(selected, "ethic"),
                ["civics"] = Values(selected, "civic"),
                ["military_power"] = military,
                ["economy_power"] = economy,
                ["technology_power"] = technology,
                ["saib_uid"] = uid,
                ["campaign_id"] = campaign
            };
            writer.WriteEntity("countries", id, name, id, capital, null, military, data);
            writer.WriteMetric("countries", id, "military_power", military);
            writer.WriteMetric("countries", id, "economy_power", economy);
            writer.WriteMetric("countries", id, "technology_power", technology);

            var resources = NumericMap(node.Path("standard_economy_module", "resources"));
            if (resources.Count == 0) resources = NumericMap(node.Direct("resources"));
            var balance = NumericMap(node.Path("budget", "current_month", "balance"));
            if (balance.Count == 0) balance = NumericMap(node.Path("budget", "last_month", "balance"));
            var economyData = new Dictionary<string, object?>
            {
                ["country_id"] = id,
                ["country_name"] = name.Display,
                ["is_player"] = isPlayer,
                ["resources"] = resources,
                ["monthly_balance"] = balance
            };
            writer.WriteEntity("economy", id, name, id, null, null, balance.TryGetValue("alloys", out var alloys) ? alloys : null, economyData);
            foreach (var (resource, amount) in resources) writer.WriteMetric("economy", id, $"stockpile:{resource}", amount);
            foreach (var (resource, amount) in balance) writer.WriteMetric("economy", id, $"balance:{resource}", amount);

            var tech = node.Direct("tech_status");
            var completed = tech?.DirectValues("technology").Distinct(StringComparer.Ordinal).Take(2000).ToArray() ?? [];
            var alternatives = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var category in new[] { "physics", "society", "engineering" })
                alternatives[category] = tech?.Path("alternatives", category)?.BareScalars().Distinct(StringComparer.Ordinal).Take(20).ToArray() ?? [];
            writer.WriteEntity("research", id, name, id, null, null, completed.Length, new
            {
                country_id = id,
                country_name = name.Display,
                is_player = isPlayer,
                completed_technologies = completed,
                alternatives
            });
            writer.WriteMetric("research", id, "completed_count", completed.Length);

            ProjectCountryRelations(id, node.Direct("relations"));
        }

        private void ProjectCountryRelations(string sourceId, CwValue? relations)
        {
            if (relations?.Entries is null) return;
            foreach (var entry in relations.Entries.Where(item => IsEntityId(item.Key) && item.Value.Entries is not null))
            {
                var selected = SelectedFields(entry.Value, RelationKeys, 100);
                var id = $"{sourceId}:{entry.Key}";
                var data = new Dictionary<string, object?>
                {
                    ["id"] = id,
                    ["source_country_id"] = sourceId,
                    ["target_country_id"] = entry.Key,
                    ["opinion"] = Number(First(selected, "opinion")),
                    ["trust"] = Number(First(selected, "trust")),
                    ["flags"] = selected.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal)
                };
                writer.WriteEntity("diplomacy", id, new NameValue(id, null), sourceId, entry.Key, null, Number(First(selected, "opinion")), data);
            }
        }

        private void ProjectPlanet(string id, CwValue node)
        {
            _projection.PlanetCount++;
            var name = ReadName(node, id);
            var owner = Scalar(node.Direct("owner"));
            var system = Scalar(node.Path("coordinate", "origin")) ?? Scalar(node.Direct("solar_system"));
            var colony = Scalar(node.Direct("colony"));
            var size = Number(Scalar(node.Direct("planet_size")));
            var planetClass = Scalar(node.Direct("planet_class"));
            var selected = SelectedFields(node, PlanetKeys, 100);
            var data = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["name"] = name.Display,
                ["name_key"] = name.Key,
                ["owner_id"] = owner,
                ["controller_id"] = Scalar(node.Direct("controller")),
                ["system_id"] = system,
                ["colony_id"] = colony,
                ["planet_class"] = planetClass,
                ["size"] = size,
                ["designation"] = First(selected, "planet_designation") ?? First(selected, "designation"),
                ["deposits"] = node.Direct("deposits")?.BareScalars().Take(200).ToArray() ?? [],
                ["modifiers"] = NumericMap(node.Direct("variables"))
            };
            writer.WriteEntity("planets", id, name, owner, colony, system, size, data);

            if (_projection.PlayerCountryId?.ToString(CultureInfo.InvariantCulture) == owner)
            {
                var output = NumericMap(node.Direct("output"));
                var upkeep = NumericMap(node.Direct("upkeep"));
                _projection.Colonies.Add(new SaveColonyFact(id, name.Display, system ?? "", First(selected, "planet_designation") ?? "", [], [], output, upkeep));
            }
        }

        private void ProjectColony(string id, CwValue node)
        {
            _projection.ColonyCount++;
            var planetId = Scalar(node.Direct("planet")) ?? Scalar(node.Direct("planet_id")) ?? id;
            var name = ReadName(node, planetId);
            var selected = SelectedFields(node, ColonyKeys, 150);
            var buildings = Values(selected, "building").Concat(node.Direct("buildings")?.BareScalars() ?? []).Distinct(StringComparer.Ordinal).Take(300).ToArray();
            var districts = Values(selected, "district").Concat(node.Direct("districts")?.BareScalars() ?? []).Distinct(StringComparer.Ordinal).Take(300).ToArray();
            var population = Number(First(selected, "population")) ?? Number(First(selected, "num_pops"));
            var stability = Number(First(selected, "stability"));
            var data = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["planet_id"] = planetId,
                ["name"] = name.Display,
                ["population"] = population,
                ["housing"] = Number(First(selected, "housing")),
                ["jobs"] = Number(First(selected, "jobs")),
                ["free_jobs"] = Number(First(selected, "free_jobs")),
                ["unemployment"] = Number(First(selected, "unemployment")),
                ["stability"] = stability,
                ["amenities"] = Number(First(selected, "amenities")),
                ["crime"] = Number(First(selected, "crime")),
                ["buildings"] = buildings,
                ["districts"] = districts,
                ["build_queue"] = Values(selected, "type").Take(100).ToArray()
            };
            writer.WriteEntity("colonies", id, name, null, planetId, null, population, data);
            writer.WriteMetric("colonies", id, "population", population);
            writer.WriteMetric("colonies", id, "stability", stability);
        }

        private void ProjectSystem(string id, CwValue node)
        {
            _projection.SystemCount++;
            var name = ReadName(node, id);
            var owner = Scalar(node.Direct("owner"));
            var data = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["name"] = name.Display,
                ["name_key"] = name.Key,
                ["owner_id"] = owner,
                ["x"] = Number(Scalar(node.Path("coordinate", "x"))),
                ["y"] = Number(Scalar(node.Path("coordinate", "y"))),
                ["star_id"] = Scalar(node.Direct("star")),
                ["hyperlanes"] = node.Direct("hyperlane")?.AllScalars().Where(IsEntityId).Distinct(StringComparer.Ordinal).Take(100).ToArray() ?? []
            };
            writer.WriteEntity("systems", id, name, owner, null, id, null, data);
        }

        private void ProjectFleet(string id, CwValue node)
        {
            _projection.FleetCount++;
            var name = ReadName(node, id);
            var selected = SelectedFields(node, FleetKeys, 100);
            var owner = Scalar(node.Direct("owner")) ?? First(selected, "owner");
            var system = Scalar(node.Direct("solar_system")) ?? First(selected, "system") ?? First(selected, "system_id");
            var power = Number(First(selected, "military_power")) ?? Number(First(selected, "fleet_power"));
            var ships = node.Direct("ships")?.BareScalars().Where(IsEntityId).Distinct(StringComparer.Ordinal).ToArray() ?? [];
            var data = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["name"] = name.Display,
                ["name_key"] = name.Key,
                ["owner_id"] = owner,
                ["system_id"] = system,
                ["military_power"] = power,
                ["ship_count"] = ships.Length,
                ["ship_ids"] = ships,
                ["role"] = First(selected, "role"),
                ["status"] = First(selected, "status")
            };
            writer.WriteEntity("fleets", id, name, owner, null, system, power, data);
            writer.WriteMetric("fleets", id, "military_power", power);
            writer.WriteMetric("fleets", id, "ship_count", ships.Length);
        }

        private void ProjectShip(string id, CwValue node)
        {
            _projection.ShipCount++;
            var name = ReadName(node, id);
            var selected = SelectedFields(node, ShipKeys, 100);
            var owner = Scalar(node.Direct("owner")) ?? First(selected, "owner");
            var fleet = Scalar(node.Direct("fleet")) ?? First(selected, "fleet");
            var system = Scalar(node.Direct("solar_system")) ?? First(selected, "system");
            var power = Number(First(selected, "military_power"));
            writer.WriteEntity("ships", id, name, owner, fleet, system, power, new
            {
                id,
                name = name.Display,
                name_key = name.Key,
                owner_id = owner,
                fleet_id = fleet,
                system_id = system,
                design_id = First(selected, "design"),
                ship_size = First(selected, "ship_size"),
                military_power = power,
                hull = Number(First(selected, "hull")),
                armor = Number(First(selected, "armor")),
                shield = Number(First(selected, "shield"))
            });
        }

        private void ProjectStarbase(string id, CwValue node)
        {
            var name = ReadName(node, id);
            var selected = SelectedFields(node, StarbaseKeys, 100);
            var owner = Scalar(node.Direct("owner")) ?? First(selected, "owner");
            var system = Scalar(node.Direct("system")) ?? First(selected, "solar_system");
            writer.WriteEntity("starbases", id, name, owner, null, system, Number(First(selected, "military_power")), new
            {
                id,
                name = name.Display,
                name_key = name.Key,
                owner_id = owner,
                system_id = system,
                level = First(selected, "level"),
                military_power = Number(First(selected, "military_power")),
                modules = Values(selected, "module"),
                buildings = Values(selected, "building")
            });
        }

        private void ProjectLeader(string id, CwValue node)
        {
            var name = ReadName(node, id);
            var selected = SelectedFields(node, LeaderKeys, 100);
            var owner = Scalar(node.Direct("country")) ?? First(selected, "owner");
            var level = Number(First(selected, "level"));
            writer.WriteEntity("leaders", id, name, owner, First(selected, "assignment"), null, level, new
            {
                id,
                name = name.Display,
                name_key = name.Key,
                country_id = owner,
                leader_class = First(selected, "class") ?? First(selected, "leader_class"),
                level,
                age = Number(First(selected, "age")),
                traits = Values(selected, "trait"),
                assignment = First(selected, "assignment")
            });
        }

        private void ProjectWar(string id, CwValue node)
        {
            var name = ReadName(node, id);
            var selected = SelectedFields(node, WarKeys, 300);
            var attackers = Values(selected, "attacker").Concat(node.Direct("attackers")?.AllScalars() ?? []).Where(IsEntityId).Distinct(StringComparer.Ordinal).Take(100).ToArray();
            var defenders = Values(selected, "defender").Concat(node.Direct("defenders")?.AllScalars() ?? []).Where(IsEntityId).Distinct(StringComparer.Ordinal).Take(100).ToArray();
            writer.WriteEntity("wars", id, name, null, null, null, attackers.Length + defenders.Length, new
            {
                id,
                name = name.Display,
                name_key = name.Key,
                start_date = First(selected, "start_date") ?? First(selected, "date"),
                attackers,
                defenders,
                war_goal = First(selected, "war_goal"),
                outcome = First(selected, "outcome")
            });
        }

        private void ProjectSituation(string id, CwValue node)
        {
            var name = ReadName(node, id);
            var selected = SelectedFields(node, SituationKeys, 100);
            var owner = First(selected, "owner");
            var progress = Number(First(selected, "progress"));
            writer.WriteEntity("situations", id, name, owner, null, null, progress, new
            {
                id,
                name = name.Display,
                name_key = name.Key,
                owner_id = owner,
                situation_type = First(selected, "type"),
                stage = First(selected, "stage"),
                progress,
                target = First(selected, "target")
            });
        }

        private void ProjectPointOfInterest(string id, CwValue node, string kind)
        {
            var name = ReadName(node, id);
            var selected = SelectedFields(node, PointKeys, 100);
            var owner = First(selected, "owner");
            var system = First(selected, "system") ?? First(selected, "solar_system");
            writer.WriteEntity("points-of-interest", $"{kind}:{id}", name, owner, id, system, Number(First(selected, "progress")), new
            {
                id,
                kind,
                name = name.Display,
                name_key = name.Key,
                owner_id = owner,
                system_id = system,
                type = First(selected, "type"),
                stage = First(selected, "stage"),
                progress = Number(First(selected, "progress"))
            });
        }

        private void ProjectDiplomacyObject(string id, CwValue node, string kind)
        {
            var name = ReadName(node, id);
            var selected = SelectedFields(node, RelationKeys.Concat(CommonKeys).ToHashSet(StringComparer.Ordinal), 200);
            writer.WriteEntity("diplomacy", id, name, First(selected, "owner"), null, null, null, new
            {
                id,
                kind,
                name = name.Display,
                name_key = name.Key,
                members = Values(selected, "member").Concat(Values(selected, "country")).Distinct(StringComparer.Ordinal).Take(100).ToArray(),
                fields = selected
            });
        }

        private string ReadScalarOrSkip()
        {
            var token = _tokens.Peek();
            if (token.Kind is TokenKind.Atom or TokenKind.String) return _tokens.Next().Text;
            SkipValue();
            return "";
        }

        private CwValue ReadValue()
        {
            var token = _tokens.Next();
            if (token.Kind != TokenKind.OpenBrace) return CwValue.Text(token.Text);
            var entries = new List<CwEntry>();
            var bare = 0;
            while (_tokens.Peek().Kind is not TokenKind.CloseBrace and not TokenKind.End)
            {
                CheckCancellation();
                var first = _tokens.Next();
                if (first.Kind == TokenKind.OpenBrace)
                {
                    entries.Add(new CwEntry($"__{bare++}", ReadBlockBody()));
                    continue;
                }
                if (_tokens.Peek().Kind == TokenKind.Equals)
                {
                    _tokens.Next();
                    entries.Add(new CwEntry(first.Text, ReadValue()));
                }
                else entries.Add(new CwEntry($"__{bare++}", CwValue.Text(first.Text)));
            }
            if (_tokens.Peek().Kind == TokenKind.CloseBrace) _tokens.Next();
            return CwValue.Block(entries);
        }

        private CwValue ReadBlockBody()
        {
            var entries = new List<CwEntry>();
            var bare = 0;
            while (_tokens.Peek().Kind is not TokenKind.CloseBrace and not TokenKind.End)
            {
                var first = _tokens.Next();
                if (first.Kind == TokenKind.OpenBrace) { entries.Add(new CwEntry($"__{bare++}", ReadBlockBody())); continue; }
                if (_tokens.Peek().Kind == TokenKind.Equals)
                {
                    _tokens.Next();
                    entries.Add(new CwEntry(first.Text, ReadValue()));
                }
                else entries.Add(new CwEntry($"__{bare++}", CwValue.Text(first.Text)));
            }
            if (_tokens.Peek().Kind == TokenKind.CloseBrace) _tokens.Next();
            return CwValue.Block(entries);
        }

        private void SkipValue()
        {
            var token = _tokens.Next();
            if (token.Kind == TokenKind.OpenBrace) SkipBlockBody();
        }

        private void SkipBlockBody()
        {
            var depth = 1;
            while (depth > 0)
            {
                CheckCancellation();
                var token = _tokens.Next();
                if (token.Kind == TokenKind.End) return;
                if (token.Kind == TokenKind.OpenBrace) depth++;
                else if (token.Kind == TokenKind.CloseBrace) depth--;
            }
        }

        private void Expect(TokenKind kind)
        {
            var token = _tokens.Next();
            if (token.Kind != kind) throw new InvalidDataException($"Expected {kind}, found {token.Kind}.");
        }

        private static void SkipUnexpected(Token token) { }

        private void CheckCancellation()
        {
            if ((++_steps & 0x3fff) == 0) cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private sealed class IndexProjection
    {
        public string GameVersion { get; set; } = "";
        public string SaveName { get; set; } = "";
        public string GameDate { get; set; } = "";
        public string CampaignId { get; set; } = "";
        public int? PlayerCountryId { get; set; }
        public int? PlayerUid { get; set; }
        public int CountryCount { get; set; }
        public int ReadableAiCount { get; set; }
        public int UidReadyCount { get; set; }
        public int PlanetCount { get; set; }
        public int ColonyCount { get; set; }
        public int FleetCount { get; set; }
        public int ShipCount { get; set; }
        public int SystemCount { get; set; }
        public List<SaveColonyFact> Colonies { get; } = [];

        public SavePreview ToPreview(long saveBytes, long gamestateBytes)
        {
            var actionable = PlayerCountryId.HasValue && UidReadyCount > 0;
            var warnings = new List<string>();
            if (!PlayerCountryId.HasValue) warnings.Add("Save is missing a readable player country.");
            if (UidReadyCount == 0) warnings.Add("The save has no usable saib_uid values. Load the mod in-game and save once manually.");
            return new SavePreview(
                GameDate,
                PlayerCountryId ?? -1,
                CountryCount,
                ReadableAiCount,
                UidReadyCount,
                Math.Max(0, ReadableAiCount - UidReadyCount),
                actionable,
                new Dictionary<string, object?>
                {
                    ["zip_bytes"] = saveBytes,
                    ["gamestate_bytes"] = gamestateBytes,
                    ["streaming"] = true,
                    ["planet_count"] = PlanetCount,
                    ["colony_count"] = ColonyCount,
                    ["fleet_count"] = FleetCount,
                    ["ship_count"] = ShipCount,
                    ["system_count"] = SystemCount
                },
                warnings);
        }

        public SaveDashboardSnapshot ToDashboard(string sourceFileName)
        {
            var warnings = new List<string>();
            if (string.IsNullOrWhiteSpace(CampaignId)) warnings.Add("存档未包含 saib_campaign_id；仅在战役绑定确认后与实时快照合并。");
            var industries = Colonies.SelectMany(colony =>
                colony.Buildings.Select((building, index) => new SaveIndustryFact($"{colony.PlanetId}:building:{index}", "building", building, colony.PlanetId, colony.Output, colony.Upkeep))
                    .Concat(colony.Districts.Select((district, index) => new SaveIndustryFact($"{colony.PlanetId}:district:{index}", "district", district, colony.PlanetId, colony.Output, colony.Upkeep))))
                .ToArray();
            return new SaveDashboardSnapshot(ParserVersion, sourceFileName, GameDate, CampaignId, PlayerCountryId, PlayerUid, DateTimeOffset.UtcNow, Colonies, [], industries, warnings);
        }
    }

    private static class StellarisLocalizationResolver
    {
        private static readonly Regex Entry = new("^\\s*(?<key>[A-Za-z0-9_.@-]+):\\d*\\s+\"(?<value>(?:\\\\.|[^\"])*)\"", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex QuotedPath = new("(?:path|archive)\\s*=\\s*\"(?<path>[^\"]+)\"", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static Dictionary<string, string> Resolve(HashSet<string> keys)
        {
            if (keys.Count == 0) return new Dictionary<string, string>();
            var pending = new HashSet<string>(keys, StringComparer.Ordinal);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var directory in DiscoverLocalizationDirectories())
            {
                if (pending.Count == 0) break;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory, "*.yml", SearchOption.AllDirectories))
                    {
                        foreach (var line in File.ReadLines(file, Encoding.UTF8))
                        {
                            var match = Entry.Match(line);
                            if (!match.Success || !pending.Contains(match.Groups["key"].Value)) continue;
                            var key = match.Groups["key"].Value;
                            result[key] = Unescape(match.Groups["value"].Value);
                            pending.Remove(key);
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            return result;
        }

        private static IEnumerable<string> DiscoverLocalizationDirectories()
        {
            var gameRoots = DiscoverGameRoots().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var modRoots = DiscoverEnabledModRoots().Distinct(StringComparer.OrdinalIgnoreCase).Reverse().ToArray();
            foreach (var language in new[] { "simp_chinese", "english" })
            {
                foreach (var root in modRoots.Concat(gameRoots))
                {
                    var path = Path.Combine(root, "localisation", language);
                    if (Directory.Exists(path)) yield return path;
                }
            }
        }

        private static IEnumerable<string> DiscoverEnabledModRoots()
        {
            var documents = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Paradox Interactive", "Stellaris");
            var loadPath = Path.Combine(documents, "dlc_load.json");
            if (!File.Exists(loadPath)) yield break;
            string text;
            try { text = File.ReadAllText(loadPath, Encoding.UTF8); }
            catch (IOException) { yield break; }
            JsonDocument document;
            try { document = JsonDocument.Parse(text); }
            catch (JsonException) { yield break; }
            using (document)
            {
            if (!document.RootElement.TryGetProperty("enabled_mods", out var mods) || mods.ValueKind != JsonValueKind.Array) yield break;
            foreach (var descriptorValue in mods.EnumerateArray())
            {
                var descriptor = descriptorValue.GetString();
                if (string.IsNullOrWhiteSpace(descriptor)) continue;
                var descriptorPath = Path.IsPathRooted(descriptor) ? descriptor : Path.Combine(documents, descriptor.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(descriptorPath)) continue;
                string descriptorText;
                try { descriptorText = File.ReadAllText(descriptorPath, Encoding.UTF8); }
                catch (IOException) { continue; }
                var match = QuotedPath.Match(descriptorText);
                if (!match.Success) continue;
                var modRoot = Environment.ExpandEnvironmentVariables(match.Groups["path"].Value.Replace('/', Path.DirectorySeparatorChar));
                if (!Path.IsPathRooted(modRoot)) modRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(descriptorPath)!, modRoot));
                if (Directory.Exists(modRoot)) yield return modRoot;
            }
            }
        }

        private static IEnumerable<string> DiscoverGameRoots()
        {
            var steamRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (OperatingSystem.IsWindows())
            {
                foreach (var keyPath in new[] { @"HKEY_CURRENT_USER\Software\Valve\Steam", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam" })
                {
                    foreach (var valueName in new[] { "SteamPath", "InstallPath" })
                    {
                        if (Registry.GetValue(keyPath, valueName, null) is string value && Directory.Exists(value)) steamRoots.Add(value.Replace('/', Path.DirectorySeparatorChar));
                    }
                }
            }
            steamRoots.Add(@"D:\Program Files\Steam");
            foreach (var steam in steamRoots.Where(Directory.Exists))
            {
                var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steam };
                var libraryFile = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(libraryFile))
                {
                    foreach (Match match in Regex.Matches(File.ReadAllText(libraryFile), "\"path\"\\s+\"(?<path>[^\"]+)\"", RegexOptions.CultureInvariant))
                        libraries.Add(match.Groups["path"].Value.Replace("\\\\", "\\"));
                }
                foreach (var library in libraries)
                {
                    var root = Path.Combine(library, "steamapps", "common", "Stellaris");
                    if (Directory.Exists(root)) yield return root;
                }
            }
        }

        private static string Unescape(string value) => value.Replace("\\\"", "\"").Replace("\\n", " ").Replace("\\\\", "\\");
    }

    private sealed record NameValue(string Display, string? Key);
    private sealed record CwEntry(string Key, CwValue Value);
    private sealed record CwValue(string? Scalar, IReadOnlyList<CwEntry>? Entries)
    {
        public static CwValue Text(string value) => new(value, null);
        public static CwValue Block(IReadOnlyList<CwEntry> entries) => new(null, entries);
        public CwValue? Direct(string key) => Entries?.LastOrDefault(entry => string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))?.Value;
        public IEnumerable<string> DirectValues(string key) => Entries?.Where(entry => string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase)).Select(entry => entry.Value.Scalar).OfType<string>() ?? [];
        public CwValue? Path(params string[] path)
        {
            CwValue? current = this;
            foreach (var segment in path) current = current?.Direct(segment);
            return current;
        }
        public string? FirstDeep(string key)
        {
            if (Entries is null) return null;
            foreach (var entry in Entries)
            {
                if (string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase) && entry.Value.Scalar is { Length: > 0 } scalar) return scalar;
                if (entry.Value.FirstDeep(key) is { Length: > 0 } nested) return nested;
            }
            return null;
        }
        public IEnumerable<string> BareScalars() => Entries?.Where(entry => entry.Key.StartsWith("__", StringComparison.Ordinal) && entry.Value.Scalar is not null).Select(entry => entry.Value.Scalar!) ?? [];
        public IEnumerable<string> AllScalars()
        {
            if (Scalar is not null) { yield return Scalar; yield break; }
            foreach (var entry in Entries ?? []) foreach (var value in entry.Value.AllScalars()) yield return value;
        }
    }

    private enum TokenKind { Atom, String, OpenBrace, CloseBrace, Equals, End }
    private readonly record struct Token(TokenKind Kind, string Text);

    private sealed class ClausewitzTokenizer(TextReader reader)
    {
        private readonly char[] _buffer = new char[64 * 1024];
        private int _bufferPosition;
        private int _bufferLength;
        private Token? _peeked;

        public Token Peek() => _peeked ??= ReadToken();
        public Token Next()
        {
            var token = Peek();
            _peeked = null;
            return token;
        }

        private Token ReadToken()
        {
            SkipWhitespaceAndComments();
            var current = Current;
            if (current < 0) return new Token(TokenKind.End, "");
            if (current == '{') { Advance(); return new Token(TokenKind.OpenBrace, "{"); }
            if (current == '}') { Advance(); return new Token(TokenKind.CloseBrace, "}"); }
            if (current == '=') { Advance(); return new Token(TokenKind.Equals, "="); }
            if (current == '"') return ReadString();
            var builder = new StringBuilder(32);
            while (Current >= 0 && !char.IsWhiteSpace((char)Current) && Current is not '=' and not '{' and not '}' and not '#')
            {
                builder.Append((char)Current);
                Advance();
            }
            return new Token(TokenKind.Atom, builder.ToString());
        }

        private Token ReadString()
        {
            Advance();
            var builder = new StringBuilder();
            while (Current >= 0)
            {
                var character = (char)Current;
                Advance();
                if (character == '"') break;
                if (character == '\\' && Current >= 0)
                {
                    var escaped = (char)Current;
                    Advance();
                    builder.Append(escaped switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => escaped });
                }
                else builder.Append(character);
            }
            return new Token(TokenKind.String, builder.ToString());
        }

        private void SkipWhitespaceAndComments()
        {
            while (true)
            {
                while (Current >= 0 && char.IsWhiteSpace((char)Current)) Advance();
                if (Current != '#') return;
                while (Current >= 0 && Current != '\n') Advance();
            }
        }

        private int Current => _bufferPosition < _bufferLength ? _buffer[_bufferPosition] : FillBuffer();

        private int FillBuffer()
        {
            _bufferLength = reader.Read(_buffer, 0, _buffer.Length);
            _bufferPosition = 0;
            return _bufferLength == 0 ? -1 : _buffer[0];
        }

        private void Advance()
        {
            if (_bufferPosition < _bufferLength) _bufferPosition++;
        }
    }

    private static readonly HashSet<string> CommonKeys = new(["name", "type", "owner", "country", "system", "solar_system", "stage", "progress", "date"], StringComparer.Ordinal);
    private static readonly HashSet<string> CountryKeys = new(["saib_uid", "saib_campaign_id", "capital", "authority", "government", "origin", "personality", "ethic", "civic", "military_power", "economy_power", "tech_power", "technology_power"], StringComparer.Ordinal);
    private static readonly HashSet<string> RelationKeys = new(["owner", "country", "member", "opinion", "trust", "attitude", "relation", "communications", "open_borders", "non_aggression_pact", "commercial_pact", "research_agreement", "defensive_pact", "guarantee_independence", "support_independence", "at_war"], StringComparer.Ordinal);
    private static readonly HashSet<string> PlanetKeys = new(["planet_designation", "designation", "population", "num_pops", "stability", "housing", "jobs", "free_jobs", "unemployment", "amenities", "crime"], StringComparer.Ordinal);
    private static readonly HashSet<string> ColonyKeys = new(["population", "num_pops", "housing", "jobs", "free_jobs", "unemployment", "stability", "amenities", "crime", "building", "district", "type"], StringComparer.Ordinal);
    private static readonly HashSet<string> FleetKeys = new(["owner", "system", "system_id", "solar_system", "military_power", "fleet_power", "role", "status"], StringComparer.Ordinal);
    private static readonly HashSet<string> ShipKeys = new(["owner", "fleet", "system", "solar_system", "design", "ship_size", "military_power", "hull", "armor", "shield"], StringComparer.Ordinal);
    private static readonly HashSet<string> StarbaseKeys = new(["owner", "system", "solar_system", "level", "military_power", "module", "building"], StringComparer.Ordinal);
    private static readonly HashSet<string> LeaderKeys = new(["owner", "country", "class", "leader_class", "level", "age", "trait", "assignment"], StringComparer.Ordinal);
    private static readonly HashSet<string> WarKeys = new(["start_date", "date", "attacker", "defender", "war_goal", "outcome"], StringComparer.Ordinal);
    private static readonly HashSet<string> SituationKeys = new(["owner", "type", "stage", "progress", "target"], StringComparer.Ordinal);
    private static readonly HashSet<string> PointKeys = new(["owner", "system", "solar_system", "type", "stage", "progress"], StringComparer.Ordinal);

    private static Dictionary<string, List<string>> SelectedFields(CwValue node, IReadOnlySet<string> keys, int maxValues)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Visit(node);
        return result;
        void Visit(CwValue current)
        {
            foreach (var entry in current.Entries ?? [])
            {
                if (entry.Value.Scalar is { } scalar && keys.Contains(entry.Key))
                {
                    if (!result.TryGetValue(entry.Key, out var values)) result[entry.Key] = values = [];
                    if (values.Count < maxValues) values.Add(scalar);
                }
                if (entry.Value.Entries is not null) Visit(entry.Value);
            }
        }
    }

    private static Dictionary<string, double> NumericMap(CwValue? node)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (node?.Entries is null) return result;
        Visit(node);
        return result;
        void Visit(CwValue current)
        {
            foreach (var entry in current.Entries ?? [])
            {
                if (entry.Value.Scalar is { } scalar && !entry.Key.StartsWith("__", StringComparison.Ordinal) && Number(scalar) is { } number)
                    result[entry.Key] = result.GetValueOrDefault(entry.Key) + number;
                else if (entry.Value.Entries is not null) Visit(entry.Value);
            }
        }
    }

    private static NameValue ReadName(CwValue node, string fallback)
    {
        var name = node.Direct("name");
        if (name?.Scalar is { Length: > 0 } literal) return new NameValue(literal, null);
        var key = Scalar(name?.Direct("key")) ?? name?.FirstDeep("key");
        return new NameValue(string.IsNullOrWhiteSpace(key) ? fallback : key, string.IsNullOrWhiteSpace(key) ? null : key);
    }

    private static string? First(IReadOnlyDictionary<string, List<string>> values, string key) => values.TryGetValue(key, out var list) ? list.FirstOrDefault() : null;
    private static string[] Values(IReadOnlyDictionary<string, List<string>> values, string key) => values.TryGetValue(key, out var list) ? list.Distinct(StringComparer.Ordinal).ToArray() : [];
    private static string? Scalar(CwValue? value) => value?.Scalar;
    private static int? Integer(string? value) => int.TryParse(value?.Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;
    private static double? Number(string? value) => double.TryParse(value?.Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null;
    private static bool IsEntityId(string value) => uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
    private static string NormaliseDate(string value)
    {
        try { return GameDate.Parse(value).ToString(); }
        catch (FormatException) { return value.Trim('"'); }
    }
}
