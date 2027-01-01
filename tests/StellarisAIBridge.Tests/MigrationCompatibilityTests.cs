using System.Text.Json;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Infrastructure.Configuration;
using StellarisAIBridge.Infrastructure.Repository;
using StellarisAIBridge.Infrastructure.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class MigrationCompatibilityTests
{
    [Fact]
    public async Task SchemaV1SettingsMigrateToCurrentWithoutLegacyAiFieldsAsync()
    {
        var root = TemporaryDirectory();
        var paths = new RuntimePaths(root);
        await File.WriteAllTextAsync(paths.AppSettingsPath, """
            {
              "schemaVersion": 1,
              "enabled": false,
              "navigationCollapsed": true,
              "technologyTreeRoot": "D:\\tech",
              "logDirectory": "D:\\logs",
              "saveGamesRoot": "D:\\saves",
              "snapshotPollSeconds": 1.5,
              "snapshotTimeoutSeconds": 33,
              "advisorHotkey": "Alt+F8",
              "llmBaseUrl": "https://example.invalid/v1",
              "model": "retired-model",
              "apiKeyName": "retired-key",
              "apiSecret": "must-not-survive",
              "queueCapacity": 99,
              "autoBrief": true
            }
            """);

        using var store = new BridgeSettingsStore(paths);
        var settings = await store.LoadAsync();

        Assert.Equal(BridgeOptions.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.False(settings.Enabled);
        Assert.True(settings.NavigationCollapsed);
        Assert.Equal(@"D:\tech", settings.TechnologyTreeRoot);
        Assert.Equal(@"D:\logs", settings.LogDirectory);
        Assert.Equal(@"D:\saves", settings.SaveGamesRoot);
        Assert.Equal("", settings.WikiRoot);
        Assert.Equal(1.5, settings.SnapshotPollSeconds);
        Assert.Equal(33, settings.SnapshotTimeoutSeconds);
        Assert.Equal(10, settings.SnapshotRetentionCount);
        Assert.Equal(5, settings.SaveIndexRetentionCount);
        Assert.Equal("Alt+F8", settings.AdvisorHotkey);

        using var migrated = JsonDocument.Parse(await File.ReadAllTextAsync(paths.AppSettingsPath));
        var properties = migrated.RootElement.EnumerateObject()
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        var expectedProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "schemaVersion", "enabled", "navigationCollapsed", "technologyTreeRoot",
            "logDirectory", "saveGamesRoot", "wikiRoot", "snapshotPollSeconds",
            "snapshotTimeoutSeconds", "snapshotRetentionCount", "saveIndexRetentionCount", "advisorHotkey"
        };
        Assert.Equal(expectedProperties.Order(), properties.Order());
        Assert.DoesNotContain("apiSecret", await File.ReadAllTextAsync(paths.AppSettingsPath), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("retired-model", await File.ReadAllTextAsync(paths.AppSettingsPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-10, 1)]
    [InlineData(0, 1)]
    [InlineData(42, 42)]
    [InlineData(500, 100)]
    public async Task SnapshotRetentionIsNormalizedAsync(int configured, int expected)
    {
        var paths = new RuntimePaths(TemporaryDirectory());
        using var store = new BridgeSettingsStore(paths);
        var options = await store.LoadAsync();
        options.SnapshotRetentionCount = configured;

        await store.SaveAsync(options);

        Assert.Equal(expected, store.Current.SnapshotRetentionCount);
    }

    [Theory]
    [InlineData(-10, 1)]
    [InlineData(0, 1)]
    [InlineData(5, 5)]
    [InlineData(21, 20)]
    public async Task SaveIndexRetentionIsNormalizedAsync(int configured, int expected)
    {
        var paths = new RuntimePaths(TemporaryDirectory());
        using var store = new BridgeSettingsStore(paths);
        var options = await store.LoadAsync();
        options.SaveIndexRetentionCount = configured;

        await store.SaveAsync(options);

        Assert.Equal(expected, store.Current.SaveIndexRetentionCount);
    }

    [Fact]
    public async Task LegacyCleanupIsIdempotentAndPreservesPiAndPerSaveDataAsync()
    {
        var root = TemporaryDirectory();
        var archive = Path.Combine(root, "archive");
        var paths = new RuntimePaths(Path.Combine(root, "state"));
        Directory.CreateDirectory(paths.Root);
        Directory.CreateDirectory(paths.PiAgentPath);
        await File.WriteAllTextAsync(Path.Combine(paths.PiAgentPath, "auth.json"), "{}");
        await File.WriteAllTextAsync(paths.CredentialPath, "retired");
        await File.WriteAllTextAsync(paths.LegacyAuditPath, "retired");
        await File.WriteAllTextAsync(paths.LegacyAuditPath + ".1", "retired");
        await File.WriteAllTextAsync(paths.LegacyTestAuditPath, "retired");

        var legacySnapshots = Path.Combine(archive, "snapshots");
        var piSessions = Path.Combine(archive, "campaign-alpha", ".pi", "sessions");
        Directory.CreateDirectory(legacySnapshots);
        Directory.CreateDirectory(piSessions);
        await File.WriteAllTextAsync(Path.Combine(legacySnapshots, "snapshot-old.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(piSessions, "session.jsonl"), "{}");

        using var repository = new SqliteBridgeRepository(paths);
        await repository.InitializeAsync(default);
        await using (var connection = new SqliteConnection($"Data Source={paths.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE advisor_messages(id INTEGER);
                CREATE TABLE advisor_test_runs(id INTEGER);
                INSERT INTO traces(session_id,wall_time,game_date,kind,source,summary,data)
                VALUES
                  ('old',0,'2200.01.01','model','advisor','old model trace','{}'),
                  ('keep',0,'2200.01.01','snapshot','bridge','keep telemetry trace','{}');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var cleanup = new LegacyAiCleanupService(paths, repository, NullLogger<LegacyAiCleanupService>.Instance, archive);
        await cleanup.RunAsync();
        await cleanup.RunAsync();

        Assert.False(File.Exists(paths.CredentialPath));
        Assert.False(File.Exists(paths.LegacyAuditPath));
        Assert.False(File.Exists(paths.LegacyAuditPath + ".1"));
        Assert.False(File.Exists(paths.LegacyTestAuditPath));
        Assert.False(Directory.Exists(legacySnapshots));
        Assert.True(File.Exists(Path.Combine(paths.PiAgentPath, "auth.json")));
        Assert.True(File.Exists(Path.Combine(piSessions, "session.jsonl")));

        await using var verify = new SqliteConnection($"Data Source={paths.DatabasePath}");
        await verify.OpenAsync();
        Assert.Equal(0L, await ScalarAsync(verify, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name IN ('advisor_messages','advisor_test_runs')
            """));
        Assert.Equal(0L, await ScalarAsync(verify, "SELECT COUNT(*) FROM traces WHERE source='advisor'"));
        Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM traces WHERE source='bridge'"));
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static string TemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "StellarisAIBridgeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
