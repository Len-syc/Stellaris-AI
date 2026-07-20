using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Infrastructure.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class StellarisSaveIndexerTests
{
    [Fact]
    public async Task StreamingIndexerProjectsRepeatedKeysAnonymousBlocksAndNestedEntitiesAsync()
    {
        var root = TemporaryDirectory();
        var save = Path.Combine(root, "autosave_2250.05.12.sav");
        await CreateSaveAsync(save, Fixture("2250.05.12", 8, 450));

        using var indexer = new StellarisSaveIndexer();
        var result = await indexer.IndexAsync("campaign-alpha", Path.Combine(root, "archive"), save, 5);

        Assert.Equal(SaveIndexState.Ready, result.IndexInfo.State);
        Assert.Equal("2250.05.12", result.Preview.Date);
        Assert.Equal(2, result.Preview.CountryCount);
        Assert.Equal(2, result.Preview.UidReadyCount);
        Assert.Equal(1, result.Preview.ReadableAiCount);
        Assert.Equal(2, Numeric(result.Preview.ParseInfo["planet_count"]!));

        var databasePath = Path.Combine(root, "archive", "parsed", "indexes", result.IndexInfo.Current!.FileName);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync();

        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM entities WHERE dataset='countries'"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM entities WHERE dataset='planets'"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM metrics WHERE dataset='economy' AND entity_id='1' AND key LIKE 'stockpile:%'"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT CAST(json_extract(data_json,'$.completed_technologies') AS TEXT) LIKE '%tech_alpha%tech_beta%' FROM entities WHERE dataset='research' AND id='1'"));

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name,name_key FROM entities WHERE dataset='countries' AND id='1'";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("EMPIRE_TEST_KEY", reader.GetString(0));
        Assert.Equal("EMPIRE_TEST_KEY", reader.GetString(1));
    }

    [Fact]
    public async Task ShaDeduplicationRetentionAndFailedBuildRollbackPreserveTheLastReadyIndexAsync()
    {
        var root = TemporaryDirectory();
        var archive = Path.Combine(root, "archive");
        var first = Path.Combine(root, "first.sav");
        var second = Path.Combine(root, "second.sav");
        await CreateSaveAsync(first, Fixture("2201.01.01", 2, 100));
        await CreateSaveAsync(second, Fixture("2202.01.01", 3, 200));

        using var indexer = new StellarisSaveIndexer();
        var initial = await indexer.IndexAsync("campaign-alpha", archive, first, 5);
        var duplicate = await indexer.IndexAsync("campaign-alpha", archive, first, 5);
        Assert.Single(duplicate.IndexInfo.Versions);
        Assert.Equal(initial.IndexInfo.Current!.Fingerprint, duplicate.IndexInfo.Current!.Fingerprint);

        var current = await indexer.IndexAsync("campaign-alpha", archive, second, 1);
        Assert.Single(current.IndexInfo.Versions);
        Assert.Equal("2202.01.01", current.IndexInfo.Current!.GameDate);
        Assert.False(File.Exists(Path.Combine(archive, "parsed", "indexes", initial.IndexInfo.Current.FileName)));

        var broken = Path.Combine(root, "broken.sav");
        await File.WriteAllTextAsync(broken, "not a zip");
        await Assert.ThrowsAnyAsync<InvalidDataException>(() => indexer.IndexAsync("campaign-alpha", archive, broken, 1));
        var failed = await indexer.GetStatusAsync(archive);
        Assert.Equal(SaveIndexState.Failed, failed.State);
        Assert.Equal(current.IndexInfo.Current.FileName, failed.Current!.FileName);
        Assert.True(File.Exists(Path.Combine(archive, "parsed", "indexes", failed.Current.FileName)));
    }

    [Fact]
    public async Task StreamingIndexerAcceptsGamestateLargerThanTheRetired64MiBLimitAsync()
    {
        var root = TemporaryDirectory();
        var save = Path.Combine(root, "large.sav");
        Directory.CreateDirectory(root);
        using (var archive = ZipFile.Open(save, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("gamestate", CompressionLevel.Fastest);
            await using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false), 1024 * 1024);
            await writer.WriteAsync(Fixture("2300.01.01", 1, 1));
            var comment = new string('x', 1024 * 1024 - 2);
            for (var index = 0; index < 66; index++)
                await writer.WriteLineAsync($"#{comment}");
        }

        using var indexer = new StellarisSaveIndexer();
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        var timer = Stopwatch.StartNew();
        var result = await indexer.IndexAsync("campaign-alpha", Path.Combine(root, "archive"), save, 1);
        timer.Stop();
        var after = GC.GetTotalMemory(true);

        Assert.True(Numeric(result.Preview.ParseInfo["gamestate_bytes"]!) > 64L * 1024 * 1024);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(90), $"Indexing took {timer.Elapsed}.");
        Assert.True(after - before < 256L * 1024 * 1024, $"Managed memory grew by {(after - before) / 1024d / 1024d:F1} MiB.");
    }

    [Fact]
    [Trait("Category", "LocalPerformance")]
    public async Task LargestLocalSaveCanBeIndexedWithinTheStreamingBudgetAsync()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("STELLARIS_RUN_LOCAL_SAVE_BENCHMARK"), "1", StringComparison.Ordinal)) return;
        var saveRoot = SaveProfileService.DefaultSaveGamesRoot;
        var candidates = Directory.EnumerateFiles(saveRoot, "*.sav", SearchOption.AllDirectories)
            .Select(path => (Path: path, GamestateBytes: GamestateLength(path)))
            .Where(item => item.GamestateBytes > 0)
            .OrderByDescending(item => item.GamestateBytes)
            .ToArray();
        var largest = Assert.Single(candidates.Take(1));
        Assert.True(largest.GamestateBytes > 200L * 1024 * 1024);
        var original = new FileInfo(largest.Path);
        var originalLength = original.Length;
        var originalWrite = original.LastWriteTimeUtc;

        var root = TemporaryDirectory();
        using var indexer = new StellarisSaveIndexer();
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        var timer = Stopwatch.StartNew();
        var result = await indexer.IndexAsync("local-benchmark", Path.Combine(root, "archive"), largest.Path, 1);
        timer.Stop();
        var after = GC.GetTotalMemory(true);

        Assert.Equal(largest.GamestateBytes, Numeric(result.Preview.ParseInfo["gamestate_bytes"]!));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(90), $"Indexing {largest.GamestateBytes / 1024d / 1024d:F2} MiB took {timer.Elapsed}. Phases: {JsonSerializer.Serialize(result.Preview.ParseInfo)}");
        Assert.True(after - before < 256L * 1024 * 1024, $"Managed memory grew by {(after - before) / 1024d / 1024d:F1} MiB.");
        original.Refresh();
        Assert.Equal(originalLength, original.Length);
        Assert.Equal(originalWrite, original.LastWriteTimeUtc);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static long Numeric(object value) => value is JsonElement element ? element.GetInt64() : Convert.ToInt64(value);

    private static long GamestateLength(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.Entries.FirstOrDefault(item => string.Equals(item.Name, "gamestate", StringComparison.OrdinalIgnoreCase))?.Length ?? -1;
        }
        catch (InvalidDataException) { return -1; }
        catch (IOException) { return -1; }
    }

    private static string Fixture(string date, int alloyBalance, int fleetPower) => $$"""
        version="4.0.1"
        name="Streaming Fixture"
        date="{{date}}"
        player={ { name="tester" country=1 } }
        unknown_mod_root={ repeated=one repeated=two { anonymous=yes } }
        country={
          1={
            name={ key="EMPIRE_TEST_KEY" }
            saib_uid=101
            saib_campaign_id="campaign-alpha"
            authority="auth_democratic"
            government={ authority="auth_democratic" civic="civic_one" civic="civic_two" }
            standard_economy_module={ resources={ energy=500 alloys=200 } }
            budget={ current_month={ balance={ energy=12 alloys={{alloyBalance}} } } }
            tech_status={ technology="tech_alpha" level=1 technology="tech_beta" level=1 alternatives={ physics={ "tech_gamma" } } }
            relations={ 2={ opinion=25 trust=10 commercial_pact=yes } }
          }
          2={ name="Neighbour" saib_uid=202 ai={} government={} military_power=25 }
        }
        galactic_object={ 100={ name={ key="NAME_SOL" } coordinate={ x=1 y=2 } hyperlane={ to=101 } } }
        planets={ planet={
          300={ name={ key="NAME_EARTH" } owner=1 solar_system=100 colony=400 planet_class="pc_continental" planet_size=18 deposits={ "d_energy_1" } }
          301={ name="Luna" owner=1 solar_system=100 planet_class="pc_barren" planet_size=10 }
        } }
        colony={ 400={ planet=300 population=25 stability=75 building="building_capital" building="building_lab" district="district_city" unemployment=1 } }
        fleet={ 500={ name="First Fleet" owner=1 solar_system=100 military_power={{fleetPower}} ships={ 600 601 } role="military" } }
        ships={ 600={ name="ISS One" owner=1 fleet=500 solar_system=100 design=12 ship_size="corvette" military_power=50 } }
        starbase_mgr={ starbases={ 700={ name="Sol Base" owner=1 system=100 level="starbase_level_starport" module="shipyard" } } }
        leaders={ 800={ name={ full_names={ key="LEADER_TEST" literal=yes } } country=1 class="scientist" level=3 trait="leader_trait_one" } }
        war={ 900={ name="Border War" start_date="2249.01.01" attacker=1 defender=2 war_goal="wg_conquest" } }
        situations={ 1000={ name="Test Situation" owner=1 type="test" stage=2 progress=0.5 } }
        megastructures={ 1100={ name="Test Megastructure" owner=1 system=100 type="gateway" stage=1 progress=0.2 } }
        archaeological_sites={ 1200={ name="Test Site" owner=1 system=100 type="site" stage=2 } }
        astral_rifts={ 1300={ name="Test Rift" owner=1 system=100 type="rift" progress=0.4 } }
        federation={ 1400={ name="Test Federation" member=1 member=2 } }
        galactic_community={ member=1 member=2 }
        galaxy={ shape="elliptical" }
        """;

    private static async Task CreateSaveAsync(string path, string gamestate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("gamestate", CompressionLevel.Fastest);
        await using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        await writer.WriteAsync(gamestate);
    }

    private static string TemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "stellaris-index-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
