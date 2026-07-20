using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using StellarisAIBridge.App.Models;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.App.Services;

/// <summary>
/// Per-view WebView2 session for the Galactic Codex. The first-party archive page has a narrow
/// JSON bridge; the embedded local technology tree is a separate origin and never gets that bridge.
/// </summary>
public sealed class KnowledgeWebSession : IDisposable
{
    public const string HostName = "stellaris-knowledge.local";
    public const string TechnologyTreeHostName = "stellaris-tech-tree.local";
    public const string StartUri = "https://stellaris-knowledge.local/index.html";
    private const string TechnologyTreeStartUri = "https://stellaris-tech-tree.local/index.html";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly KnowledgeStateService _knowledge;
    private readonly RuntimePaths _paths;
    private WebView2? _webView;
    private Dispatcher? _dispatcher;
    private CoreWebView2Environment? _environment;
    private bool _documentReady;
    private bool _isTechnologyTreeActive;
    private bool _disposed;

    public event EventHandler<bool>? TechnologyTreeModeChanged;
    public event EventHandler<string>? Failed;

    public KnowledgeWebSession(KnowledgeStateService knowledge, RuntimePaths paths)
    {
        _knowledge = knowledge;
        _paths = paths;
    }

    public async Task<KnowledgeWebStartResult> InitializeAsync(WebView2 webView, Dispatcher dispatcher)
    {
        ThrowIfDisposed();
        if (_webView is not null) return KnowledgeWebStartResult.Ready;
        if (!IsRuntimeAvailable()) return KnowledgeWebStartResult.RuntimeMissing;

        var webRoot = Path.Combine(AppContext.BaseDirectory, "WebKnowledge");
        if (!Directory.Exists(webRoot)) return new KnowledgeWebStartResult(false, false, $"未找到银河档案资源：{webRoot}");

        try
        {
            Directory.CreateDirectory(Path.Combine(_paths.Root, "webview2"));
            _environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_paths.Root, "webview2")).ConfigureAwait(true);
            await webView.EnsureCoreWebView2Async(_environment).ConfigureAwait(true);
            ThrowIfDisposed();
            var core = webView.CoreWebView2;
            Configure(core, webRoot);
            ConfigureTechnologyTreeMapping(core, _knowledge.GetTechnologyTreeLocation());
            _webView = webView;
            _dispatcher = dispatcher;
            _knowledge.StateChanged += OnKnowledgeStateChanged;
            core.Navigate(StartUri);
            return KnowledgeWebStartResult.Ready;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return KnowledgeWebStartResult.RuntimeMissing;
        }
        catch (Exception exception)
        {
            Dispose();
            return new KnowledgeWebStartResult(false, false, $"银河档案初始化失败：{exception.Message}");
        }
    }

    public Task ReloadAsync()
    {
        if (_webView?.CoreWebView2 is null) return Task.CompletedTask;
        _documentReady = false;
        _webView.CoreWebView2.Reload();
        return Task.CompletedTask;
    }

    public Task ReturnToLibraryAsync()
    {
        if (_webView?.CoreWebView2 is not { } core) return Task.CompletedTask;
        _documentReady = false;
        core.Navigate(StartUri);
        return Task.CompletedTask;
    }

    private static bool IsRuntimeAvailable()
    {
        try { return !string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch (WebView2RuntimeNotFoundException) { return false; }
    }

    private void Configure(CoreWebView2 core, string webRoot)
    {
        core.Settings.IsWebMessageEnabled = true;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.SetVirtualHostNameToFolderMapping(HostName, webRoot, CoreWebView2HostResourceAccessKind.DenyCors);
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.WebResourceRequested += OnWebResourceRequested;
        core.NewWindowRequested += OnNewWindowRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.PermissionRequested += OnPermissionRequested;
        core.ProcessFailed += OnProcessFailed;
    }

    private static void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args) => args.Handled = true;

    private static void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args) => args.Cancel = true;

    private static void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs args)
    {
        args.State = CoreWebView2PermissionState.Deny;
        args.SavesInProfile = false;
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args) =>
        Failed?.Invoke(this, "浏览器进程意外退出。请重新加载银河档案。");

    private static void ConfigureTechnologyTreeMapping(CoreWebView2 core, TechnologyTreeLocation location)
    {
        if (location.IsAvailable && location.RootPath is not null)
            core.SetVirtualHostNameToFolderMapping(TechnologyTreeHostName, location.RootPath, CoreWebView2HostResourceAccessKind.DenyCors);
        else
            core.ClearVirtualHostNameToFolderMapping(TechnologyTreeHostName);
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (IsAllowedLocalUri(args.Request.Uri)) return;
        args.Response = _environment?.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "Content-Type: text/plain");
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!IsAllowedLocalUri(args.Uri))
        {
            args.Cancel = true;
            return;
        }

        _documentReady = false;
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        var isTechnologyTree = _webView?.CoreWebView2 is { Source: { } source } && IsTechnologyTreeUri(source);
        if (_isTechnologyTreeActive == isTechnologyTree) return;

        _isTechnologyTreeActive = isTechnologyTree;
        TechnologyTreeModeChanged?.Invoke(this, isTechnologyTree);
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!KnowledgeWebProtocol.IsTrustedSource(args.Source)) return;
        if (!KnowledgeWebProtocol.TryReadRequest(args.WebMessageAsJson, out var request, out var error))
        {
            PostError(error);
            return;
        }

        try
        {
            switch (request.Type)
            {
                case "knowledge.ready":
                    _documentReady = false;
                    await _knowledge.RefreshAsync().ConfigureAwait(true);
                    ConfigureTechnologyTreeMapping(_webView!.CoreWebView2, _knowledge.GetTechnologyTreeLocation());
                    _documentReady = true;
                    PostState(_knowledge.Current, request.Id);
                    break;
                case "knowledge.openTechnologyTree":
                    await OpenTechnologyTreeAsync(request.Id).ConfigureAwait(true);
                    break;
                case "knowledge.backToLibrary":
                    await ReturnToLibraryAsync().ConfigureAwait(true);
                    break;
            }
        }
        catch (Exception exception)
        {
            PostError(exception.Message, request.Id);
        }
    }

    private async Task OpenTechnologyTreeAsync(string? requestId)
    {
        await _knowledge.RefreshAsync().ConfigureAwait(true);
        var location = _knowledge.GetTechnologyTreeLocation();
        if (!location.IsAvailable)
        {
            PostState(_knowledge.Current, requestId);
            PostError(location.Message, requestId);
            return;
        }

        var core = _webView?.CoreWebView2 ?? throw new InvalidOperationException("银河档案浏览器尚未准备就绪。");
        ConfigureTechnologyTreeMapping(core, location);
        _documentReady = false;
        core.Navigate(TechnologyTreeStartUri);
    }

    private void OnKnowledgeStateChanged(object? sender, KnowledgeState state)
    {
        if (!_documentReady || _dispatcher is null || _dispatcher.HasShutdownStarted || _isTechnologyTreeActive) return;
        _ = _dispatcher.InvokeAsync(() => PostState(state));
    }

    private void PostState(KnowledgeState state, string? requestId = null) =>
        Post(new KnowledgeWebMessage(1, requestId, "knowledge.state", state, null));

    private void PostError(string message, string? requestId = null) =>
        Post(new KnowledgeWebMessage(1, requestId, "knowledge.error", null, message));

    private void Post(KnowledgeWebMessage message)
    {
        if (!_documentReady && message.Type != "knowledge.error") return;
        _webView?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    private static bool IsAllowedLocalUri(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var target)
        && string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && (string.Equals(target.Host, HostName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(target.Host, TechnologyTreeHostName, StringComparison.OrdinalIgnoreCase));

    private static bool IsTechnologyTreeUri(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var target)
        && string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(target.Host, TechnologyTreeHostName, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _knowledge.StateChanged -= OnKnowledgeStateChanged;
        if (_webView?.CoreWebView2 is { } core)
        {
            core.WebMessageReceived -= OnWebMessageReceived;
            core.NavigationStarting -= OnNavigationStarting;
            core.NavigationCompleted -= OnNavigationCompleted;
            core.WebResourceRequested -= OnWebResourceRequested;
            core.NewWindowRequested -= OnNewWindowRequested;
            core.DownloadStarting -= OnDownloadStarting;
            core.PermissionRequested -= OnPermissionRequested;
            core.ProcessFailed -= OnProcessFailed;
            core.ClearVirtualHostNameToFolderMapping(HostName);
            core.ClearVirtualHostNameToFolderMapping(TechnologyTreeHostName);
        }
        _webView = null;
        _dispatcher = null;
        _environment = null;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed record KnowledgeWebMessage(int V, string? Id, string Type, object? Payload, string? Error);
}

public sealed record KnowledgeWebStartResult(bool IsReady, bool IsRuntimeMissing, string? Error)
{
    public static KnowledgeWebStartResult Ready { get; } = new(true, false, null);
    public static KnowledgeWebStartResult RuntimeMissing { get; } = new(false, true, null);
}

internal sealed record KnowledgeWebRequest(int V, string? Id, string Type, JsonElement Payload);

internal static class KnowledgeWebProtocol
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> SupportedTypes = new(StringComparer.Ordinal)
    {
        "knowledge.ready", "knowledge.openTechnologyTree", "knowledge.backToLibrary"
    };

    public static bool IsTrustedSource(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, KnowledgeWebSession.HostName, StringComparison.OrdinalIgnoreCase);

    public static bool TryReadRequest(string json, out KnowledgeWebRequest request, out string error)
    {
        request = default!;
        error = "档案库消息格式无效。";
        try
        {
            var parsed = JsonSerializer.Deserialize<KnowledgeWebRequest>(json, Json);
            if (parsed is null || parsed.V != 1)
            {
                error = "档案库消息版本无效。";
                return false;
            }
            if (!SupportedTypes.Contains(parsed.Type))
            {
                error = "不支持的档案库命令。";
                return false;
            }
            request = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
