using System.IO.Compression;
using System.Text.Json;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Infrastructure.Configuration;
using StellarisAIBridge.Infrastructure.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class SaveProfileServiceTests
{
    [Fact]
    public async Task ScanUsesFolderNameAndStoresSnapshotsInTheProfileArchiveAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        var profilePath = Path.Combine(saveRoot, "2_-1760332752");
        Directory.CreateDirectory(profilePath);
        await File.WriteAllTextAsync(Path.Combine(profilePath, "autosave_2213.01.01.sav"), "not parsed by this directory scan");
        var legacySnapshot = Path.Combine(profilePath, "snapshots", "snapshot-2200.01.01-1.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacySnapshot)!);
        await File.WriteAllTextAsync(legacySnapshot, "{}");

        using var service = new SaveProfileService(new RuntimePaths(Path.Combine(stateRoot, "bridge")), saveRoot, archiveRoot);
        await service.InitializeAsync();
        var profile = Assert.Single(await service.ScanAsync());

        Assert.Equal("2_-1760332752", profile.Id);
        Assert.Equal("2_-1760332752", profile.FolderName);
        Assert.Equal("2_-1760332752", profile.DisplayName);
        Assert.Equal("2213.01.01", profile.LatestSave?.GameDate);
        Assert.Equal(1, profile.SaveFileCount);
        Assert.Empty(profile.Snapshots);
        Assert.Equal(Path.Combine(archiveRoot, profile.Id), profile.ArchiveDirectory);
        Assert.Equal(Path.Combine(archiveRoot, profile.Id, "snapshots"), profile.SnapshotDirectory);

        Assert.NotNull(await service.ActivateAsync(profile.Id));
        await service.StoreSnapshotAsync(profile.Id, "session-7", 11, "2213.01.01", new Dictionary<string, object?> { ["energy"] = 500 }, default);
        await service.SyncGameLogAsync(profile.Id, new SaveLogBinding(profile.Id, profile.Id, "session-7", "2213.01.01", 11, true, DateTimeOffset.UtcNow));

        profile = Assert.Single(await service.ScanAsync());
        Assert.True(profile.IsActive);
        Assert.Equal(SaveLogBindingStatus.Bound, profile.LogBindingStatus);
        Assert.Single(profile.Snapshots);
        Assert.True(File.Exists(Path.Combine(archiveRoot, profile.Id, "snapshots", "snapshot-2213.01.01-11.json")));
        Assert.True(File.Exists(Path.Combine(archiveRoot, profile.Id, "binding.json")));
        Assert.True(File.Exists(legacySnapshot));
        Assert.True(File.Exists(Path.Combine(profilePath, "autosave_2213.01.01.sav")));
    }

    [Fact]
    public async Task ScanReadsCountryNameFromLatestSaveMetaAndFallsBackSafelyAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        var namedFolder = Path.Combine(saveRoot, "7_1694187993");
        var older = Path.Combine(namedFolder, "autosave_2209.01.01.sav");
        var latest = Path.Combine(namedFolder, "autosave_2210.07.01.sav");
        await CreateSaveAsync(older, meta: "name=\"旧帝国\"\n");
        await CreateSaveAsync(latest, meta: "name=\"地球\\\"联邦\\\\七\"\n");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(latest, DateTime.UtcNow.AddMinutes(-1));

        var oversizedFolder = Path.Combine(saveRoot, "oversized-meta");
        await CreateSaveAsync(
            Path.Combine(oversizedFolder, "autosave_2211.01.01.sav"),
            meta: $"name=\"{new string('x', (256 * 1024) + 1)}\"");

        using var service = new SaveProfileService(
            new RuntimePaths(Path.Combine(stateRoot, "bridge")),
            saveRoot,
            archiveRoot);
        await service.InitializeAsync();
        var profiles = await service.ScanAsync();

        var named = Assert.Single(profiles, profile => profile.Id == "7_1694187993");
        Assert.Equal("地球\"联邦\\七", named.CountryName);
        Assert.Equal("地球\"联邦\\七", named.DisplayName);

        var oversized = Assert.Single(profiles, profile => profile.Id == "oversized-meta");
        Assert.Null(oversized.CountryName);
        Assert.Equal("oversized-meta", oversized.DisplayName);
    }

    [Fact]
    public async Task ActiveProfilePersistsAndMissingFoldersClearTheSelectionAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var profilePath = Path.Combine(saveRoot, "campaign-beta");
        Directory.CreateDirectory(profilePath);
        await File.WriteAllTextAsync(Path.Combine(profilePath, "2205.04.01.sav"), "save");
        var runtime = new RuntimePaths(Path.Combine(stateRoot, "bridge"));

        using (var first = new SaveProfileService(runtime, saveRoot, Path.Combine(stateRoot, "archive")))
        {
            await first.InitializeAsync();
            Assert.NotNull(await first.ActivateAsync("campaign-beta"));
        }

        using (var second = new SaveProfileService(runtime, saveRoot, Path.Combine(stateRoot, "archive")))
        {
            await second.InitializeAsync();
            Assert.Equal("campaign-beta", second.ActiveProfile?.Id);
            Directory.Delete(profilePath, true);
            await second.ScanAsync();
            Assert.Null(second.ActiveProfile);
        }
    }

    [Fact]
    public async Task RepeatedScansDoNotRepublishTheSameActiveProfileAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        await CreateSaveAsync(Path.Combine(saveRoot, "campaign-alpha", "2201.01.01.sav"));
        await CreateSaveAsync(Path.Combine(saveRoot, "campaign-beta", "2202.01.01.sav"));

        using var service = new SaveProfileService(new RuntimePaths(Path.Combine(stateRoot, "bridge")), saveRoot, Path.Combine(stateRoot, "archive"));
        var changeCount = 0;
        service.ActiveProfileChanged += (_, _) => changeCount++;

        await service.InitializeAsync();
        await service.ActivateAsync("campaign-alpha");
        Assert.Equal(1, changeCount);

        await service.ScanAsync();
        await service.ScanAsync();
        await service.StoreSnapshotAsync("campaign-alpha", "session-1", 1, "2201.01.01", new Dictionary<string, object?>(), default);
        Assert.Equal(1, changeCount);

        await service.ActivateAsync("campaign-beta");
        Assert.Equal(2, changeCount);
    }

    [Fact]
    public async Task SwitchingProfilesRetainsAndIsolatesSnapshotsAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        await CreateSaveAsync(Path.Combine(saveRoot, "campaign-alpha", "2201.01.01.sav"));
        await CreateSaveAsync(Path.Combine(saveRoot, "campaign-beta", "2202.01.01.sav"));

        using var service = new SaveProfileService(new RuntimePaths(Path.Combine(stateRoot, "bridge")), saveRoot, archiveRoot);
        await service.InitializeAsync();
        await service.ActivateAsync("campaign-alpha");
        await service.StoreSnapshotAsync("campaign-alpha", "session-1", 1, "2201.01.01", new Dictionary<string, object?>(), default);

        var alphaSnapshotDirectory = Path.Combine(archiveRoot, "campaign-alpha", "snapshots");
        var betaSnapshotDirectory = Path.Combine(archiveRoot, "campaign-beta", "snapshots");
        Assert.True(File.Exists(Path.Combine(alphaSnapshotDirectory, "snapshot-2201.01.01-1.json")));
        Assert.Single((await service.ScanAsync()).First(profile => profile.Id == "campaign-alpha").Snapshots);
        Assert.Empty((await service.ScanAsync()).First(profile => profile.Id == "campaign-beta").Snapshots);

        await service.ActivateAsync("campaign-beta");
        await service.StoreSnapshotAsync("campaign-beta", "session-2", 1, "2202.01.01", new Dictionary<string, object?>(), default);

        Assert.Single(Directory.EnumerateFiles(alphaSnapshotDirectory, "snapshot-*.json", SearchOption.TopDirectoryOnly));
        Assert.Single(Directory.EnumerateFiles(betaSnapshotDirectory, "snapshot-*.json", SearchOption.TopDirectoryOnly));
        Assert.Single((await service.ScanAsync()).First(profile => profile.Id == "campaign-alpha").Snapshots);
        Assert.Single((await service.ScanAsync()).First(profile => profile.Id == "campaign-beta").Snapshots);
    }

    [Fact]
    public async Task SnapshotRetentionKeepsTheNewestTenFilesAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        await CreateSaveAsync(Path.Combine(saveRoot, "campaign-alpha", "2201.01.01.sav"));

        using var service = new SaveProfileService(new RuntimePaths(Path.Combine(stateRoot, "bridge")), saveRoot, archiveRoot);
        await service.InitializeAsync();
        await service.ActivateAsync("campaign-alpha");
        for (var sequence = 1; sequence <= 12; sequence++)
            await service.StoreSnapshotAsync("campaign-alpha", "session-1", sequence, "2201.01.01", new Dictionary<string, object?>(), default);

        var snapshotDirectory = Path.Combine(archiveRoot, "campaign-alpha", "snapshots");
        var names = Directory.EnumerateFiles(snapshotDirectory, "snapshot-*.json")
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(10, names.Length);
        Assert.DoesNotContain("snapshot-2201.01.01-1.json", names);
        Assert.DoesNotContain("snapshot-2201.01.01-2.json", names);
        Assert.Contains("snapshot-2201.01.01-12.json", names);
    }

    [Fact]
    public async Task ConcurrentWritesToTheSameSnapshotRemainAtomicAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        await CreateSaveAsync(Path.Combine(saveRoot, "campaign-alpha", "2201.01.01.sav"));

        using var service = new SaveProfileService(
            new RuntimePaths(Path.Combine(stateRoot, "bridge")),
            saveRoot,
            archiveRoot);
        await service.InitializeAsync();
        await service.ActivateAsync("campaign-alpha");

        var writes = Enumerable.Range(0, 32).Select(writer => service.StoreSnapshotAsync(
            "campaign-alpha",
            $"session-{writer}",
            7,
            "2201.01.01",
            new Dictionary<string, object?>
            {
                ["writer"] = writer,
                ["payload"] = new string((char)('a' + (writer % 26)), 64 * 1024)
            },
            default));
        await Task.WhenAll(writes);

        var path = Path.Combine(archiveRoot, "campaign-alpha", "snapshots", "snapshot-2201.01.01-7.json");
        using var snapshot = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(7, snapshot.RootElement.GetProperty("sequence").GetInt64());
        Assert.Equal(64 * 1024, snapshot.RootElement.GetProperty("payload").GetProperty("payload").GetString()!.Length);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public async Task CustomSnapshotRetentionIsAppliedPerSaveAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        var paths = new RuntimePaths(Path.Combine(stateRoot, "bridge"));
        await CreateSaveAsync(Path.Combine(saveRoot, "campaign-alpha", "2201.01.01.sav"));
        using var settings = new BridgeSettingsStore(paths);
        var options = await settings.LoadAsync();
        options.SnapshotRetentionCount = 3;
        await settings.SaveAsync(options);

        using var service = new SaveProfileService(paths, settings, saveRoot, archiveRoot);
        await service.InitializeAsync();
        await service.ActivateAsync("campaign-alpha");
        for (var sequence = 1; sequence <= 5; sequence++)
            await service.StoreSnapshotAsync("campaign-alpha", "session-1", sequence, "2201.01.01", new Dictionary<string, object?>(), default);

        var names = Directory.EnumerateFiles(Path.Combine(archiveRoot, "campaign-alpha", "snapshots"), "snapshot-*.json")
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Equal(3, names.Length);
        Assert.DoesNotContain("snapshot-2201.01.01-1.json", names);
        Assert.Contains("snapshot-2201.01.01-5.json", names);
    }

    [Fact]
    public async Task ChangingSaveRootClearsTheActiveProfileAndScansTheNewLocationAsync()
    {
        var stateRoot = TemporaryDirectory();
        var firstRoot = Path.Combine(stateRoot, "first saves");
        var secondRoot = Path.Combine(stateRoot, "second saves");
        await CreateSaveAsync(Path.Combine(firstRoot, "campaign-alpha", "2201.01.01.sav"));
        await CreateSaveAsync(Path.Combine(secondRoot, "campaign-beta", "2202.01.01.sav"));

        using var service = new SaveProfileService(new RuntimePaths(Path.Combine(stateRoot, "bridge")), firstRoot, Path.Combine(stateRoot, "archive"));
        await service.InitializeAsync();
        Assert.NotNull(await service.ActivateAsync("campaign-alpha"));

        await service.UpdateSaveGamesRootAsync(secondRoot);
        var profile = Assert.Single(await service.ScanAsync());

        Assert.Equal(Path.GetFullPath(secondRoot), service.SaveGamesRoot);
        Assert.Equal("campaign-beta", profile.Id);
        Assert.Null(service.ActiveProfile);
    }

    [Fact]
    public async Task ParseAndArchiveWritesOnlyTheProfileReportAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        var savePath = Path.Combine(saveRoot, "campaign-alpha", "autosave_2200.04.01.sav");
        await CreateSaveAsync(savePath);

        using var service = new SaveProfileService(new RuntimePaths(Path.Combine(stateRoot, "bridge")), saveRoot, archiveRoot);
        await service.InitializeAsync();
        var result = await service.ParseAndArchiveAsync("campaign-alpha", savePath);

        Assert.True(result.Preview.Actionable);
        Assert.Equal(Path.Combine(archiveRoot, "campaign-alpha", "parsed", "autosave_2200.04.01.parse.json"), result.ReportPath);
        Assert.True(File.Exists(result.ReportPath));
        Assert.False(Directory.Exists(Path.Combine(saveRoot, "campaign-alpha", "parsed")));

        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(result.ReportPath));
        Assert.Equal("campaign-alpha", report.RootElement.GetProperty("source").GetProperty("profile_id").GetString());
        Assert.Equal("2200.04.01", report.RootElement.GetProperty("game_date").GetString());
        Assert.False(report.RootElement.GetProperty("parse_info").TryGetProperty("cache_path", out _));
    }

    [Fact]
    public async Task FullGamestateProjectionReadsOnlyObservedDashboardFactsAsync()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "vanilla-dashboard.gamestate");
        var snapshot = await StellarisSaveDashboardParser.ParseAsync(fixture);

        Assert.Equal("2250.05.12", snapshot.GameDate);
        Assert.Equal("campaign-alpha", snapshot.CampaignId);
        var colony = Assert.Single(snapshot.Colonies);
        Assert.Equal("矿业世界", colony.Name);
        Assert.Equal("planet_mining", colony.Specialization);
        Assert.Equal(25d, colony.Output["minerals"]);
        Assert.Contains("building_mining_network_1", colony.Buildings);
        var agenda = Assert.Single(snapshot.Agendas);
        Assert.Equal("resolution_galactic_market", agenda.Title);
        Assert.Equal("voting", agenda.Stage);
    }

    [Fact]
    public async Task ParseAndArchiveUsesTheStreamingIndexerInsteadOfTheLegacyPreviewCacheAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        var savePath = Path.Combine(saveRoot, "campaign-alpha", "autosave_2250.05.12.sav");
        await CreateSaveAsync(savePath);
        var cachePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "vanilla-dashboard.gamestate");
        var preview = new CachedPreview(cachePath);

        using var service = new SaveProfileService(new RuntimePaths(Path.Combine(stateRoot, "bridge")), saveRoot, archiveRoot, preview);
        await service.InitializeAsync();
        var result = await service.ParseAndArchiveAsync("campaign-alpha", savePath);

        Assert.NotNull(result.DashboardSnapshot);
        Assert.Equal("autosave_2250.05.12.sav", result.DashboardSnapshot!.SourceFileName);
        Assert.Equal(0, preview.CallCount);
        Assert.NotNull(result.IndexInfo?.Current);
        Assert.True(File.Exists(Path.Combine(archiveRoot, "campaign-alpha", "parsed", "indexes", result.IndexInfo!.Current!.FileName)));
    }

    [Fact]
    public async Task CampaignMismatchRequiresExplicitBindingBeforeDashboardSnapshotIsReturnedAsync()
    {
        var stateRoot = TemporaryDirectory();
        var saveRoot = Path.Combine(stateRoot, "save games");
        var archiveRoot = Path.Combine(stateRoot, "archive");
        var savePath = Path.Combine(saveRoot, "profile-alpha", "autosave_2250.05.12.sav");
        var gamestate = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "vanilla-dashboard.gamestate"));
        await CreateSaveAsync(savePath, gamestate);

        using var service = new SaveProfileService(new RuntimePaths(Path.Combine(stateRoot, "bridge")), saveRoot, archiveRoot);
        await service.InitializeAsync();
        await service.ActivateAsync("profile-alpha");
        await service.SyncGameLogAsync("profile-alpha", new SaveLogBinding("profile-alpha", "campaign-alpha", "session-1", "2250.05.12", 1, true, DateTimeOffset.UtcNow));

        var unconfirmed = await service.ParseAndArchiveAsync("profile-alpha", savePath);
        Assert.NotNull(unconfirmed.DashboardSnapshot);
        Assert.False(unconfirmed.DashboardSnapshot!.IsAccepted);
        Assert.Null(await service.GetLatestDashboardSnapshotAsync("profile-alpha"));

        await service.ConfirmCampaignBindingAsync("profile-alpha", "campaign-alpha");
        var accepted = await service.GetLatestDashboardSnapshotAsync("profile-alpha");
        Assert.NotNull(accepted);
        Assert.True(accepted!.IsAccepted);
        Assert.Equal("campaign-alpha", accepted.CampaignId);
    }

    private static async Task CreateSaveAsync(string path, string? content = null, string? meta = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("gamestate");
        const string defaultGamestate = "date=\"2200.04.01\"\nplayer={\n    country=7\n}\ncountry={\n"
            + "\t7={\n\t\tsaib_uid=7\n\t\tgovernment={}\n\t}\n"
            + "\t12={\n\t\tsaib_uid=12\n\t\tai={}\n\t\tgovernment={}\n\t}\n}";
        await using (var writer = new StreamWriter(entry.Open()))
            await writer.WriteAsync(content ?? defaultGamestate);
        if (meta is not null)
        {
            var metaEntry = archive.CreateEntry("meta");
            await using var metaWriter = new StreamWriter(metaEntry.Open());
            await metaWriter.WriteAsync(meta);
        }
    }

    private static string TemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "StellarisAIBridgeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class CachedPreview(string cachePath) : ISavePreviewService
    {
        public int CallCount { get; private set; }
        public Task<SavePreview> PreviewAsync(string path, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new SavePreview(
                "2250.05.12", 1, 2, 1, 1, 0, true,
                new Dictionary<string, object?> { ["cache_path"] = cachePath },
                []));
        }
    }
}
