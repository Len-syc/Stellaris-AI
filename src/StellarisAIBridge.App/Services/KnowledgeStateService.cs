using System.IO;
using StellarisAIBridge.App.Models;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.App.Services;

/// <summary>
/// Owns the Galactic Codex read model and validates its external local modules.
/// It deliberately does not expose filesystem locations to WebView content.
/// </summary>
public sealed class KnowledgeStateService
{
    private readonly IBridgeSettingsStore _settings;
    private TechnologyTreeLocation _technologyTree = TechnologyTreeLocation.Unavailable("科技树模块尚未检查。");

    public KnowledgeState Current { get; private set; } = new(
        "银河规则档案库",
        "本地规则与工具模块",
        "正在检查本地档案模块…",
        []);

    public event EventHandler<KnowledgeState>? StateChanged;

    public KnowledgeStateService(IBridgeSettingsStore settings)
    {
        _settings = settings;
        Refresh();
    }

    public Task RefreshAsync()
    {
        Refresh();
        return Task.CompletedTask;
    }

    internal TechnologyTreeLocation GetTechnologyTreeLocation() => _technologyTree;

    private void Refresh()
    {
        _technologyTree = ResolveTechnologyTree(_settings.Current.TechnologyTreeRoot);
        var module = new KnowledgeModuleState(
            "technology-tree",
            "科技树",
            "Stellaris 4.3.5 · Cetus",
            "浏览本地科技前置、研究说明与已研究标记。进入模块后才会加载完整科技树。",
            _technologyTree.IsAvailable,
            _technologyTree.Message);

        Current = new KnowledgeState(
            "银河规则档案库",
            "本地规则与工具模块",
            _technologyTree.IsAvailable ? "本地档案链路已就绪" : "科技树模块暂不可用",
            [module]);
        StateChanged?.Invoke(this, Current);
    }

    internal static TechnologyTreeLocation ResolveTechnologyTree(string? configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot))
            return TechnologyTreeLocation.Unavailable("未配置科技树目录。");

        try
        {
            var root = configuredRoot.Trim();
            if (!Path.IsPathRooted(root))
                return TechnologyTreeLocation.Unavailable("科技树路径必须是本地绝对目录。");

            var fullRoot = Path.GetFullPath(root);
            if (!Directory.Exists(fullRoot))
                return TechnologyTreeLocation.Unavailable("未找到配置的科技树目录。");

            var entryPath = Path.Combine(fullRoot, "index.html");
            if (!File.Exists(entryPath))
                return TechnologyTreeLocation.Unavailable("科技树目录中缺少 index.html。");

            return new TechnologyTreeLocation(fullRoot, entryPath, true, "本地科技树已就绪");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return TechnologyTreeLocation.Unavailable("无法读取科技树目录。");
        }
    }
}

internal sealed record TechnologyTreeLocation(string? RootPath, string? EntryPath, bool IsAvailable, string Message)
{
    public static TechnologyTreeLocation Unavailable(string message) => new(null, null, false, message);
}
