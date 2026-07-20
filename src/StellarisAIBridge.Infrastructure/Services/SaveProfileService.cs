using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.Infrastructure.Services;

/// <summary>
/// Keeps the player's Stellaris save folders as the canonical campaign boundary.
/// Original .sav files are only enumerated; bridge outputs live in a separate local archive.
/// </summary>
public sealed class SaveProfileService : ISaveProfileService, IDisposable
{
    public static string DefaultSaveGamesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Paradox Interactive", "Stellaris", "save games");
    public const string DefaultArchiveRoot = @"D:\Stellari";
    private const long MaxMetaBytes = 256 * 1024;
    private static readonly Regex DateInSaveName = new(@"(?:^|_)(?<date>\d{1,4}\.\d{1,2}\.\d{1,2})(?:$|\.)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SnapshotName = new(@"^snapshot-(?<date>\d{4}\.\d{2}\.\d{2})-(?<sequence>\d+)\.json$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex CountryNameInMeta = new(
        @"(?m)^\s*name\s*=\s*""(?<name>(?:\\.|[^""\\])*)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly RuntimePaths _paths;
    private readonly IStellarisSaveIndexer _indexer;
    private readonly bool _ownsIndexer;
    private readonly IBridgeSettingsStore? _settings;
    private string _saveGamesRoot;
    private readonly string _archiveRoot;
    private string? _activeProfileId;
    private IReadOnlyList<SaveProfile> _profiles = [];
    private readonly CancellationTokenSource _lifetime = new();
    private FileSystemWatcher? _activeSaveWatcher;
    private Timer? _watchDebounce;

    public SaveProfileService(RuntimePaths paths, IBridgeSettingsStore settings, ISavePreviewService preview, IStellarisSaveIndexer? indexer = null)
        : this(paths, settings.Current.SaveGamesRoot, preview: preview, indexer: indexer)
    {
        _settings = settings;
    }

    public SaveProfileService(
        RuntimePaths paths,
        IBridgeSettingsStore settings,
        string saveGamesRoot,
        string archiveRoot,
        ISavePreviewService? preview = null,
        IStellarisSaveIndexer? indexer = null)
        : this(paths, saveGamesRoot, archiveRoot, preview, indexer)
    {
        _settings = settings;
    }

    public SaveProfileService(
        RuntimePaths paths,
        string? saveGamesRoot = null,
        string? archiveRoot = null,
        ISavePreviewService? preview = null,
        IStellarisSaveIndexer? indexer = null)
    {
        _paths = paths;
        _ = preview;
        _indexer = indexer ?? new StellarisSaveIndexer();
        _ownsIndexer = indexer is null;
        _saveGamesRoot = NormalizeRoot(saveGamesRoot, allowDefault: true);
        _archiveRoot = string.IsNullOrWhiteSpace(archiveRoot) ? DefaultArchiveRoot : Path.GetFullPath(archiveRoot);
    }

    public string SaveGamesRoot => _saveGamesRoot;
    public string ArchiveRoot => _archiveRoot;
    public SaveProfile? ActiveProfile { get; private set; }
    public event EventHandler<SaveProfile?>? ActiveProfileChanged;
    public event EventHandler<SaveDashboardSnapshot>? DashboardSnapshotUpdated;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_paths.Root);
            _activeProfileId = await ReadActiveProfileIdAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        await ScanAsync(cancellationToken).ConfigureAwait(false);
        ConfigureActiveSaveWatcher();
        if (ActiveProfile is not null) QueueActiveSaveParse();
    }

    public async Task UpdateSaveGamesRootAsync(string saveGamesRoot, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeRoot(saveGamesRoot, allowDefault: false);
        if (!Directory.Exists(normalized)) throw new DirectoryNotFoundException($"Save games directory was not found: {normalized}");

        SaveProfile? previous;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (string.Equals(_saveGamesRoot, normalized, StringComparison.OrdinalIgnoreCase)) return;
            previous = ActiveProfile;
            _saveGamesRoot = normalized;
            _activeProfileId = null;
            ActiveProfile = null;
            _profiles = [];
            await WriteActiveProfileIdAsync(null, cancellationToken).ConfigureAwait(false);
            if (_settings is not null)
            {
                _settings.Current.SaveGamesRoot = normalized;
                await _settings.SaveAsync(_settings.Current, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }

        if (previous is not null) ActiveProfileChanged?.Invoke(this, null);
        ConfigureActiveSaveWatcher();
    }

    public async Task<IReadOnlyList<SaveProfile>> ScanAsync(CancellationToken cancellationToken = default)
    {
        SaveProfile? previous;
        SaveProfile? current;
        IReadOnlyList<SaveProfile> profiles;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            previous = ActiveProfile;
            profiles = await ScanCoreAsync(cancellationToken).ConfigureAwait(false);
            _profiles = profiles;
            current = profiles.FirstOrDefault(profile => string.Equals(profile.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase));
            if (_activeProfileId is not null && current is null)
            {
                _activeProfileId = null;
                await WriteActiveProfileIdAsync(null, cancellationToken).ConfigureAwait(false);
            }
            ActiveProfile = current;
        }
        finally
        {
            _gate.Release();
        }

        if (!SameProfileContext(previous, current)) ActiveProfileChanged?.Invoke(this, current);
        ConfigureActiveSaveWatcher();
        return profiles;
    }

    public async Task<SaveProfile?> ActivateAsync(string profileId, CancellationToken cancellationToken = default)
    {
        var profiles = await ScanAsync(cancellationToken).ConfigureAwait(false);
        var selected = profiles.FirstOrDefault(profile => string.Equals(profile.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (selected is null) return null;

        SaveProfile? previous;
        SaveProfile? active;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            previous = ActiveProfile;
            _activeProfileId = selected.Id;
            await WriteActiveProfileIdAsync(_activeProfileId, cancellationToken).ConfigureAwait(false);
            _profiles = _profiles.Select(profile => profile with { IsActive = string.Equals(profile.Id, selected.Id, StringComparison.OrdinalIgnoreCase) }).ToArray();
            active = _profiles.First(profile => profile.IsActive);
            ActiveProfile = active;
        }
        finally
        {
            _gate.Release();
        }

        if (!SameProfileContext(previous, active)) ActiveProfileChanged?.Invoke(this, active);
        ConfigureActiveSaveWatcher();
        QueueActiveSaveParse();
        return active;
    }

    public async Task<SaveParseResult> ParseAndArchiveAsync(string profileId, string saveFilePath, CancellationToken cancellationToken = default)
    {
        var profile = (await ScanAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => string.Equals(item.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null) throw new InvalidOperationException("所选存档已不存在，请刷新目录后重试。");

        var sourcePath = Path.GetFullPath(saveFilePath);
        var save = profile.SaveFiles.FirstOrDefault(item => string.Equals(item.AbsolutePath, sourcePath, StringComparison.OrdinalIgnoreCase));
        if (save is null) throw new InvalidOperationException("所选保存点不属于当前存档文件夹。");

        var indexed = await _indexer.IndexAsync(
            profile.Id,
            profile.ArchiveDirectory,
            save.AbsolutePath,
            _settings?.Current.SaveIndexRetentionCount ?? 5,
            cancellationToken).ConfigureAwait(false);
        var preview = indexed.Preview;
        var parsed = indexed.DashboardSnapshot;
        var accepted = AcceptsCampaign(profile, parsed);
        if (!accepted)
        {
            parsed = parsed with
            {
                IsAccepted = false,
                Warnings = parsed.Warnings.Concat(["存档 campaignId 与当前 profile / SAIB2 绑定未获确认；该全量快照不会合并到 Dashboard。"]).ToArray()
            };
        }
        Directory.CreateDirectory(profile.ParseDirectory);
        var reportPath = Path.Combine(profile.ParseDirectory, $"{Path.GetFileNameWithoutExtension(save.FileName)}.parse.json");
        var dashboardPath = Path.Combine(profile.ParseDirectory, $"{Path.GetFileNameWithoutExtension(save.FileName)}.dashboard.json");
        var parseInfo = preview.ParseInfo
            .Where(item => !string.Equals(item.Key, "cache_path", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        await WriteJsonAsync(reportPath, new
        {
            source = new
            {
                profile_id = profile.Id,
                file_name = save.FileName,
                absolute_path = save.AbsolutePath,
                bytes = save.LengthBytes,
                last_write_time = save.LastWriteTime
            },
            parsed_at = DateTimeOffset.UtcNow,
            game_date = preview.Date,
            player_country_id = preview.PlayerCountryId,
            country_count = preview.CountryCount,
            readable_ai_count = preview.ReadableAiCount,
            uid_ready_count = preview.UidReadyCount,
            uid_missing_count = preview.UidMissingCount,
            actionable = preview.Actionable,
            parse_info = parseInfo,
            warnings = preview.Warnings,
            dashboard_snapshot = parsed,
            index = indexed.IndexInfo
        }, cancellationToken).ConfigureAwait(false);
        await WriteJsonAsync(dashboardPath, parsed, cancellationToken).ConfigureAwait(false);
        if (parsed.IsAccepted && ActiveProfile is { Id: var activeId } && string.Equals(activeId, profile.Id, StringComparison.OrdinalIgnoreCase))
            DashboardSnapshotUpdated?.Invoke(this, parsed);
        return new SaveParseResult(preview, reportPath, parsed, indexed.IndexInfo);
    }

    public async Task<SaveIndexInfo> GetIndexStatusAsync(string profileId, CancellationToken cancellationToken = default)
    {
        var profile = (await ScanAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Id, profileId, StringComparison.OrdinalIgnoreCase));
        return profile is null
            ? new SaveIndexInfo(SaveIndexState.Missing, StellarisSaveIndexer.ParserVersion, null, [], DateTimeOffset.UtcNow, "Save profile was not found.")
            : await _indexer.GetStatusAsync(profile.ArchiveDirectory, cancellationToken).ConfigureAwait(false);
    }

    public async Task PruneSaveIndexesAsync(CancellationToken cancellationToken = default)
    {
        var retentionCount = _settings?.Current.SaveIndexRetentionCount ?? 5;
        foreach (var profile in await ScanAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _indexer.PruneAsync(profile.ArchiveDirectory, retentionCount, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SaveProfile?> SyncGameLogAsync(string profileId, SaveLogBinding binding, CancellationToken cancellationToken = default)
    {
        var profile = (await ScanAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => string.Equals(item.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null) return null;

        Directory.CreateDirectory(profile.ArchiveDirectory);
        await WriteJsonAsync(Path.Combine(profile.ArchiveDirectory, "binding.json"), binding with { ProfileId = profile.Id }, cancellationToken).ConfigureAwait(false);
        return (await ScanAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => string.Equals(item.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<SaveCampaignBinding> ConfirmCampaignBindingAsync(string profileId, string campaignId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(campaignId)) throw new ArgumentException("campaignId 不能为空。", nameof(campaignId));
        var profile = (await ScanAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => string.Equals(item.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("所选存档已不存在，请刷新目录后重试。");
        if (profile.LogBinding is { ObservedCampaignId: { Length: > 0 } observed }
            && !string.Equals(observed, campaignId, StringComparison.Ordinal))
            throw new InvalidOperationException("确认的 campaignId 与当前 SAIB2 game.log 绑定不一致。");

        var binding = new SaveCampaignBinding(profile.Id, campaignId.Trim(), DateTimeOffset.UtcNow);
        Directory.CreateDirectory(profile.ArchiveDirectory);
        await WriteJsonAsync(Path.Combine(profile.ArchiveDirectory, "campaign-binding.json"), binding, cancellationToken).ConfigureAwait(false);
        await ScanAsync(cancellationToken).ConfigureAwait(false);
        if (profile.LatestSave is { } latest) await ParseAndArchiveAsync(profile.Id, latest.AbsolutePath, cancellationToken).ConfigureAwait(false);
        return binding;
    }

    public async Task<SaveDashboardSnapshot?> GetLatestDashboardSnapshotAsync(string profileId, CancellationToken cancellationToken = default)
    {
        var profile = (await ScanAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => string.Equals(item.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null || !Directory.Exists(profile.ParseDirectory)) return null;
        foreach (var file in new DirectoryInfo(profile.ParseDirectory).EnumerateFiles("*.dashboard.json", SearchOption.TopDirectoryOnly).OrderByDescending(item => item.LastWriteTimeUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var stream = OpenJsonRead(file.FullName);
                var snapshot = await JsonSerializer.DeserializeAsync<SaveDashboardSnapshot>(stream, Json, cancellationToken).ConfigureAwait(false);
                if (snapshot is not null && snapshot.IsAccepted && AcceptsCampaign(profile, snapshot)) return snapshot;
            }
            catch (JsonException) { }
        }
        return null;
    }

    public async Task StoreSnapshotAsync(string profileId, string sessionId, int sequence, string gameDate, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken = default)
    {
        var profile = (await ScanAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => string.Equals(item.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null) return;

        Directory.CreateDirectory(profile.SnapshotDirectory);
        var safeDate = Regex.Replace(gameDate, @"[^0-9.]", "_");
        var path = Path.Combine(profile.SnapshotDirectory, $"snapshot-{safeDate}-{sequence}.json");
        var record = new
        {
            source = "stellaris-ai-bridge",
            profile_id = profile.Id,
            session_id = sessionId,
            sequence,
            game_date = gameDate,
            created_at = DateTimeOffset.UtcNow,
            payload
        };
        await WriteJsonAsync(path, record, cancellationToken).ConfigureAwait(false);
        await PruneSnapshotsAsync(profile.SnapshotDirectory, _settings?.Current.SnapshotRetentionCount ?? 10, cancellationToken).ConfigureAwait(false);
        await ScanAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task PruneSnapshotsAsync(string snapshotDirectory, int retentionCount, CancellationToken cancellationToken)
    {
        var files = new DirectoryInfo(snapshotDirectory)
            .EnumerateFiles("snapshot-*.json", SearchOption.TopDirectoryOnly)
            .Select(file => new
            {
                File = file,
                Sequence = SnapshotName.Match(file.Name) is { Success: true } match
                    && int.TryParse(match.Groups["sequence"].Value, out var sequence)
                        ? sequence
                        : int.MinValue
            })
            .OrderBy(item => item.File.CreationTimeUtc)
            .ThenBy(item => item.Sequence)
            .ThenBy(item => item.File.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var item in files.Take(Math.Max(0, files.Length - Math.Clamp(retentionCount, 1, 100))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            item.File.Delete();
        }
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<SaveProfile>> ScanCoreAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(SaveGamesRoot)) return [];

        var profiles = new List<SaveProfile>();
        foreach (var path in Directory.EnumerateDirectories(SaveGamesRoot, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            profiles.Add(await BuildProfileAsync(path, cancellationToken).ConfigureAwait(false));
        }

        return profiles
            .OrderByDescending(profile => string.Equals(profile.Id, _activeProfileId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(profile => profile.LastModified)
            .ToArray();
    }

    private async Task<SaveProfile> BuildProfileAsync(string directory, CancellationToken cancellationToken)
    {
        var info = new DirectoryInfo(directory);
        var archiveDirectory = Path.Combine(ArchiveRoot, info.Name);
        var parseDirectory = Path.Combine(archiveDirectory, "parsed");
        var snapshotDirectory = Path.Combine(archiveDirectory, "snapshots");
        try
        {
            var saves = info.EnumerateFiles("*.sav", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => new SaveFileEntry(file.Name, file.FullName, ParseGameDate(file.Name), file.Length, new DateTimeOffset(file.LastWriteTimeUtc)))
                .ToArray();
            var countryName = saves.Length > 0
                ? await ReadCountryNameAsync(saves[0].AbsolutePath, cancellationToken).ConfigureAwait(false)
                : null;
            var snapshots = await ReadSnapshotsAsync(snapshotDirectory, info.Name, cancellationToken).ConfigureAwait(false);
            var binding = await ReadBindingAsync(Path.Combine(archiveDirectory, "binding.json"), cancellationToken).ConfigureAwait(false);
            var campaignBinding = await ReadCampaignBindingAsync(Path.Combine(archiveDirectory, "campaign-binding.json"), cancellationToken).ConfigureAwait(false);
            var status = ResolveStatus(saves, snapshots, binding, campaignBinding, info.Exists);
            return new SaveProfile(
                info.Name,
                info.Name,
                info.FullName,
                archiveDirectory,
                parseDirectory,
                snapshotDirectory,
                saves,
                snapshots,
                new DateTimeOffset(info.LastWriteTimeUtc),
                binding,
                status,
                string.Equals(info.Name, _activeProfileId, StringComparison.OrdinalIgnoreCase),
                null,
                campaignBinding,
                countryName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SaveProfile(info.Name, info.Name, info.FullName, archiveDirectory, parseDirectory, snapshotDirectory, [], [], new DateTimeOffset(info.LastWriteTimeUtc), null, SaveLogBindingStatus.Unavailable, string.Equals(info.Name, _activeProfileId, StringComparison.OrdinalIgnoreCase), exception.Message);
        }
    }

    private static async Task<string?> ReadCountryNameAsync(string savePath, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = ZipFile.OpenRead(savePath);
            var meta = archive.Entries.FirstOrDefault(entry =>
                string.Equals(entry.FullName.Replace('\\', '/').TrimStart('/'), "meta", StringComparison.OrdinalIgnoreCase));
            if (meta is null || meta.Length <= 0 || meta.Length > MaxMetaBytes) return null;

            await using var stream = meta.Open();
            using var reader = new StreamReader(
                stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: false);
            var contents = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            var match = CountryNameInMeta.Match(contents);
            if (!match.Success) return null;
            var name = UnescapeMetaString(match.Groups["name"].Value).Trim();
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or DecoderFallbackException)
        {
            return null;
        }
    }

    private static string UnescapeMetaString(string value)
    {
        if (!value.Contains('\\')) return value;
        var builder = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (current != '\\' || index + 1 >= value.Length)
            {
                builder.Append(current);
                continue;
            }

            var escaped = value[++index];
            builder.Append(escaped switch
            {
                '"' => '"',
                '\\' => '\\',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                _ => escaped
            });
        }
        return builder.ToString();
    }

    private static SaveSnapshotEntry ParseSnapshot(FileInfo file)
    {
        var match = SnapshotName.Match(file.Name);
        return new SaveSnapshotEntry(
            file.Name,
            file.FullName,
            match.Success ? match.Groups["date"].Value : null,
            match.Success && int.TryParse(match.Groups["sequence"].Value, out var sequence) ? sequence : null,
            new DateTimeOffset(file.LastWriteTimeUtc));
    }

    private static async Task<SaveSnapshotEntry[]> ReadSnapshotsAsync(string snapshotDirectory, string profileId, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(snapshotDirectory)) return [];

        var snapshots = new List<SaveSnapshotEntry>();
        foreach (var file in new DirectoryInfo(snapshotDirectory).EnumerateFiles("snapshot-*.json", SearchOption.TopDirectoryOnly).OrderByDescending(file => file.LastWriteTimeUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var stream = OpenJsonRead(file.FullName);
                var header = await JsonSerializer.DeserializeAsync<SnapshotArchiveHeader>(stream, Json, cancellationToken).ConfigureAwait(false);
                if (string.Equals(header?.ProfileId, profileId, StringComparison.OrdinalIgnoreCase)) snapshots.Add(ParseSnapshot(file));
            }
            catch (JsonException) { }
        }
        return snapshots.ToArray();
    }

    private static string? ParseGameDate(string fileName)
    {
        var match = DateInSaveName.Match(Path.GetFileNameWithoutExtension(fileName));
        if (!match.Success) return null;
        try { return GameDate.Parse(match.Groups["date"].Value).ToString(); }
        catch (FormatException) { return null; }
    }

    private static SaveLogBindingStatus ResolveStatus(SaveFileEntry[] saves, SaveSnapshotEntry[] snapshots, SaveLogBinding? binding, SaveCampaignBinding? campaignBinding, bool directoryExists)
    {
        if (!directoryExists || saves.Length == 0) return SaveLogBindingStatus.Unavailable;
        if (binding is null) return SaveLogBindingStatus.WaitingForLog;
        if (!binding.LiveProtocolSeen) return SaveLogBindingStatus.WaitingForLog;
        var confirmed = campaignBinding is not null
            ? string.Equals(campaignBinding.ProfileId, binding.ProfileId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(campaignBinding.CampaignId, binding.ObservedCampaignId, StringComparison.OrdinalIgnoreCase)
            : string.Equals(binding.ProfileId, binding.ObservedCampaignId, StringComparison.OrdinalIgnoreCase);
        if (!confirmed) return SaveLogBindingStatus.Mismatch;
        return snapshots.Length == 0 ? SaveLogBindingStatus.WaitingForSnapshot : SaveLogBindingStatus.Bound;
    }

    private async Task<string?> ReadActiveProfileIdAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_paths.ActiveSavePath)) return null;
        try
        {
            await using var stream = OpenJsonRead(_paths.ActiveSavePath);
            return (await JsonSerializer.DeserializeAsync<ActiveSaveState>(stream, Json, cancellationToken).ConfigureAwait(false))?.ProfileId;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Task WriteActiveProfileIdAsync(string? profileId, CancellationToken cancellationToken) => WriteJsonAsync(_paths.ActiveSavePath, new ActiveSaveState(profileId), cancellationToken);

    private static async Task<SaveLogBinding?> ReadBindingAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = OpenJsonRead(path);
            return await JsonSerializer.DeserializeAsync<SaveLogBinding>(stream, Json, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<SaveCampaignBinding?> ReadCampaignBindingAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = OpenJsonRead(path);
            return await JsonSerializer.DeserializeAsync<SaveCampaignBinding>(stream, Json, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool AcceptsCampaign(SaveProfile profile, SaveDashboardSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.CampaignId))
            return profile.CampaignBinding is not null || profile.LogBinding is null;
        if (profile.CampaignBinding is { } confirmed)
            return string.Equals(confirmed.CampaignId, snapshot.CampaignId, StringComparison.OrdinalIgnoreCase);
        return string.Equals(profile.Id, snapshot.CampaignId, StringComparison.OrdinalIgnoreCase)
            && (profile.LogBinding is null || string.Equals(profile.LogBinding.ObservedCampaignId, snapshot.CampaignId, StringComparison.OrdinalIgnoreCase));
    }

    private void ConfigureActiveSaveWatcher()
    {
        _activeSaveWatcher?.Dispose();
        _activeSaveWatcher = null;
        _watchDebounce?.Dispose();
        _watchDebounce = null;
        var profile = ActiveProfile;
        if (profile is null || !Directory.Exists(profile.AbsolutePath) || _lifetime.IsCancellationRequested) return;

        _watchDebounce = new Timer(static state => _ = ((SaveProfileService)state!).ParseNewestActiveSaveAsync(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _activeSaveWatcher = new FileSystemWatcher(profile.AbsolutePath, "*.sav")
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        _activeSaveWatcher.Created += (_, _) => QueueActiveSaveParse();
        _activeSaveWatcher.Changed += (_, _) => QueueActiveSaveParse();
        _activeSaveWatcher.Renamed += (_, _) => QueueActiveSaveParse();
    }

    private void QueueActiveSaveParse() => _watchDebounce?.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);

    private async Task ParseNewestActiveSaveAsync()
    {
        if (_lifetime.IsCancellationRequested) return;
        try
        {
            var profiles = await ScanAsync(_lifetime.Token).ConfigureAwait(false);
            var profile = ActiveProfile is { Id: var id }
                ? profiles.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                : null;
            if (profile?.LatestSave is not { } save) return;
            if (!await IsStableAsync(save.AbsolutePath, _lifetime.Token).ConfigureAwait(false))
            {
                QueueActiveSaveParse();
                return;
            }
            await ParseAndArchiveAsync(profile.Id, save.AbsolutePath, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
    }

    private static async Task<bool> IsStableAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var first = new FileInfo(path);
                if (!first.Exists) return false;
                var length = first.Length;
                var written = first.LastWriteTimeUtc;
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                var second = new FileInfo(path);
                if (!second.Exists || second.Length <= 0 || second.Length != length || second.LastWriteTimeUtc != written) continue;
                try
                {
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
                    using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
                    if (archive.Entries.Any(entry => string.Equals(entry.Name, "gamestate", StringComparison.OrdinalIgnoreCase))) return true;
                }
                catch (InvalidDataException) { }
            }
            return false;
        }
        catch (IOException) { return false; }
    }

    private static FileStream OpenJsonRead(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete,
        64 * 1024,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        await _fileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temporary = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, value, Json, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, true);
                    break;
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException
                    && attempt < 6)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(20 * attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            _fileGate.Release();
        }
    }

    private static bool SameProfileContext(SaveProfile? left, SaveProfile? right)
    {
        if (!string.Equals(left?.Id, right?.Id, StringComparison.OrdinalIgnoreCase)) return false;
        if (left is null || right is null) return true;
        return string.Equals(left.DisplayName, right.DisplayName, StringComparison.Ordinal)
            && string.Equals(left.ArchiveDirectory, right.ArchiveDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRoot(string? value, bool allowDefault)
    {
        var candidate = value?.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            if (!allowDefault) throw new ArgumentException("Save games directory cannot be empty.", nameof(value));
            candidate = DefaultSaveGamesRoot;
        }
        return Path.GetFullPath(candidate);
    }

    private sealed record ActiveSaveState(string? ProfileId);
    private sealed record SnapshotArchiveHeader([property: JsonPropertyName("profile_id")] string? ProfileId);

    public void Dispose()
    {
        _lifetime.Cancel();
        _activeSaveWatcher?.Dispose();
        _watchDebounce?.Dispose();
        if (_ownsIndexer && _indexer is IDisposable disposableIndexer) disposableIndexer.Dispose();
        _lifetime.Dispose();
        _fileGate.Dispose();
        _gate.Dispose();
    }
}
