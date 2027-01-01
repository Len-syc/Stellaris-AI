using System.Text.Json;
using System.Text.Json.Nodes;

namespace StellarisAIBridge.Infrastructure.Configuration;

public sealed record RuntimePaths(string Root)
{
    public string AppSettingsPath => Path.Combine(Root, "appsettings.json");
    public string LegacyConfigPath => Path.Combine(Root, "config.json");
    public string DatabasePath => Path.Combine(Root, "memory.sqlite3");
    public string AuditPath => Path.Combine(Root, "audit.jsonl");
    public string LegacyAuditPath => Path.Combine(Root, "advisor.jsonl");
    public string LegacyTestAuditPath => Path.Combine(Root, "advisor_test.jsonl");
    public string LogPath => Path.Combine(Root, "bridge.log");
    public string CredentialPath => Path.Combine(Root, "credentials.dat");
    public string CachePath => Path.Combine(Root, "cache");
    public string ActiveSavePath => Path.Combine(Root, "active-save.json");
    public string PiAgentPath => Path.Combine(Root, "pi-agent");
    public string PiWebView2Path => Path.Combine(Root, "pi-webview2");

    public static RuntimePaths Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StellarisAIBridge"));
}

public sealed class BridgeOptions
{
    public const int CurrentSchemaVersion = 4;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public bool Enabled { get; set; } = true;
    public bool NavigationCollapsed { get; set; }
    public string TechnologyTreeRoot { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Stellaris", "technology-tree");
    public string LogDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Paradox Interactive", "Stellaris", "logs");
    public string SaveGamesRoot { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Paradox Interactive", "Stellaris", "save games");
    // Empty preserves existing environment overrides and the installer's selected directory.
    public string WikiRoot { get; set; } = "";
    public double SnapshotPollSeconds { get; set; } = 0.25;
    public int SnapshotTimeoutSeconds { get; set; } = 10;
    public int SnapshotRetentionCount { get; set; } = 10;
    public int SaveIndexRetentionCount { get; set; } = 5;
    public string AdvisorHotkey { get; set; } = "Ctrl+Shift+A";
}

public interface IBridgeSettingsStore
{
    BridgeOptions Current { get; }
    Task<BridgeOptions> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(BridgeOptions options, CancellationToken cancellationToken = default);
}

public sealed class BridgeSettingsStore(RuntimePaths paths) : IBridgeSettingsStore, IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private BridgeOptions _current = new();

    public BridgeOptions Current => _current;

    public async Task<BridgeOptions> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(paths.Root);
            if (!File.Exists(paths.AppSettingsPath))
            {
                BridgeOptions imported;
                try { imported = await ImportLegacyAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
                {
                    imported = new BridgeOptions();
                }
                Normalize(imported);
                await WriteAsync(imported, cancellationToken).ConfigureAwait(false);
            }

            bool mustRewrite;
            try
            {
                var (options, schemaVersion, containsUnknownFields) = await ReadAsync(cancellationToken).ConfigureAwait(false);
                _current = options;
                mustRewrite = schemaVersion < BridgeOptions.CurrentSchemaVersion || containsUnknownFields;
            }
            catch (JsonException)
            {
                var backup = Path.Combine(paths.Root, $"appsettings.invalid-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.json");
                File.Move(paths.AppSettingsPath, backup);
                _current = new BridgeOptions();
                mustRewrite = true;
            }

            var before = JsonSerializer.Serialize(_current, Json);
            Normalize(_current);
            mustRewrite |= !string.Equals(before, JsonSerializer.Serialize(_current, Json), StringComparison.Ordinal);
            if (mustRewrite) await WriteAsync(_current, cancellationToken).ConfigureAwait(false);
            return _current;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(BridgeOptions options, CancellationToken cancellationToken = default)
    {
        Normalize(options);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAsync(options, cancellationToken).ConfigureAwait(false);
            _current = options;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<BridgeOptions> ImportLegacyAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(paths.LegacyConfigPath)) return new BridgeOptions();
        await using var stream = File.OpenRead(paths.LegacyConfigPath);
        var node = (await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false))?.AsObject();
        if (node is null) return new BridgeOptions();
        return new BridgeOptions
        {
            Enabled = Bool(node, "enabled", true),
            LogDirectory = String(node, "log_directory", new BridgeOptions().LogDirectory),
            SaveGamesRoot = String(node, "save_games_root", new BridgeOptions().SaveGamesRoot),
            SnapshotPollSeconds = Number(node, "snapshot_poll_seconds", Number(node, "log_poll_seconds", 0.25)),
            SnapshotTimeoutSeconds = Integer(node, "snapshot_timeout_seconds", 10),
            SnapshotRetentionCount = Integer(node, "snapshot_retention_count", 10),
            SaveIndexRetentionCount = Integer(node, "save_index_retention_count", 5),
            AdvisorHotkey = String(node, "advisor_hotkey", String(node, "chat_hotkey", "Ctrl+Shift+A"))
        };
    }

    private async Task WriteAsync(BridgeOptions options, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.Root);
        var temporary = paths.AppSettingsPath + ".tmp";
        await using (var stream = File.Create(temporary))
            await JsonSerializer.SerializeAsync(stream, options, Json, cancellationToken).ConfigureAwait(false);
        File.Move(temporary, paths.AppSettingsPath, true);
    }

    private async Task<(BridgeOptions Options, int SchemaVersion, bool ContainsUnknownFields)> ReadAsync(CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(paths.AppSettingsPath, cancellationToken).ConfigureAwait(false);
        var node = JsonNode.Parse(text)?.AsObject() ?? throw new JsonException("Settings root must be an object.");
        var schema = node["schemaVersion"]?.GetValue<int?>() ?? 1;
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "schemaVersion",
            "enabled",
            "navigationCollapsed",
            "technologyTreeRoot",
            "logDirectory",
            "saveGamesRoot",
            "wikiRoot",
            "snapshotPollSeconds",
            "snapshotTimeoutSeconds",
            "snapshotRetentionCount",
            "saveIndexRetentionCount",
            "advisorHotkey"
        };
        return (
            JsonSerializer.Deserialize<BridgeOptions>(text, Json) ?? new BridgeOptions(),
            schema,
            node.Any(property => !allowed.Contains(property.Key)));
    }

    private static string String(JsonObject node, string name, string fallback) =>
        node[name]?.GetValue<string>()?.Trim() is { Length: > 0 } value ? value : fallback;

    private static bool Bool(JsonObject node, string name, bool fallback) => node[name]?.GetValue<bool?>() ?? fallback;
    private static int Integer(JsonObject node, string name, int fallback) => node[name]?.GetValue<int?>() ?? fallback;
    private static double Number(JsonObject node, string name, double fallback) => node[name]?.GetValue<double?>() ?? fallback;

    private static void Normalize(BridgeOptions options)
    {
        options.SchemaVersion = BridgeOptions.CurrentSchemaVersion;
        options.LogDirectory = Required(options.LogDirectory, new BridgeOptions().LogDirectory, 1024);
        options.SaveGamesRoot = Required(options.SaveGamesRoot, new BridgeOptions().SaveGamesRoot, 1024);
        options.TechnologyTreeRoot = Required(options.TechnologyTreeRoot, new BridgeOptions().TechnologyTreeRoot, 2048);
        options.WikiRoot = options.WikiRoot?.Trim() ?? "";
        options.SnapshotPollSeconds = double.IsFinite(options.SnapshotPollSeconds)
            ? Math.Clamp(options.SnapshotPollSeconds, 0.05, 60)
            : 0.25;
        options.SnapshotTimeoutSeconds = Math.Clamp(options.SnapshotTimeoutSeconds, 1, 120);
        options.SnapshotRetentionCount = Math.Clamp(options.SnapshotRetentionCount, 1, 100);
        options.SaveIndexRetentionCount = Math.Clamp(options.SaveIndexRetentionCount, 1, 20);
        options.AdvisorHotkey = Required(options.AdvisorHotkey, "Ctrl+Shift+A", 64);
    }

    private static string Required(string? value, string fallback, int maxLength)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized)
            ? fallback
            : normalized[..Math.Min(maxLength, normalized.Length)];
    }

    public void Dispose() => _gate.Dispose();
}
