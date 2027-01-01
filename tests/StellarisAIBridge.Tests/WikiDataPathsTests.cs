using System.Text.Json;
using StellarisAIBridge.Infrastructure.Configuration;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class WikiDataPathsTests
{
    [Fact]
    public async Task Schema3UpgradeDoesNotChangeUserDataOrPinLegacyPathOverExistingOverridesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "WikiUpgrade", Guid.NewGuid().ToString("N"));
        var paths = new RuntimePaths(Path.Combine(root, "settings"));
        var oldWiki = Path.Combine(root, "Stellari", "Wiki");
        var archive = Path.Combine(root, "Stellari", "campaign-alpha");
        Directory.CreateDirectory(paths.Root);
        Directory.CreateDirectory(oldWiki);
        Directory.CreateDirectory(archive);
        try
        {
            var oldWikiSource = Path.Combine(oldWiki, "user.json");
            var oldArchive = Path.Combine(archive, "snapshot.json");
            await File.WriteAllTextAsync(oldWikiSource, "{\"myWikiData\":true}");
            await File.WriteAllTextAsync(oldArchive, "{\"mySnapshot\":true}");
            await File.WriteAllTextAsync(paths.AppSettingsPath, """
                {"schemaVersion":3,"enabled":false,"snapshotPollSeconds":1.5}
                """);
            using (var store = new BridgeSettingsStore(paths))
            {
                var options = await store.LoadAsync();
                Assert.Equal(4, options.SchemaVersion);
                Assert.Equal("", options.WikiRoot);
                Assert.False(options.Enabled);
                Assert.Equal(1.5, options.SnapshotPollSeconds);
                using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(paths.AppSettingsPath));
                Assert.Equal("", saved.RootElement.GetProperty("wikiRoot").GetString());

                // Legacy explicit environment configuration must still win over install default.
                var env = new Dictionary<string, string?> { [WikiDataPaths.WikiVariable] = oldWiki };
                WikiDataPaths.ConfigureEnvironment(env, options.WikiRoot, null);
                Assert.Equal(oldWiki, env[WikiDataPaths.WikiVariable]);
                Assert.Equal(WikiDataPaths.LegacyRoot, env[WikiDataPaths.KnowledgeVariable]);

                // An explicit folder change is persisted and applied to BOTH tools.
                var custom = Path.Combine(root, "Stellaris", "百科 Wiki");
                options.WikiRoot = custom;
                await store.SaveAsync(options);
            }
            using (var store = new BridgeSettingsStore(paths))
            {
                var options = await store.LoadAsync();
                var custom = Path.Combine(root, "Stellaris", "百科 Wiki");
                Assert.Equal(custom, options.WikiRoot);
                var env = new Dictionary<string, string?>
                {
                    [WikiDataPaths.WikiVariable] = oldWiki,
                    [WikiDataPaths.KnowledgeVariable] = oldWiki
                };
                WikiDataPaths.ConfigureEnvironment(env, options.WikiRoot, oldWiki);
                Assert.Equal(custom, env[WikiDataPaths.WikiVariable]);
                Assert.Equal(custom, env[WikiDataPaths.KnowledgeVariable]);
                Assert.False(Directory.Exists(custom)); // configuring isn't a migration or mkdir
            }
            Assert.Equal("{\"myWikiData\":true}", await File.ReadAllTextAsync(oldWikiSource));
            Assert.Equal("{\"mySnapshot\":true}", await File.ReadAllTextAsync(oldArchive));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void InstalledLocationIsTheCommonDefaultButExistingEnvOverridesRetainPriority()
    {
        var selected = Path.Combine(Path.GetTempPath(), "new Wiki");
        var oldOverride = Path.Combine(Path.GetTempPath(), "custom old Wiki");
        var fresh = new Dictionary<string, string?>();
        WikiDataPaths.ConfigureEnvironment(fresh, "", selected);
        Assert.Equal(selected, fresh[WikiDataPaths.WikiVariable]);
        Assert.Equal(selected, fresh[WikiDataPaths.KnowledgeVariable]);

        var mixed = new Dictionary<string, string?> { [WikiDataPaths.WikiVariable] = oldOverride };
        WikiDataPaths.ConfigureEnvironment(mixed, " ", selected);
        Assert.Equal(oldOverride, mixed[WikiDataPaths.WikiVariable]);
        Assert.Equal(selected, mixed[WikiDataPaths.KnowledgeVariable]);

        var legacy = new Dictionary<string, string?>();
        WikiDataPaths.ConfigureEnvironment(legacy, null, null);
        Assert.Equal(WikiDataPaths.LegacyRoot, legacy[WikiDataPaths.WikiVariable]);
        Assert.Equal(WikiDataPaths.LegacyRoot, legacy[WikiDataPaths.KnowledgeVariable]);
    }
}
