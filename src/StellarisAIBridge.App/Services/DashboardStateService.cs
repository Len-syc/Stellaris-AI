using System.Globalization;
using System.Text.Json;
using StellarisAIBridge.App.Models;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.App.Services;

/// <summary>
/// Owns the dashboard's read model. It only projects facts already supplied by the bridge and
/// save-profile services; the web page receives immutable JSON-ready snapshots from this service.
/// </summary>
public sealed class DashboardStateService : IDisposable
{
    private static readonly Dictionary<string, string> ResourceNames = new(StringComparer.Ordinal)
    {
        ["energy"] = "能源币", ["minerals"] = "矿物", ["food"] = "食物", ["consumer_goods"] = "消费品", ["alloys"] = "合金", ["unity"] = "凝聚力",
        ["volatile_motes"] = "易爆微粒", ["exotic_gases"] = "异星天然气", ["rare_crystals"] = "稀有水晶", ["sr_living_metal"] = "活体金属",
        ["sr_zro"] = "泽洛", ["sr_dark_matter"] = "暗物质", ["nanites"] = "纳米机器人", ["advanced_logic"] = "先进逻辑"
    };

    private readonly IBridgeService _bridge;
    private readonly ISaveProfileService _profiles;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private GameState? _state;
    private string[] _visibleResourceKeys = [];
    private string _supplyMode = "全部链路";
    private bool _bottlenecksOnly;
    private long _revision;
    private DashboardState _current = DashboardState.Waiting("等待当前战役的 SAIB2 完整快照");
    private bool _disposed;

    public DashboardStateService(IBridgeService bridge, ISaveProfileService profiles)
    {
        _bridge = bridge;
        _profiles = profiles;
        _bridge.StateUpdated += OnStateUpdated;
        _profiles.DashboardSnapshotUpdated += OnDashboardSnapshotUpdated;
        _profiles.ActiveProfileChanged += OnActiveProfileChanged;
    }

    public event EventHandler<DashboardState>? StateChanged;

    public DashboardState Current => _current;

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _bridge.PollOnceAsync(cancellationToken).ConfigureAwait(false);
        await RebuildAsync(null, cancellationToken).ConfigureAwait(false);
    }

    public Task SetSupplyFilterAsync(string? supplyMode, bool bottlenecksOnly, CancellationToken cancellationToken = default)
    {
        _supplyMode = DashboardOptions.Default.SupplyModes.Contains(supplyMode, StringComparer.Ordinal)
            ? supplyMode!
            : DashboardOptions.Default.SupplyModes[0];
        _bottlenecksOnly = bottlenecksOnly;
        return RebuildAsync(null, cancellationToken);
    }

    public Task SetResourceVisibilityAsync(string? resourceKey, bool isVisible, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resourceKey)) return Task.CompletedTask;
        var selected = new HashSet<string>(_visibleResourceKeys, StringComparer.Ordinal);
        if (isVisible) selected.Add(resourceKey);
        else selected.Remove(resourceKey);
        _visibleResourceKeys = selected.OrderBy(key => key, StringComparer.Ordinal).ToArray();
        return RebuildAsync(null, cancellationToken);
    }

    private void OnStateUpdated(object? sender, GameState state) => _ = RebuildAfterStateUpdateAsync(state);

    private async Task RebuildAfterStateUpdateAsync(GameState state)
    {
        try { await RebuildAsync(state, CancellationToken.None).ConfigureAwait(false); }
        catch { /* The active WebView session will surface command errors; background updates stay non-fatal. */ }
    }

    private void OnDashboardSnapshotUpdated(object? sender, SaveDashboardSnapshot snapshot) => _ = RebuildAfterProfileUpdateAsync();

    private void OnActiveProfileChanged(object? sender, SaveProfile? profile)
    {
        _state = null;
        _ = RebuildAfterProfileUpdateAsync(refresh: true);
    }

    private async Task RebuildAfterProfileUpdateAsync(bool refresh = false)
    {
        try
        {
            if (refresh) await RefreshAsync().ConfigureAwait(false);
            else await RebuildAsync(null, CancellationToken.None).ConfigureAwait(false);
        }
        catch { /* The next explicit refresh can recover from transient profile or log errors. */ }
    }

    private async Task RebuildAsync(GameState? state, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        DashboardState next;
        try
        {
            if (state is not null) _state = state;
            var currentState = _state;
            if (currentState is null)
            {
                var status = await _bridge.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                var message = status.LiveProtocolSeen ? "等待 SAIB2 完整快照" : "未连接 SAIB2 本地日志";
                next = DashboardState.Waiting(message, ++_revision) with
                {
                    Context = new DashboardContext("ORBITAL / 等待帝国", message, "帝国态势", status.GameDate is { Length: > 0 } date ? date : "—", message, "尚未解析")
                };
            }
            else
            {
                var history = await _bridge.GetTelemetryHistoryAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                var profile = _profiles.ActiveProfile;
                var save = profile is null ? null : await _profiles.GetLatestDashboardSnapshotAsync(profile.Id, cancellationToken).ConfigureAwait(false);
                next = BuildState(currentState, history, save, _supplyMode, _bottlenecksOnly, _visibleResourceKeys, ++_revision);
            }
            _current = next;
        }
        finally
        {
            _gate.Release();
        }

        StateChanged?.Invoke(this, next);
    }

    internal static DashboardState BuildState(
        GameState state,
        IReadOnlyList<StoredTelemetryFrame> history,
        SaveDashboardSnapshot? save,
        string supplyMode,
        bool bottlenecksOnly,
        IReadOnlyList<string> visibleResourceKeys,
        long revision)
    {
        var fullFrames = history.Where(frame => string.Equals(frame.Kind, "full", StringComparison.OrdinalIgnoreCase)).ToArray();
        var previous = fullFrames.Length > 1 ? fullFrames[^2].Payload : null;
        var latest = fullFrames.Length > 0 ? fullFrames[^1].Payload : null;
        var dashboard = OperationsDashboardBuilder.Build(state, previous, latest, save);
        var player = state.Player;
        var nodes = dashboard.SupplyNodes
            .Where(node => IsSupplyNodeVisible(node, supplyMode, bottlenecksOnly))
            .Select(node => new DashboardSupplyNode(
                node.Id, node.Stage, node.Name, node.Metric, node.Detail, Tone(node.Severity), node.Source, node.GameDate,
                node.Severity is OperationsSeverity.Critical or OperationsSeverity.Attention or OperationsSeverity.Watch))
            .ToArray();
        var priorities = dashboard.Issues.Take(5).Select((issue, index) => new DashboardPriority(
            $"priority-{index + 1}", $"{index + 1:00}", SeverityLabel(issue.Severity), issue.Title, issue.Detail, issue.Domain, issue.Entity, issue.Timing)).ToArray();
        var liveStatus = state.SnapshotWallTime is { } observed
            ? $"{state.SnapshotKind} · {Math.Max(0, (DateTimeOffset.UtcNow - observed).TotalSeconds):F0} 秒前"
            : state.SnapshotKind;
        var saveStatus = save is null ? "未找到已确认的完整存档" : $"{save.GameDate} · {save.Colonies.Count:N0} 殖民地";
        var context = new DashboardContext(
            string.IsNullOrWhiteSpace(player?.Name) ? "ORBITAL / 未识别帝国" : $"ORBITAL / {player.Name}",
            string.IsNullOrWhiteSpace(state.CampaignId) ? "SAIB2 本地快照" : $"战役 {state.CampaignId}",
            string.IsNullOrWhiteSpace(player?.Name) ? "帝国态势" : $"{player.Name} · 帝国态势",
            state.Date.ToString(),
            liveStatus,
            saveStatus);

        return new DashboardState(
            revision,
            context,
            new DashboardOptions(supplyMode, bottlenecksOnly, DashboardOptions.Default.SupplyModes, EffectiveVisibleResources(state, visibleResourceKeys)),
            priorities,
            nodes,
            BuildResourceChart(state, fullFrames, visibleResourceKeys),
            dashboard.Agendas.Select(agenda => new DashboardAgenda(agenda.Id, agenda.Title, agenda.Stage, agenda.Support, agenda.Remaining, agenda.Impact, agenda.Position, agenda.Source, agenda.GameDate)).ToArray(),
            dashboard.Changes.Take(20).Select(change => new DashboardTimelineItem(change.Category, change.Title, change.Detail, change.Detail.StartsWith('-') ? "Risk" : "Normal")).ToArray(),
            priorities.Length == 0 && nodes.Length == 0 && fullFrames.Length == 0 ? "等待真实 SAIB2 或存档数据。" : "");
    }

    private static bool IsSupplyNodeVisible(OperationsSupplyNode node, string supplyMode, bool bottlenecksOnly)
    {
        if (bottlenecksOnly && node.Severity is not (OperationsSeverity.Critical or OperationsSeverity.Attention or OperationsSeverity.Watch)) return false;
        return supplyMode switch
        {
            "合金供给" => node.Id.StartsWith("mining:", StringComparison.Ordinal) || node.Id.StartsWith("runway:", StringComparison.Ordinal) || node.Id.StartsWith("forge:", StringComparison.Ordinal) || node.Id.StartsWith("fleet:", StringComparison.Ordinal),
            "科研链路" => node.Id.StartsWith("science:", StringComparison.Ordinal) || node.Id.StartsWith("research:", StringComparison.Ordinal),
            _ => true
        };
    }

    private static DashboardResourceChart BuildResourceChart(GameState state, StoredTelemetryFrame[] frames, IReadOnlyList<string> visibleResourceKeys)
    {
        var player = state.Player;
        var keys = player?.SafeMonthlyIncome.Keys
            .Union(player.SafeResources.Keys, StringComparer.Ordinal)
            .OrderBy(key => ResourceNames.TryGetValue(key, out var label) ? label : key, StringComparer.Ordinal)
            .Take(14)
            .ToArray() ?? [];
        var samples = keys.ToDictionary(
            key => key,
            key => frames.Select(frame => new TrendPoint(frame.GameDate, Number(Object(frame.Payload, "income").GetValueOrDefault(key)))).TakeLast(12).ToArray(),
            StringComparer.Ordinal);
        var values = samples.Values.SelectMany(points => points.Select(point => point.Value)).ToArray();
        var minimum = values.Length == 0 ? -1 : Math.Min(-1, values.Min());
        var maximum = values.Length == 0 ? 1 : Math.Max(1, values.Max());
        var previousIncome = frames.Length > 1 ? Object(frames[^2].Payload, "income") : new Dictionary<string, object?>();
        var visible = EffectiveVisibleResources(state, visibleResourceKeys);
        var series = keys.Select(key =>
        {
            var current = player?.SafeMonthlyIncome.GetValueOrDefault(key) ?? 0;
            var delta = current - Number(previousIncome.GetValueOrDefault(key));
            return new DashboardResourceSeries(
                key,
                ResourceNames.GetValueOrDefault(key, key),
                $"{current:+0.0;-0.0;0} / 月",
                $"{delta:+0.0;-0.0;0} 较上次",
                current < 0 ? "Negative" : "Positive",
                visible.Contains(key, StringComparer.Ordinal),
                ChartPoints(samples[key], minimum, maximum));
        }).ToArray();
        var labels = frames.Select(frame => frame.GameDate).TakeLast(12).ToArray();
        return new DashboardResourceChart(
            labels.Length == 0 ? "等待历史完整快照" : $"近 {labels.Length:N0} 份完整快照",
            Enumerable.Range(0, 6).Select(index => new DashboardChartLabel((maximum - ((maximum - minimum) / 5 * index)).ToString("0", CultureInfo.InvariantCulture), 18, 26 + index * 36)).ToArray(),
            labels.Select((date, index) => new DashboardChartLabel(ShortDate(date), X(index, labels.Length), 240)).ToArray(),
            series);
    }

    private static string[] EffectiveVisibleResources(GameState state, IReadOnlyList<string> visibleResourceKeys)
    {
        var player = state.Player;
        var valid = player is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : player.SafeMonthlyIncome.Keys.Union(player.SafeResources.Keys, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (visibleResourceKeys.Count == 0) return valid.OrderBy(key => key, StringComparer.Ordinal).ToArray();
        return visibleResourceKeys.Where(valid.Contains).ToArray();
    }

    private static DashboardChartPoint[] ChartPoints(IReadOnlyList<TrendPoint> points, double minimum, double maximum) => points
        .Select((point, index) => new DashboardChartPoint(X(index, points.Count), Y(point.Value, minimum, maximum))).ToArray();

    private static double X(int index, int count) => count <= 1 ? 517 : 58 + (918 * index / (count - 1d));
    private static double Y(double value, double minimum, double maximum) => 25 + ((maximum - value) / Math.Max(1, maximum - minimum) * 180);
    private static string ShortDate(string value) => value.Length >= 7 ? value[5..7] : value;
    private static string Tone(OperationsSeverity severity) => severity switch { OperationsSeverity.Critical => "Risk", OperationsSeverity.Attention or OperationsSeverity.Watch => "Watch", _ => "Normal" };
    private static string SeverityLabel(OperationsSeverity severity) => severity switch { OperationsSeverity.Critical => "紧急", OperationsSeverity.Attention => "关注", OperationsSeverity.Watch => "观察", _ => "稳定" };
    private static IReadOnlyDictionary<string, object?> Object(IReadOnlyDictionary<string, object?> source, string key) => source.GetValueOrDefault(key) switch
    {
        IReadOnlyDictionary<string, object?> dictionary => dictionary,
        JsonElement { ValueKind: JsonValueKind.Object } element => element.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value, StringComparer.Ordinal),
        _ => new Dictionary<string, object?>()
    };
    private static double Number(object? value) => value switch
    {
        double number => number, float number => number, int number => number, long number => number, decimal number => (double)number,
        JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out var number) => number,
        _ when double.TryParse(value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
        _ => 0
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bridge.StateUpdated -= OnStateUpdated;
        _profiles.DashboardSnapshotUpdated -= OnDashboardSnapshotUpdated;
        _profiles.ActiveProfileChanged -= OnActiveProfileChanged;
        _gate.Dispose();
    }

    private sealed record TrendPoint(string GameDate, double Value);
}
