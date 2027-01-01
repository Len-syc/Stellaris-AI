using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Core.Protocol;
using StellarisAIBridge.Core.Services;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.Infrastructure.Services;

public sealed partial class BridgeService(
    IBridgeSettingsStore settings,
    ILiveLogMonitor monitor,
    IGameStateRepository gameStates,
    IAuditRepository audit,
    ISaveProfileService saveProfiles,
    RuntimePaths paths,
    ILogger<BridgeService> logger) : IBridgeService, IDisposable
{
    private const long AuditFileLimitBytes = 20L * 1024 * 1024;
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private GameState? _state;
    private string _status = "正在启动实时情报监控";
    private bool _liveProtocolSeen;
    private bool _legacyProtocolSeen;
    private string _protocolError = "";
    private string? _awaitingProfileId;
    private string? _requiredNewSessionId;
    private PendingPoll? _pendingPoll;
    private string? _latestObservedSessionId;
    private bool _running;

    public event EventHandler<GameState>? StateUpdated;
    public event EventHandler<AuditTrace>? AuditTraceAdded;

    internal void SetRunning(bool value) => _running = value;

    public async Task<bool> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        await _pollGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_pendingPoll is null)
            {
                var polled = await monitor.PollAsync(cancellationToken).ConfigureAwait(false);
                _pendingPoll = new PendingPoll(polled, saveProfiles.ActiveProfile?.Id ?? "");
            }

            var committed = await CommitPollCoreAsync(
                _pendingPoll.Poll,
                _pendingPoll.ProfileIdAtReceipt,
                cancellationToken).ConfigureAwait(false);
            _pendingPoll = null;
            return committed;
        }
        catch
        {
            SetStatus("实时快照持久化失败；将在下次轮询重试。");
            throw;
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private async Task<bool> CommitPollCoreAsync(
        LivePollResult polled,
        string profileIdAtReceipt,
        CancellationToken cancellationToken)
    {
        _liveProtocolSeen = polled.ProtocolSeen;
        _legacyProtocolSeen = polled.LegacySeen;
        _protocolError = polled.ProtocolError;

        foreach (var discarded in polled.SafeDiscarded.TakeLast(10))
        {
            await TracePollAsync(
                "protocol",
                "live_log",
                "已丢弃不完整实时记录",
                new Dictionary<string, object?> { ["reason"] = discarded },
                null,
                cancellationToken).ConfigureAwait(false);
        }

        if (polled.States.Count == 0)
        {
            var state = await CurrentStateAsync().ConfigureAwait(false);
            if (state is not null && polled.SafeRecords.Count > 0)
                await gameStates.SaveTelemetryRecordsAsync(state.ContextId, polled.SafeRecords, cancellationToken).ConfigureAwait(false);
            SetStatus(_protocolError.Length > 0
                ? "Mod 实时日志字段展开失败；请更新 Mod 后重新进入当前游戏"
                : state is null ? "等待本局第一份 SAIB2 完整实时快照" : _status);
            return false;
        }

        var newest = polled.States[^1] with { ProfileId = profileIdAtReceipt };
        if (!await SetStateAsync(newest, publish: false).ConfigureAwait(false))
        {
            SetStatus("存档已切换；等待新存档写入完整 SAIB2 快照");
            return false;
        }

        newest = await CurrentStateAsync().ConfigureAwait(false) ?? newest;
        if (!string.IsNullOrWhiteSpace(profileIdAtReceipt)
            && !string.Equals(newest.ProfileId, profileIdAtReceipt, StringComparison.OrdinalIgnoreCase))
            return false;

        if (_pendingPoll is not null
            || !await gameStates.HasLiveSnapshotAtOrAfterAsync(newest.SessionId, newest.SnapshotSeq, cancellationToken).ConfigureAwait(false))
        {
            var payload = SnapshotProjector.Project(newest);
            await gameStates.SaveLiveSnapshotAsync(newest.SessionId, newest.SnapshotSeq, newest.Date.ToString(), payload, cancellationToken).ConfigureAwait(false);
            await gameStates.SaveTelemetryFrameAsync(
                newest.ContextId,
                newest.SessionId,
                newest.SnapshotSeq,
                newest.Date,
                newest.SnapshotKind,
                newest.SafeTelemetryRecords.Count,
                TelemetryPayload(newest),
                cancellationToken).ConfigureAwait(false);
            await gameStates.SaveTelemetryRecordsAsync(newest.ContextId, polled.SafeRecords, cancellationToken).ConfigureAwait(false);

            if (string.Equals(newest.SnapshotKind, "full", StringComparison.OrdinalIgnoreCase))
            {
                // The table name is retained for Dashboard compatibility; the data is a neutral snapshot projection.
                await gameStates.SaveAdvisorSnapshotAsync(newest.ContextId, newest.SessionId, newest.SnapshotSeq, newest.Date, payload, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(newest.ProfileId))
                    await saveProfiles.StoreSnapshotAsync(newest.ProfileId, newest.SessionId, newest.SnapshotSeq, newest.Date.ToString(), payload, cancellationToken).ConfigureAwait(false);
            }

            await TracePollAsync(
                "live_snapshot",
                "live_log",
                "实时快照已提交",
                new Dictionary<string, object?>
                {
                    ["campaign_id"] = newest.CampaignId,
                    ["session_id"] = newest.SessionId,
                    ["seq"] = newest.SnapshotSeq,
                    ["kind"] = newest.SnapshotKind,
                    ["countries"] = newest.CountriesById.Count,
                    ["planets"] = newest.SafeAdvisorPlanets.Count,
                    ["fleets"] = newest.SafeAdvisorFleets.Count,
                    ["research"] = newest.SafeAdvisorResearch.Count
                },
                newest,
                cancellationToken).ConfigureAwait(false);
        }

        foreach (var eventRecord in polled.Events.Where(record => record.GetValueOrDefault("_record_type") == "EVENT"))
        {
            try { await PersistEventAsync(newest, eventRecord, cancellationToken).ConfigureAwait(false); }
            catch (FormatException exception)
            {
                await TracePollAsync(
                    "protocol",
                    "live_log",
                    "已丢弃日期无效的实时事件",
                    new Dictionary<string, object?> { ["reason"] = exception.Message },
                    newest,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        StateUpdated?.Invoke(this, newest);
        SetStatus("已接收实时战略快照");
        return true;
    }

    public async Task PrepareForProfileSwitchAsync(string nextProfileId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(nextProfileId))
            throw new ArgumentException("Target profile cannot be empty.", nameof(nextProfileId));

        await _pollGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _awaitingProfileId = nextProfileId;
                _requiredNewSessionId = _state?.SessionId ?? _latestObservedSessionId;
                _state = null;
                _pendingPoll = null;
            }
            finally { _stateGate.Release(); }
            SetStatus("存档已切换；等待新存档写入完整 SAIB2 快照");
        }
        finally { _pollGate.Release(); }
    }

    public async Task CaptureCurrentSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var activeProfile = saveProfiles.ActiveProfile
            ?? throw new InvalidOperationException("请先在存档管理器中选择一个存档。");

        await PollOnceAsync(cancellationToken).ConfigureAwait(false);
        var state = await CurrentStateAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException("尚未收到完整的 SAIB2 实时快照，请进入游戏后稍候再试。");
        if (!string.Equals(state.SnapshotKind, "full", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前仅有增量游戏状态，请等待下一份完整 SAIB2 快照后重试。");

        var payload = SnapshotProjector.Project(state);
        await saveProfiles.StoreSnapshotAsync(
            activeProfile.Id,
            state.SessionId,
            state.SnapshotSeq,
            state.Date.ToString(),
            payload,
            cancellationToken).ConfigureAwait(false);
        await TraceAsync(
            "snapshot_capture",
            "manual",
            "已将当前完整快照归档到活动存档",
            new Dictionary<string, object?>
            {
                ["profile_id"] = activeProfile.Id,
                ["campaign_id"] = state.CampaignId,
                ["session_id"] = state.SessionId,
                ["seq"] = state.SnapshotSeq
            },
            state,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TelemetrySnapshotComparison?> GetLatestTelemetryComparisonAsync(CancellationToken cancellationToken = default)
    {
        var state = await CurrentStateAsync().ConfigureAwait(false);
        if (state is null || string.IsNullOrWhiteSpace(state.ContextId)) return null;
        var snapshots = await gameStates.GetLatestAdvisorSnapshotsAsync(state.ContextId, 2, cancellationToken).ConfigureAwait(false);
        if (snapshots.Count < 2) return null;
        var previous = snapshots[^2];
        var current = snapshots[^1];
        var oldFacts = SnapshotFacts(previous.Payload);
        var newFacts = SnapshotFacts(current.Payload);
        var deltas = newFacts.Resources
            .Select(item => new TelemetryMetricDelta(
                item.Key,
                item.Key,
                item.Value,
                item.Value - oldFacts.Resources.GetValueOrDefault(item.Key)))
            .ToArray();
        return new TelemetrySnapshotComparison(
            current.GameDate,
            previous.GameDate,
            deltas,
            newFacts.CountryCount - oldFacts.CountryCount,
            newFacts.PlanetCount - oldFacts.PlanetCount,
            newFacts.FleetCount - oldFacts.FleetCount,
            newFacts.ResearchCount - oldFacts.ResearchCount);
    }

    public async Task<IReadOnlyList<StoredTelemetryFrame>> GetTelemetryHistoryAsync(
        int limit = 2000,
        CancellationToken cancellationToken = default)
    {
        var state = await CurrentStateAsync().ConfigureAwait(false);
        return state is null
            ? []
            : await gameStates.GetTelemetryFramesAsync(state.ContextId, limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StoredTelemetryRecord>> GetTelemetryRecordsAsync(
        string? recordType = null,
        string? search = null,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        var state = await CurrentStateAsync().ConfigureAwait(false);
        return state is null
            ? []
            : await gameStates.GetTelemetryRecordsAsync(state.ContextId, recordType, search, limit, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<AuditTrace>> GetRecentTracesAsync(
        int limit,
        CancellationToken cancellationToken = default) =>
        audit.GetRecentTracesAsync(limit, cancellationToken);

    public async Task<BridgeStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = await CurrentStateAsync().ConfigureAwait(false);
        return new BridgeStatus(
            _status,
            _running,
            state?.Date.ToString() ?? "",
            state?.CampaignId ?? "",
            state?.SnapshotSeq ?? 0,
            state?.SnapshotKind ?? "",
            state?.SnapshotWallTime is null ? null : Math.Max(0, (DateTimeOffset.UtcNow - state.SnapshotWallTime.Value).TotalSeconds),
            state?.CountriesById.Count ?? 0,
            0,
            settings.Current.Enabled,
            _liveProtocolSeen,
            _legacyProtocolSeen,
            _protocolError,
            state?.SafeAdvisorPlanets.Count ?? 0,
            state?.SafeAdvisorFleets.Count ?? 0,
            state?.SafeAdvisorResearch.Count ?? 0,
            state?.SessionId ?? "");
    }

    public async Task<AuditClearResult> ClearAuditAsync(CancellationToken cancellationToken = default)
    {
        var traces = await audit.ClearTracesAsync(cancellationToken).ConfigureAwait(false);
        var files = new List<string>();
        await _fileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var path in new[] { paths.AuditPath, paths.AuditPath + ".1" })
            {
                if (!File.Exists(path)) continue;
                File.Delete(path);
                files.Add(path);
            }
        }
        finally { _fileGate.Release(); }
        return new AuditClearResult(traces, files);
    }

    private async Task PersistEventAsync(
        GameState state,
        IReadOnlyDictionary<string, string> eventRecord,
        CancellationToken token)
    {
        if (!string.Equals(eventRecord.GetValueOrDefault("session"), state.SessionId, StringComparison.Ordinal)) return;
        var date = GameDate.Parse(eventRecord.GetValueOrDefault("date") ?? state.Date.ToString());
        int? Parse(string name) => int.TryParse(eventRecord.GetValueOrDefault(name), out var value) ? value : null;
        var payload = eventRecord
            .Where(pair => pair.Key is not ("_record_type" or "_record_index" or "session" or "seq" or "date" or "actor" or "target" or "type"))
            .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
        var dedupe = $"{eventRecord.GetValueOrDefault("session")}:{eventRecord.GetValueOrDefault("seq")}:{eventRecord.GetValueOrDefault("_record_index")}";
        await gameStates.AddAdvisorEventAsync(
            state.ContextId,
            state.SessionId,
            Parse("actor"),
            Parse("target"),
            date,
            eventRecord.GetValueOrDefault("type") ?? "unknown",
            payload,
            dedupe,
            token).ConfigureAwait(false);
    }

    private async Task<GameState?> CurrentStateAsync()
    {
        GameState? state;
        await _stateGate.WaitAsync().ConfigureAwait(false);
        try { state = _state; }
        finally { _stateGate.Release(); }
        if (state is null || saveProfiles.ActiveProfile is not { Id: { Length: > 0 } profileId }) return null;
        return string.Equals(state.ProfileId, profileId, StringComparison.OrdinalIgnoreCase) ? state : null;
    }

    private async Task<bool> SetStateAsync(GameState state, bool publish = true)
    {
        await _stateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(_awaitingProfileId))
            {
                if (!string.Equals(_awaitingProfileId, state.ProfileId, StringComparison.OrdinalIgnoreCase)) return false;
                if (!string.Equals(state.SnapshotKind, "full", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_requiredNewSessionId, state.SessionId, StringComparison.Ordinal)) return false;
                _awaitingProfileId = null;
                _requiredNewSessionId = null;
            }
            _state = state;
            _latestObservedSessionId = state.SessionId;
        }
        finally { _stateGate.Release(); }
        if (publish) StateUpdated?.Invoke(this, state);
        return true;
    }

    private async Task TraceAsync(
        string kind,
        string source,
        string summary,
        IReadOnlyDictionary<string, object?> data,
        GameState? state,
        CancellationToken token)
    {
        var clean = new Dictionary<string, object?>(Redact(data));
        if (state?.CampaignId is { Length: > 0 } campaignId) clean["campaign_id"] = campaignId;
        if (state?.ContextId is { Length: > 0 } contextId) clean["context_id"] = contextId;
        var draft = new AuditTraceDraft(
            state?.SessionId ?? "legacy",
            DateTimeOffset.UtcNow,
            state?.Date.ToString() ?? "",
            kind,
            source,
            summary,
            clean);
        var id = await audit.AddTraceAsync(draft, token).ConfigureAwait(false);
        var trace = new AuditTrace(id, draft.SessionId, draft.WallTime, draft.GameDate, kind, source, summary, clean);
        await AppendAuditLineAsync(paths.AuditPath, JsonSerializer.Serialize(trace), token).ConfigureAwait(false);
        AuditTraceAdded?.Invoke(this, trace);
    }

    private async Task TracePollAsync(
        string kind,
        string source,
        string summary,
        IReadOnlyDictionary<string, object?> data,
        GameState? state,
        CancellationToken token)
    {
        try { await TraceAsync(kind, source, summary, data, state, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) { LogPollAuditFailure(logger, exception, kind); }
    }

    private async Task AppendAuditLineAsync(string path, string line, CancellationToken cancellationToken)
    {
        await _fileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length >= AuditFileLimitBytes)
                File.Move(path, path + ".1", true);
            await File.AppendAllTextAsync(path, line + Environment.NewLine, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogAuditFileFailure(logger, exception, path);
        }
        finally { _fileGate.Release(); }
    }

    private void SetStatus(string value)
    {
        // All callers hold _pollGate, so status changes and their logs stay ordered.
        if (string.Equals(_status, value, StringComparison.Ordinal))
            return;

        _status = value;
        LogStatus(logger, value);
    }

    private static Dictionary<string, object?> TelemetryPayload(GameState state)
    {
        var player = state.Player;
        return new Dictionary<string, object?>
        {
            ["country_count"] = state.CountriesById.Count,
            ["planet_count"] = state.SafeAdvisorPlanets.Count,
            ["fleet_count"] = state.SafeAdvisorFleets.Count,
            ["ship_count"] = state.SafeAdvisorFleets.Values.Sum(fleet => fleet.Ships),
            ["fleet_power"] = state.SafeAdvisorFleets.Values.Sum(fleet => fleet.Power),
            ["research_count"] = state.SafeAdvisorResearch.Count,
            ["research_monthly"] = state.SafeAdvisorResearch.Values.Sum(research => research.Monthly),
            ["resources"] = player?.SafeResources ?? new Dictionary<string, double>(),
            ["income"] = player?.SafeMonthlyIncome ?? new Dictionary<string, double>(),
            ["record_types"] = state.SafeTelemetryRecords.GroupBy(record => record.RecordType).ToDictionary(group => group.Key, group => group.Count()),
            ["parse_info"] = state.SafeParseInfo
        };
    }

    private static SnapshotFactSet SnapshotFacts(IReadOnlyDictionary<string, object?> payload)
    {
        var resources = Object(payload.GetValueOrDefault("economy")).GetValueOrDefault("resources");
        return new SnapshotFactSet(
            Numbers(resources),
            (int)Number(payload.GetValueOrDefault("country_count")),
            Count(payload.GetValueOrDefault("planets")),
            Count(payload.GetValueOrDefault("fleets")),
            Count(payload.GetValueOrDefault("research")));
    }

    private static Dictionary<string, double> Numbers(object? value)
    {
        if (value is IReadOnlyDictionary<string, object?> dictionary)
            return dictionary.ToDictionary(item => item.Key, item => Number(item.Value));
        if (value is JsonElement { ValueKind: JsonValueKind.Object } element)
            return element.EnumerateObject().ToDictionary(item => item.Name, item => Number(item.Value));
        return new Dictionary<string, double>();
    }

    private static IReadOnlyDictionary<string, object?> Object(object? value)
    {
        if (value is IReadOnlyDictionary<string, object?> dictionary) return dictionary;
        if (value is JsonElement { ValueKind: JsonValueKind.Object } element)
            return element.EnumerateObject().ToDictionary(item => item.Name, item => (object?)item.Value);
        return new Dictionary<string, object?>();
    }

    private static int Count(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Array } element => element.GetArrayLength(),
        JsonElement { ValueKind: JsonValueKind.Object } element => element.EnumerateObject().Count(),
        System.Collections.ICollection collection => collection.Count,
        _ => 0
    };

    private static double Number(object? value) => value switch
    {
        double number => number,
        float number => number,
        int number => number,
        long number => number,
        decimal number => (double)number,
        JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out var number) => number,
        _ => 0
    };

    private static Dictionary<string, object?> Redact(IReadOnlyDictionary<string, object?> source) =>
        source.ToDictionary(pair => pair.Key, pair => Sensitive(pair.Key) ? "[redacted]" : RedactValue(pair.Value));

    private static object? RedactValue(object? value) => value switch
    {
        IReadOnlyDictionary<string, object?> dictionary => Redact(dictionary),
        IDictionary<string, object?> dictionary => Redact(new Dictionary<string, object?>(dictionary)),
        JsonElement { ValueKind: JsonValueKind.Object } element => Redact(element.EnumerateObject().ToDictionary(item => item.Name, item => (object?)item.Value)),
        JsonElement { ValueKind: JsonValueKind.Array } element => element.EnumerateArray().Select(item => RedactValue(item)).ToArray(),
        IEnumerable<object?> list => list.Select(RedactValue).ToArray(),
        _ => value
    };

    private static bool Sensitive(string key) =>
        key.Contains("key", StringComparison.OrdinalIgnoreCase)
        || key.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || key.Contains("password", StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(LogLevel.Information, "{Status}")]
    private static partial void LogStatus(ILogger logger, string status);

    [LoggerMessage(LogLevel.Warning, "Audit file {Path} could not be updated; continuing without the JSONL copy.")]
    private static partial void LogAuditFileFailure(ILogger logger, Exception exception, string path);

    [LoggerMessage(LogLevel.Warning, "Audit trace for live poll ({Kind}) could not be persisted; the snapshot remains committed.")]
    private static partial void LogPollAuditFailure(ILogger logger, Exception exception, string kind);

    public void Dispose()
    {
        _pollGate.Dispose();
        _stateGate.Dispose();
        _fileGate.Dispose();
    }

    private sealed record SnapshotFactSet(
        IReadOnlyDictionary<string, double> Resources,
        int CountryCount,
        int PlanetCount,
        int FleetCount,
        int ResearchCount);

    private sealed record PendingPoll(LivePollResult Poll, string ProfileIdAtReceipt);
}

public sealed partial class BridgeHostedService(
    BridgeService bridge,
    IBridgeSettingsStore settings,
    ILogger<BridgeHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bridge.SetRunning(true);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(settings.Current.SnapshotPollSeconds), stoppingToken).ConfigureAwait(false);
                try { await bridge.PollOnceAsync(stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception) { LogPollFailure(logger, exception); }
            }
        }
        finally { bridge.SetRunning(false); }
    }

    [LoggerMessage(LogLevel.Error, "Live log monitor failed; retrying next interval.")]
    private static partial void LogPollFailure(ILogger logger, Exception exception);
}
