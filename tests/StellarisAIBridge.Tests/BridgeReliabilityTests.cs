using Microsoft.Extensions.Logging;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Core.Protocol;
using StellarisAIBridge.Infrastructure.Configuration;
using StellarisAIBridge.Infrastructure.Logging;
using StellarisAIBridge.Infrastructure.Repository;
using StellarisAIBridge.Infrastructure.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class BridgeReliabilityTests
{
    [Fact]
    public async Task IdlePollsLogOnlyStatusTransitionsAndLogAStateAgainAfterItChangesAsync()
    {
        const string waiting = "等待本局第一份 SAIB2 完整实时快照";
        const string protocolError = "Mod 实时日志字段展开失败；请更新 Mod 后重新进入当前游戏";
        var root = TemporaryDirectory();
        var paths = new RuntimePaths(Path.Combine(root, "bridge"));
        var saves = Path.Combine(root, "saves");
        Directory.CreateDirectory(saves);

        using var settings = new BridgeSettingsStore(paths);
        await settings.LoadAsync();
        using var profiles = new SaveProfileService(paths, saves, Path.Combine(root, "archive"));
        await profiles.InitializeAsync();
        using var repository = new SqliteBridgeRepository(paths);

        var idle = new LivePollResult([], []);
        var error = new LivePollResult([], [], ProtocolError: "Simulated protocol error");
        var monitor = new SequenceMonitor(
            Enumerable.Repeat(idle, 40).Concat([error, error, idle, idle]).ToArray());

        // Use the production file logger and drain its queue before reading bridge.log.
        await using (var provider = new BridgeFileLoggerProvider(paths))
        {
            using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(provider));
            using var bridge = new BridgeService(settings, monitor, repository, repository, profiles, paths,
                loggerFactory.CreateLogger<BridgeService>());

            for (var i = 0; i < 40; i++)
                Assert.False(await bridge.PollOnceAsync());
            Assert.Equal(waiting, (await bridge.GetStatusAsync()).Status);

            Assert.False(await bridge.PollOnceAsync());
            Assert.False(await bridge.PollOnceAsync());
            Assert.Equal(protocolError, (await bridge.GetStatusAsync()).Status);

            Assert.False(await bridge.PollOnceAsync());
            Assert.False(await bridge.PollOnceAsync());
            Assert.Equal(waiting, (await bridge.GetStatusAsync()).Status);
        }

        Assert.Equal(44, monitor.PollCount);
        var lines = await File.ReadAllLinesAsync(paths.LogPath);
        var prefix = $"[Information] {typeof(BridgeService).FullName}: ";
        Assert.Collection(lines,
            line => Assert.EndsWith(prefix + waiting, line),
            line => Assert.EndsWith(prefix + protocolError, line),
            line => Assert.EndsWith(prefix + waiting, line));
    }

    [Fact]
    public async Task ProfileSwitchFenceRejectsOldProfileSnapshotUntilTheNewProfileIsActiveAsync()
    {
        var root = TemporaryDirectory();
        var paths = new RuntimePaths(Path.Combine(root, "bridge"));
        var saves = Path.Combine(root, "saves");
        await CreateEmptySaveAsync(Path.Combine(saves, "alpha", "2200.01.01.sav"));
        await CreateEmptySaveAsync(Path.Combine(saves, "beta", "2200.01.01.sav"));

        using var settings = new BridgeSettingsStore(paths);
        await settings.LoadAsync();
        using var profiles = new SaveProfileService(paths, saves, Path.Combine(root, "archive"));
        await profiles.InitializeAsync();
        await profiles.ActivateAsync("alpha");
        using var repository = new SqliteBridgeRepository(paths);
        var monitor = new SequenceMonitor(
            Poll("session-alpha", 1),
            Poll("session-alpha", 2),
            new LivePollResult([], []),
            Poll("session-alpha", 3),
            Poll("session-beta", 1));
        var logger = new StatusRecordingLogger();
        using var bridge = new BridgeService(settings, monitor, repository, repository, profiles, paths, logger);
        var updates = new List<GameState>();
        bridge.StateUpdated += (_, state) => updates.Add(state);

        Assert.True(await bridge.PollOnceAsync());
        Assert.Equal("alpha", Assert.Single(updates).ProfileId);
        Assert.True(await bridge.PollOnceAsync());
        Assert.False(await bridge.PollOnceAsync());
        Assert.Equal(2, updates.Count);

        await bridge.PrepareForProfileSwitchAsync("beta");
        Assert.False(await bridge.PollOnceAsync());
        Assert.Equal(2, updates.Count);

        await profiles.ActivateAsync("beta");
        Assert.True(await bridge.PollOnceAsync());
        Assert.Equal("beta", updates.Last().ProfileId);
        Assert.Equal("session-beta", updates.Last().SessionId);
        Assert.Equal(3, updates.Count);
        Assert.Collection(logger.Messages,
            message => Assert.Equal("已接收实时战略快照", message),
            message => Assert.Equal("存档已切换；等待新存档写入完整 SAIB2 快照", message),
            message => Assert.Equal("已接收实时战略快照", message));
    }

    [Fact]
    public async Task TelemetryRecordsArePersistedAsOneDeduplicatedBatchAsync()
    {
        using var repository = new SqliteBridgeRepository(new RuntimePaths(TemporaryDirectory()));
        var records = new[]
        {
            new TelemetryRecord("RESOURCE", "session-1", 1, "2200.01.01", new Dictionary<string, string> { ["energy"] = "10" }),
            new TelemetryRecord("RESOURCE", "session-1", 2, "2200.01.02", new Dictionary<string, string> { ["energy"] = "11" }),
            new TelemetryRecord("RESOURCE", "session-1", 1, "2200.01.01", new Dictionary<string, string> { ["energy"] = "10" })
        };

        await repository.SaveTelemetryRecordsAsync("campaign-alpha", records, default);

        var stored = await repository.GetTelemetryRecordsAsync("campaign-alpha", null, null, 10, default);
        Assert.Equal(2, stored.Count);
        Assert.Equal(2, stored[0].Sequence);
        Assert.Equal(1, stored[1].Sequence);
    }

    [Fact]
    public async Task FailedPersistenceReplaysThePendingSnapshotWithoutPollingTheLogAgainAsync()
    {
        var root = TemporaryDirectory();
        var paths = new RuntimePaths(Path.Combine(root, "bridge"));
        var saves = Path.Combine(root, "saves");
        await CreateEmptySaveAsync(Path.Combine(saves, "alpha", "2200.01.01.sav"));

        using var settings = new BridgeSettingsStore(paths);
        await settings.LoadAsync();
        using var profiles = new SaveProfileService(paths, saves, Path.Combine(root, "archive"));
        await profiles.InitializeAsync();
        await profiles.ActivateAsync("alpha");
        using var repository = new SqliteBridgeRepository(paths);
        var gameStates = new FailTwiceTelemetryFrameRepository(repository);
        var monitor = new SequenceMonitor(Poll("session-alpha", 1));
        var logger = new StatusRecordingLogger();
        using var bridge = new BridgeService(settings, monitor, gameStates, repository, profiles, paths, logger);

        await Assert.ThrowsAsync<IOException>(() => bridge.PollOnceAsync());
        Assert.Equal("实时快照持久化失败；将在下次轮询重试。", (await bridge.GetStatusAsync()).Status);
        await Assert.ThrowsAsync<IOException>(() => bridge.PollOnceAsync());
        Assert.True(await bridge.PollOnceAsync());

        Assert.Equal(1, monitor.PollCount);
        Assert.Single(await repository.GetTelemetryFramesAsync("alpha", 10, default));
        Assert.Collection(logger.Messages,
            message => Assert.Equal("实时快照持久化失败；将在下次轮询重试。", message),
            message => Assert.Equal("已接收实时战略快照", message));
    }

    private static LivePollResult Poll(string sessionId, int sequence) => new(
        [new GameState(
            new GameDate(2200, 1, sequence),
            "test",
            1,
            1,
            new Dictionary<int, CountryState> { [1] = new CountryState(1, 1, "Player", true, false, true) },
            SessionId: sessionId,
            SnapshotSeq: sequence,
            SnapshotKind: "full",
            LatestFullSeq: sequence,
            CampaignId: "campaign-alpha")],
        [],
        ProtocolSeen: true);

    private static async Task CreateEmptySaveAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "placeholder");
    }

    private static string TemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "StellarisAIBridgeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class StatusRecordingLogger : ILogger<BridgeService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Messages.Add(formatter(state, exception));
        }
    }

    private sealed class SequenceMonitor(params LivePollResult[] results) : ILiveLogMonitor
    {
        private readonly Queue<LivePollResult> _results = new(results);
        public int PollCount { get; private set; }
        public Task<LivePollResult> PollAsync(CancellationToken cancellationToken = default)
        {
            PollCount++;
            return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : new LivePollResult([], []));
        }
        public void Reset() { }
    }

    private sealed class FailTwiceTelemetryFrameRepository(IGameStateRepository inner) : IGameStateRepository
    {
        private int _failuresRemaining = 2;
        public Task<bool> HasLiveSnapshotAtOrAfterAsync(string sessionId, int sequence, CancellationToken cancellationToken) => inner.HasLiveSnapshotAtOrAfterAsync(sessionId, sequence, cancellationToken);
        public Task SaveLiveSnapshotAsync(string sessionId, int sequence, string gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken) => inner.SaveLiveSnapshotAsync(sessionId, sequence, gameDate, payload, cancellationToken);
        public Task SaveAdvisorSnapshotAsync(string campaignId, string sessionId, int sequence, GameDate gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken) => inner.SaveAdvisorSnapshotAsync(campaignId, sessionId, sequence, gameDate, payload, cancellationToken);
        public Task<IReadOnlyList<StoredSnapshot>> GetAdvisorSnapshotsAsync(string campaignId, int sinceOrdinal, int limit, CancellationToken cancellationToken) => inner.GetAdvisorSnapshotsAsync(campaignId, sinceOrdinal, limit, cancellationToken);
        public Task<IReadOnlyList<StoredSnapshot>> GetLatestAdvisorSnapshotsAsync(string campaignId, int limit, CancellationToken cancellationToken) => inner.GetLatestAdvisorSnapshotsAsync(campaignId, limit, cancellationToken);
        public Task AddAdvisorEventAsync(string campaignId, string sessionId, int? uid, int? targetUid, GameDate gameDate, string eventType, IReadOnlyDictionary<string, object?> payload, string dedupeKey, CancellationToken cancellationToken) => inner.AddAdvisorEventAsync(campaignId, sessionId, uid, targetUid, gameDate, eventType, payload, dedupeKey, cancellationToken);
        public Task SaveTelemetryFrameAsync(string campaignId, string sessionId, int sequence, GameDate gameDate, string kind, int recordCount, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken)
        {
            if (_failuresRemaining > 0)
            {
                _failuresRemaining--;
                throw new IOException("Simulated telemetry storage failure.");
            }
            return inner.SaveTelemetryFrameAsync(campaignId, sessionId, sequence, gameDate, kind, recordCount, payload, cancellationToken);
        }
        public Task SaveTelemetryRecordsAsync(string campaignId, IReadOnlyList<TelemetryRecord> records, CancellationToken cancellationToken) => inner.SaveTelemetryRecordsAsync(campaignId, records, cancellationToken);
        public Task<IReadOnlyList<StoredTelemetryFrame>> GetTelemetryFramesAsync(string campaignId, int limit, CancellationToken cancellationToken) => inner.GetTelemetryFramesAsync(campaignId, limit, cancellationToken);
        public Task<IReadOnlyList<StoredTelemetryRecord>> GetTelemetryRecordsAsync(string campaignId, string? recordType, string? search, int limit, CancellationToken cancellationToken) => inner.GetTelemetryRecordsAsync(campaignId, recordType, search, limit, cancellationToken);
    }
}
