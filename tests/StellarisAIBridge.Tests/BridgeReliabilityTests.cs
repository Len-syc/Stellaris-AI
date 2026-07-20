using Microsoft.Extensions.Logging.Abstractions;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Core.Protocol;
using StellarisAIBridge.Infrastructure.Configuration;
using StellarisAIBridge.Infrastructure.Repository;
using StellarisAIBridge.Infrastructure.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class BridgeReliabilityTests
{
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
            Poll("session-beta", 1));
        using var bridge = new BridgeService(settings, monitor, repository, repository, profiles, paths, NullLogger<BridgeService>.Instance);
        var updates = new List<GameState>();
        bridge.StateUpdated += (_, state) => updates.Add(state);

        Assert.True(await bridge.PollOnceAsync());
        Assert.Equal("alpha", Assert.Single(updates).ProfileId);

        await bridge.PrepareForProfileSwitchAsync("beta");
        Assert.False(await bridge.PollOnceAsync());
        Assert.Single(updates);

        await profiles.ActivateAsync("beta");
        Assert.True(await bridge.PollOnceAsync());
        Assert.Equal("beta", updates.Last().ProfileId);
        Assert.Equal("session-beta", updates.Last().SessionId);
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
        var gameStates = new FailOnceTelemetryFrameRepository(repository);
        var monitor = new SequenceMonitor(Poll("session-alpha", 1));
        using var bridge = new BridgeService(settings, monitor, gameStates, repository, profiles, paths, NullLogger<BridgeService>.Instance);

        await Assert.ThrowsAsync<IOException>(() => bridge.PollOnceAsync());
        Assert.True(await bridge.PollOnceAsync());

        Assert.Equal(1, monitor.PollCount);
        Assert.Single(await repository.GetTelemetryFramesAsync("alpha", 10, default));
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

    private sealed class FailOnceTelemetryFrameRepository(IGameStateRepository inner) : IGameStateRepository
    {
        private bool _failed;
        public Task<bool> HasLiveSnapshotAtOrAfterAsync(string sessionId, int sequence, CancellationToken cancellationToken) => inner.HasLiveSnapshotAtOrAfterAsync(sessionId, sequence, cancellationToken);
        public Task SaveLiveSnapshotAsync(string sessionId, int sequence, string gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken) => inner.SaveLiveSnapshotAsync(sessionId, sequence, gameDate, payload, cancellationToken);
        public Task SaveAdvisorSnapshotAsync(string campaignId, string sessionId, int sequence, GameDate gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken) => inner.SaveAdvisorSnapshotAsync(campaignId, sessionId, sequence, gameDate, payload, cancellationToken);
        public Task<IReadOnlyList<StoredSnapshot>> GetAdvisorSnapshotsAsync(string campaignId, int sinceOrdinal, int limit, CancellationToken cancellationToken) => inner.GetAdvisorSnapshotsAsync(campaignId, sinceOrdinal, limit, cancellationToken);
        public Task<IReadOnlyList<StoredSnapshot>> GetLatestAdvisorSnapshotsAsync(string campaignId, int limit, CancellationToken cancellationToken) => inner.GetLatestAdvisorSnapshotsAsync(campaignId, limit, cancellationToken);
        public Task AddAdvisorEventAsync(string campaignId, string sessionId, int? uid, int? targetUid, GameDate gameDate, string eventType, IReadOnlyDictionary<string, object?> payload, string dedupeKey, CancellationToken cancellationToken) => inner.AddAdvisorEventAsync(campaignId, sessionId, uid, targetUid, gameDate, eventType, payload, dedupeKey, cancellationToken);
        public Task SaveTelemetryFrameAsync(string campaignId, string sessionId, int sequence, GameDate gameDate, string kind, int recordCount, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("Simulated telemetry storage failure.");
            }
            return inner.SaveTelemetryFrameAsync(campaignId, sessionId, sequence, gameDate, kind, recordCount, payload, cancellationToken);
        }
        public Task SaveTelemetryRecordsAsync(string campaignId, IReadOnlyList<TelemetryRecord> records, CancellationToken cancellationToken) => inner.SaveTelemetryRecordsAsync(campaignId, records, cancellationToken);
        public Task<IReadOnlyList<StoredTelemetryFrame>> GetTelemetryFramesAsync(string campaignId, int limit, CancellationToken cancellationToken) => inner.GetTelemetryFramesAsync(campaignId, limit, cancellationToken);
        public Task<IReadOnlyList<StoredTelemetryRecord>> GetTelemetryRecordsAsync(string campaignId, string? recordType, string? search, int limit, CancellationToken cancellationToken) => inner.GetTelemetryRecordsAsync(campaignId, recordType, search, limit, cancellationToken);
    }
}
