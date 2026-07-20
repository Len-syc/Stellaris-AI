using System.Text.Json;
using Microsoft.Data.Sqlite;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.Infrastructure.Repository;

public sealed class SqliteBridgeRepository(RuntimePaths paths) : IGameStateRepository, IAuditRepository, IDisposable
{
    private const int AuditLimit = 5000;
    private const int AdvisorSnapshotLimitPerCampaign = 2000;
    private const int AdvisorEventLimitPerCampaign = 20000;
    private const int TelemetryFrameLimitPerCampaign = 10000;
    private const int TelemetryRecordLimitPerCampaign = 100000;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private bool _initialized;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized) return;
        await _schemaGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            Directory.CreateDirectory(paths.Root);
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, """
                CREATE TABLE IF NOT EXISTS traces(id INTEGER PRIMARY KEY AUTOINCREMENT,session_id TEXT NOT NULL DEFAULT 'legacy',wall_time REAL NOT NULL,game_date TEXT NOT NULL,kind TEXT NOT NULL,source TEXT NOT NULL,actor_uid INTEGER,target_uid INTEGER,summary TEXT NOT NULL,data TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS idx_traces_wall_time ON traces(wall_time DESC);
                CREATE TABLE IF NOT EXISTS live_snapshots(session_id TEXT PRIMARY KEY,seq INTEGER NOT NULL,game_date TEXT NOT NULL,wall_time REAL NOT NULL,payload TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS advisor_snapshots(campaign_id TEXT NOT NULL,session_id TEXT NOT NULL,seq INTEGER NOT NULL,ordinal INTEGER NOT NULL,game_date TEXT NOT NULL,wall_time REAL NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(campaign_id,session_id,seq));
                CREATE INDEX IF NOT EXISTS idx_advisor_snapshots_campaign_date ON advisor_snapshots(campaign_id,ordinal DESC);
                CREATE TABLE IF NOT EXISTS advisor_events(id INTEGER PRIMARY KEY AUTOINCREMENT,campaign_id TEXT NOT NULL,session_id TEXT NOT NULL,uid INTEGER,target_uid INTEGER,ordinal INTEGER NOT NULL,game_date TEXT NOT NULL,event_type TEXT NOT NULL,payload TEXT NOT NULL,dedupe_key TEXT,UNIQUE(campaign_id,dedupe_key));
                CREATE INDEX IF NOT EXISTS idx_advisor_events_campaign_date ON advisor_events(campaign_id,ordinal DESC);
                CREATE TABLE IF NOT EXISTS telemetry_frames(campaign_id TEXT NOT NULL,session_id TEXT NOT NULL,seq INTEGER NOT NULL,ordinal INTEGER NOT NULL,game_date TEXT NOT NULL,kind TEXT NOT NULL,record_count INTEGER NOT NULL,wall_time REAL NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(campaign_id,session_id,seq));
                CREATE INDEX IF NOT EXISTS idx_telemetry_frames_campaign_date ON telemetry_frames(campaign_id,ordinal,seq);
                CREATE TABLE IF NOT EXISTS telemetry_records(campaign_id TEXT NOT NULL,session_id TEXT NOT NULL,seq INTEGER NOT NULL,game_date TEXT NOT NULL,record_type TEXT NOT NULL,fields TEXT NOT NULL,wall_time REAL NOT NULL,PRIMARY KEY(campaign_id,session_id,seq,record_type,fields));
                CREATE INDEX IF NOT EXISTS idx_telemetry_records_campaign_type ON telemetry_records(campaign_id,record_type,seq DESC);
                CREATE INDEX IF NOT EXISTS idx_telemetry_records_campaign_seq ON telemetry_records(campaign_id,seq DESC,wall_time DESC);
                """, cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally { _schemaGate.Release(); }
    }

    public async Task<bool> HasLiveSnapshotAtOrAfterAsync(string sessionId, int sequence, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Create(connection, "SELECT seq FROM live_snapshots WHERE session_id=$session", ("$session", sessionId));
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long current && current >= sequence;
    }

    public async Task SaveLiveSnapshotAsync(string sessionId, int sequence, string gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "INSERT INTO live_snapshots(session_id,seq,game_date,wall_time,payload) VALUES($session,$seq,$date,$now,$payload) ON CONFLICT(session_id) DO UPDATE SET seq=excluded.seq,game_date=excluded.game_date,wall_time=excluded.wall_time,payload=excluded.payload", cancellationToken, ("$session", sessionId), ("$seq", sequence), ("$date", gameDate), ("$now", Now()), ("$payload", Serialize(payload))).ConfigureAwait(false);
    }

    public async Task SaveAdvisorSnapshotAsync(string campaignId, string sessionId, int sequence, GameDate gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "INSERT OR IGNORE INTO advisor_snapshots(campaign_id,session_id,seq,ordinal,game_date,wall_time,payload) VALUES($campaign,$session,$seq,$ordinal,$date,$now,$payload)", cancellationToken, ("$campaign", campaignId), ("$session", sessionId), ("$seq", sequence), ("$ordinal", gameDate.Ordinal), ("$date", gameDate.ToString()), ("$now", Now()), ("$payload", Serialize(payload))).ConfigureAwait(false);
        await PruneCampaignRowsAsync(connection, "advisor_snapshots", "ordinal DESC, session_id DESC, seq DESC", campaignId, AdvisorSnapshotLimitPerCampaign, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StoredSnapshot>> GetAdvisorSnapshotsAsync(string campaignId, int sinceOrdinal, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Create(connection, "SELECT session_id,seq,ordinal,game_date,payload FROM advisor_snapshots WHERE campaign_id=$campaign AND ordinal >= $since ORDER BY ordinal,session_id,seq LIMIT $limit", ("$campaign", campaignId), ("$since", sinceOrdinal), ("$limit", Math.Max(1, limit)));
        var rows = new List<StoredSnapshot>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) rows.Add(new StoredSnapshot(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), Deserialize(reader.GetString(4))));
        return rows;
    }

    public async Task<IReadOnlyList<StoredSnapshot>> GetLatestAdvisorSnapshotsAsync(string campaignId, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Create(connection, "SELECT session_id,seq,ordinal,game_date,payload FROM advisor_snapshots WHERE campaign_id=$campaign ORDER BY ordinal DESC,session_id DESC,seq DESC LIMIT $limit", ("$campaign", campaignId), ("$limit", Math.Max(1, limit)));
        var rows = new List<StoredSnapshot>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) rows.Add(new StoredSnapshot(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), Deserialize(reader.GetString(4))));
        rows.Reverse();
        return rows;
    }

    public async Task AddAdvisorEventAsync(string campaignId, string sessionId, int? uid, int? targetUid, GameDate gameDate, string eventType, IReadOnlyDictionary<string, object?> payload, string dedupeKey, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "INSERT OR IGNORE INTO advisor_events(campaign_id,session_id,uid,target_uid,ordinal,game_date,event_type,payload,dedupe_key) VALUES($campaign,$session,$uid,$target,$ordinal,$date,$type,$payload,$dedupe)", cancellationToken, ("$campaign", campaignId), ("$session", sessionId), ("$uid", uid), ("$target", targetUid), ("$ordinal", gameDate.Ordinal), ("$date", gameDate.ToString()), ("$type", eventType), ("$payload", Serialize(payload)), ("$dedupe", dedupeKey)).ConfigureAwait(false);
        await PruneCampaignRowsAsync(connection, "advisor_events", "ordinal DESC, id DESC", campaignId, AdvisorEventLimitPerCampaign, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveTelemetryFrameAsync(string campaignId, string sessionId, int sequence, GameDate gameDate, string kind, int recordCount, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "INSERT OR IGNORE INTO telemetry_frames(campaign_id,session_id,seq,ordinal,game_date,kind,record_count,wall_time,payload) VALUES($campaign,$session,$seq,$ordinal,$date,$kind,$count,$now,$payload)", cancellationToken, ("$campaign", campaignId), ("$session", sessionId), ("$seq", sequence), ("$ordinal", gameDate.Ordinal), ("$date", gameDate.ToString()), ("$kind", kind), ("$count", recordCount), ("$now", Now()), ("$payload", Serialize(payload))).ConfigureAwait(false);
        await PruneCampaignRowsAsync(connection, "telemetry_frames", "ordinal DESC, seq DESC", campaignId, TelemetryFrameLimitPerCampaign, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveTelemetryRecordsAsync(string campaignId, IReadOnlyList<TelemetryRecord> records, CancellationToken cancellationToken)
    {
        if (records.Count == 0) return;
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO telemetry_records(campaign_id,session_id,seq,game_date,record_type,fields,wall_time) VALUES($campaign,$session,$seq,$date,$type,$fields,$now)";
        var campaign = command.Parameters.Add("$campaign", SqliteType.Text);
        var session = command.Parameters.Add("$session", SqliteType.Text);
        var sequence = command.Parameters.Add("$seq", SqliteType.Integer);
        var gameDate = command.Parameters.Add("$date", SqliteType.Text);
        var recordType = command.Parameters.Add("$type", SqliteType.Text);
        var fields = command.Parameters.Add("$fields", SqliteType.Text);
        var wallTime = command.Parameters.Add("$now", SqliteType.Real);
        var wroteRecords = false;
        foreach (var record in records)
        {
            if (string.IsNullOrWhiteSpace(record.SessionId) || record.Sequence < 0) continue;
            campaign.Value = campaignId;
            session.Value = record.SessionId;
            sequence.Value = record.Sequence;
            gameDate.Value = record.GameDate;
            recordType.Value = record.RecordType;
            fields.Value = Serialize(record.Fields);
            wallTime.Value = Now();
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            wroteRecords = true;
        }
        transaction.Commit();
        if (wroteRecords)
            await PruneCampaignRowsAsync(connection, "telemetry_records", "seq DESC, wall_time DESC", campaignId, TelemetryRecordLimitPerCampaign, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StoredTelemetryFrame>> GetTelemetryFramesAsync(string campaignId, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Create(connection, "SELECT session_id,seq,ordinal,game_date,kind,record_count,wall_time,payload FROM telemetry_frames WHERE campaign_id=$campaign ORDER BY ordinal DESC,seq DESC LIMIT $limit", ("$campaign", campaignId), ("$limit", Math.Clamp(limit, 1, 10000)));
        var rows = new List<StoredTelemetryFrame>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) rows.Add(new StoredTelemetryFrame(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5), FromSeconds(reader.GetDouble(6)), Deserialize(reader.GetString(7))));
        rows.Reverse();
        return rows;
    }

    public async Task<IReadOnlyList<StoredTelemetryRecord>> GetTelemetryRecordsAsync(string campaignId, string? recordType, string? search, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        var type = recordType?.Trim();
        var term = search?.Trim();
        var sql = "SELECT record_type,session_id,seq,game_date,fields,wall_time FROM telemetry_records WHERE campaign_id=$campaign" +
            (string.IsNullOrWhiteSpace(type) ? "" : " AND record_type=$type") +
            (string.IsNullOrWhiteSpace(term) ? "" : " AND fields LIKE $search") +
            " ORDER BY seq DESC,wall_time DESC LIMIT $limit";
        await using var command = Create(connection, sql, ("$campaign", campaignId), ("$type", type), ("$search", $"%{term}%"), ("$limit", Math.Clamp(limit, 1, 2000)));
        var rows = new List<StoredTelemetryRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) rows.Add(new StoredTelemetryRecord(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4), Json) ?? new Dictionary<string, string>(), FromSeconds(reader.GetDouble(5))));
        return rows;
    }

    public async Task<long> AddTraceAsync(AuditTraceDraft trace, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "INSERT INTO traces(session_id,wall_time,game_date,kind,source,summary,data) VALUES($session,$time,$date,$kind,$source,$summary,$data)", cancellationToken, ("$session", trace.SessionId), ("$time", trace.WallTime.ToUnixTimeMilliseconds() / 1000d), ("$date", trace.GameDate), ("$kind", trace.Kind), ("$source", trace.Source), ("$summary", trace.Summary[..Math.Min(1000, trace.Summary.Length)]), ("$data", Serialize(trace.Data))).ConfigureAwait(false);
        var id = (long)(await Create(connection, "SELECT last_insert_rowid()").ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        await ExecuteAsync(connection, "DELETE FROM traces WHERE id NOT IN (SELECT id FROM traces ORDER BY id DESC LIMIT $limit)", cancellationToken, ("$limit", AuditLimit)).ConfigureAwait(false);
        return id;
    }

    public async Task<IReadOnlyList<AuditTrace>> GetRecentTracesAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Create(connection, "SELECT id,session_id,wall_time,game_date,kind,source,summary,data FROM traces ORDER BY id DESC LIMIT $limit", ("$limit", Math.Max(1, limit)));
        var traces = new List<AuditTrace>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) traces.Add(new AuditTrace(reader.GetInt64(0), reader.GetString(1), DateTimeOffset.FromUnixTimeMilliseconds((long)(reader.GetDouble(2) * 1000)), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), Deserialize(reader.GetString(7))));
        return traces;
    }

    public async Task<int> ClearTracesAsync(CancellationToken cancellationToken) => await DeleteAsync("DELETE FROM traces", cancellationToken).ConfigureAwait(false);

    public async Task CleanupLegacyAiDataAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, """
            DROP TABLE IF EXISTS advisor_messages;
            DROP TABLE IF EXISTS advisor_test_runs;
            DELETE FROM traces
            WHERE source = 'advisor'
               OR kind IN ('advisor_request','advisor_reply','model','model_error');
            """, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StoredAdvisorEvent>> GetAdvisorEventsAsync(string campaignId, int sinceOrdinal, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Create(connection, "SELECT game_date,event_type,uid,target_uid,payload FROM advisor_events WHERE campaign_id=$campaign AND ordinal >= $since ORDER BY ordinal DESC,id DESC LIMIT $limit", ("$campaign", campaignId), ("$since", sinceOrdinal), ("$limit", Math.Max(1, limit)));
        var events = new List<StoredAdvisorEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) events.Add(new StoredAdvisorEvent(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetInt32(3), Deserialize(reader.GetString(4))));
        return events;
    }

    private async Task<int> DeleteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadyAsync(cancellationToken).ConfigureAwait(false);
        return await ExecuteAsync(connection, sql, cancellationToken).ConfigureAwait(false);
    }
    private async Task<SqliteConnection> OpenReadyAsync(CancellationToken cancellationToken) { await InitializeAsync(cancellationToken).ConfigureAwait(false); return await OpenAsync(cancellationToken).ConfigureAwait(false); }
    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken) { var connection = new SqliteConnection(_connectionString); await connection.OpenAsync(cancellationToken).ConfigureAwait(false); return connection; }
    private static async Task PruneCampaignRowsAsync(SqliteConnection connection, string table, string orderBy, string campaignId, int limit, CancellationToken cancellationToken)
    {
        var sql = $"DELETE FROM {table} WHERE campaign_id=$campaign AND rowid NOT IN (SELECT rowid FROM {table} WHERE campaign_id=$campaign ORDER BY {orderBy} LIMIT $limit)";
        await ExecuteAsync(connection, sql, cancellationToken, ("$campaign", campaignId), ("$limit", limit)).ConfigureAwait(false);
    }
    private static async Task<int> ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters) { await using var command = Create(connection, sql, parameters); return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
    private static SqliteCommand Create(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters) { var command = connection.CreateCommand(); command.CommandText = sql; foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value); return command; }
    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
    private static Dictionary<string, object?> Deserialize(string value) => JsonSerializer.Deserialize<Dictionary<string, object?>>(value, Json) ?? new Dictionary<string, object?>();
    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
    private static DateTimeOffset FromSeconds(double seconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
    public void Dispose() => _schemaGate.Dispose();
}
