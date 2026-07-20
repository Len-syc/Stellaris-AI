using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using StellarisAIBridge.App.Models;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.App.Services;

/// <summary>Source-checked JSON bridge for the save-management WebView.</summary>
public sealed class SaveManagerWebSession : IDisposable
{
    public const string HostName = "stellaris-save-manager.local";
    public const string StartUri = "https://stellaris-save-manager.local/index.html";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SaveManagerWebStateService _saves;
    private readonly RuntimePaths _paths;
    private WebView2? _webView;
    private Dispatcher? _dispatcher;
    private CoreWebView2Environment? _environment;
    private bool _documentReady;
    private bool _disposed;

    public event EventHandler<string>? Failed;

    public SaveManagerWebSession(SaveManagerWebStateService saves, RuntimePaths paths)
    {
        _saves = saves;
        _paths = paths;
    }

    public async Task<SaveManagerWebStartResult> InitializeAsync(WebView2 webView, Dispatcher dispatcher)
    {
        ThrowIfDisposed();
        if (_webView is not null) return SaveManagerWebStartResult.Ready;
        if (!IsRuntimeAvailable()) return SaveManagerWebStartResult.RuntimeMissing;

        var webRoot = Path.Combine(AppContext.BaseDirectory, "WebSaveManager");
        if (!Directory.Exists(webRoot)) return new SaveManagerWebStartResult(false, false, $"未找到存档管理页面资源：{webRoot}");

        try
        {
            Directory.CreateDirectory(Path.Combine(_paths.Root, "webview2"));
            _environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_paths.Root, "webview2")).ConfigureAwait(true);
            await webView.EnsureCoreWebView2Async(_environment).ConfigureAwait(true);
            ThrowIfDisposed();
            Configure(webView.CoreWebView2, webRoot);
            _webView = webView;
            _dispatcher = dispatcher;
            _saves.StateChanged += OnStateChanged;
            webView.CoreWebView2.Navigate(StartUri);
            return SaveManagerWebStartResult.Ready;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return SaveManagerWebStartResult.RuntimeMissing;
        }
        catch (Exception exception)
        {
            Dispose();
            return new SaveManagerWebStartResult(false, false, $"存档管理初始化失败：{exception.Message}");
        }
    }

    public Task ReloadAsync()
    {
        if (_webView?.CoreWebView2 is null) return Task.CompletedTask;
        _documentReady = false;
        _webView.CoreWebView2.Reload();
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
        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationStarting += OnNavigationStarting;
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
        Failed?.Invoke(this, "浏览器进程意外退出。请重新加载存档管理。");

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!IsAllowedLocalUri(args.Uri)) args.Cancel = true;
        else _documentReady = false;
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!SaveManagerWebProtocol.IsTrustedSource(args.Source)) return;
        if (!SaveManagerWebProtocol.TryReadRequest(args.WebMessageAsJson, out var request, out var error))
        {
            PostError(error);
            return;
        }

        try
        {
            switch (request.Type)
            {
                case "save.ready":
                    _documentReady = false;
                    await _saves.RefreshAsync().ConfigureAwait(true);
                    _documentReady = true;
                    PostState(_saves.Current, request.Id);
                    return;
                case "save.refresh":
                    await ExecuteAsync(request.Id, _saves.RefreshAsync).ConfigureAwait(true);
                    return;
                case "save.search":
                    _saves.SetSearch(ReadString(request.Payload, "search"));
                    break;
                case "save.sort":
                    _saves.SetSortMode(ReadString(request.Payload, "sortMode"));
                    break;
                case "save.selectProfile":
                    _saves.SelectProfile(ReadString(request.Payload, "profileId"));
                    break;
                case "save.requestActivation":
                    _saves.RequestActivation();
                    break;
                case "save.confirmActivation":
                    await ExecuteAsync(request.Id, _saves.ConfirmActivationAsync).ConfigureAwait(true);
                    return;
                case "save.cancelActivation":
                    _saves.CancelActivation();
                    break;
                case "save.syncLog":
                    await ExecuteAsync(request.Id, _saves.SyncGameLogAsync).ConfigureAwait(true);
                    return;
                case "save.confirmCampaignBinding":
                    await ExecuteAsync(request.Id, _saves.ConfirmCampaignBindingAsync).ConfigureAwait(true);
                    return;
                case "save.reparse":
                    await ExecuteAsync(request.Id, _saves.ReparseAsync).ConfigureAwait(true);
                    return;
                case "save.setRoot":
                    _saves.SetSaveGamesRoot(ReadString(request.Payload, "root"));
                    break;
                case "save.browseRoot":
                    _saves.BrowseSaveGamesRoot();
                    break;
                case "save.applyRoot":
                    await ExecuteAsync(request.Id, _saves.ApplySaveGamesRootAsync).ConfigureAwait(true);
                    return;
                case "save.openDirectory":
                    _saves.OpenDirectory(ReadString(request.Payload, "target"));
                    break;
                default:
                    throw new InvalidOperationException("不支持的存档管理命令。");
            }
            PostState(_saves.Current, request.Id);
        }
        catch (Exception exception)
        {
            PostError(exception.Message, request.Id);
        }
    }

    private async Task ExecuteAsync(string? requestId, Func<Task> action)
    {
        PostBusy(true, requestId);
        try
        {
            await action().ConfigureAwait(true);
            PostState(_saves.Current, requestId);
        }
        finally
        {
            PostBusy(false, requestId);
        }
    }

    private void OnStateChanged(object? sender, SaveManagerWebState state)
    {
        if (!_documentReady || _dispatcher is null || _dispatcher.HasShutdownStarted) return;
        _ = _dispatcher.InvokeAsync(() => PostState(state));
    }

    private void PostState(SaveManagerWebState state, string? requestId = null) => Post(new SaveManagerWebMessage(1, requestId, "save.state", state, null));
    private void PostBusy(bool isBusy, string? requestId = null) => Post(new SaveManagerWebMessage(1, requestId, "save.busy", new { isBusy }, null));
    private void PostError(string message, string? requestId = null) => Post(new SaveManagerWebMessage(1, requestId, "save.error", null, message));

    private void Post(SaveManagerWebMessage message)
    {
        if (!_documentReady && message.Type != "save.error") return;
        _webView?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    private static string? ReadString(JsonElement payload, string property) => payload.ValueKind == JsonValueKind.Object
        && payload.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsAllowedLocalUri(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var target)
        && string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(target.Host, HostName, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _saves.StateChanged -= OnStateChanged;
        if (_webView?.CoreWebView2 is { } core)
        {
            core.WebMessageReceived -= OnWebMessageReceived;
            core.NavigationStarting -= OnNavigationStarting;
            core.NewWindowRequested -= OnNewWindowRequested;
            core.DownloadStarting -= OnDownloadStarting;
            core.PermissionRequested -= OnPermissionRequested;
            core.ProcessFailed -= OnProcessFailed;
            core.ClearVirtualHostNameToFolderMapping(HostName);
        }
        _webView = null;
        _dispatcher = null;
        _environment = null;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
    private sealed record SaveManagerWebMessage(int V, string? Id, string Type, object? Payload, string? Error);
}

public sealed record SaveManagerWebStartResult(bool IsReady, bool IsRuntimeMissing, string? Error)
{
    public static SaveManagerWebStartResult Ready { get; } = new(true, false, null);
    public static SaveManagerWebStartResult RuntimeMissing { get; } = new(false, true, null);
}

internal sealed record SaveManagerWebRequest(int V, string? Id, string Type, JsonElement Payload);

internal static class SaveManagerWebProtocol
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> SupportedTypes = new(StringComparer.Ordinal)
    {
        "save.ready", "save.refresh", "save.search", "save.sort", "save.selectProfile", "save.requestActivation",
        "save.confirmActivation", "save.cancelActivation", "save.syncLog", "save.confirmCampaignBinding", "save.reparse",
        "save.setRoot", "save.browseRoot", "save.applyRoot", "save.openDirectory"
    };

    public static bool IsTrustedSource(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, SaveManagerWebSession.HostName, StringComparison.OrdinalIgnoreCase);

    public static bool TryReadRequest(string json, out SaveManagerWebRequest request, out string error)
    {
        request = default!;
        error = "存档管理消息格式无效。";
        try
        {
            var parsed = JsonSerializer.Deserialize<SaveManagerWebRequest>(json, Json);
            if (parsed is null || parsed.V != 1)
            {
                error = "存档管理消息版本无效。";
                return false;
            }
            if (!SupportedTypes.Contains(parsed.Type))
            {
                error = "不支持的存档管理命令。";
                return false;
            }
            request = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }
}
