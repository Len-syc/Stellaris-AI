using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using StellarisAIBridge.App.Models;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.App.Services;

/// <summary>
/// Per-control WebView2 session. It exposes a deliberately small, source-checked JSON bridge and
/// never lets browser code access local files, navigation, or application services directly.
/// </summary>
public sealed class DashboardWebSession : IDisposable
{
    public const string HostName = "stellaris-dashboard.local";
    public const string StartUri = "https://stellaris-dashboard.local/index.html";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DashboardStateService _dashboard;
    private readonly RuntimePaths _paths;
    private WebView2? _webView;
    private Dispatcher? _dispatcher;
    private bool _documentReady;
    private bool _disposed;

    public DashboardWebSession(DashboardStateService dashboard, RuntimePaths paths)
    {
        _dashboard = dashboard;
        _paths = paths;
    }

    public async Task<DashboardWebStartResult> InitializeAsync(WebView2 webView, Dispatcher dispatcher)
    {
        ThrowIfDisposed();
        if (_webView is not null) return DashboardWebStartResult.Ready;
        if (!IsRuntimeAvailable()) return DashboardWebStartResult.RuntimeMissing;

        var webRoot = Path.Combine(AppContext.BaseDirectory, "WebDashboard");
        if (!Directory.Exists(webRoot)) return new DashboardWebStartResult(false, false, $"未找到仪表盘资源：{webRoot}");

        try
        {
            Directory.CreateDirectory(Path.Combine(_paths.Root, "webview2"));
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_paths.Root, "webview2")).ConfigureAwait(true);
            await webView.EnsureCoreWebView2Async(environment).ConfigureAwait(true);
            ThrowIfDisposed();
            var core = webView.CoreWebView2;
            Configure(core, webRoot);
            _webView = webView;
            _dispatcher = dispatcher;
            _dashboard.StateChanged += OnDashboardStateChanged;
            core.Navigate(StartUri);
            return DashboardWebStartResult.Ready;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return DashboardWebStartResult.RuntimeMissing;
        }
        catch (Exception exception)
        {
            Dispose();
            return new DashboardWebStartResult(false, false, $"仪表盘初始化失败：{exception.Message}");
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
        PostError("浏览器进程意外退出。请重新加载仪表盘。");

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var target)
            || !string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(target.Host, HostName, StringComparison.OrdinalIgnoreCase))
        {
            args.Cancel = true;
        }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!DashboardWebProtocol.IsTrustedSource(args.Source)) return;
        if (!DashboardWebProtocol.TryReadRequest(args.WebMessageAsJson, out var request, out var error))
        {
            PostError(error);
            return;
        }

        try
        {
            switch (request.Type)
            {
                case "dashboard.ready":
                    _documentReady = true;
                    PostState(_dashboard.Current, request.Id);
                    break;
                case "dashboard.refresh":
                    PostBusy(true, request.Id);
                    await _dashboard.RefreshAsync().ConfigureAwait(true);
                    PostState(_dashboard.Current, request.Id);
                    PostBusy(false, request.Id);
                    break;
                case "dashboard.setSupplyFilter":
                {
                    var payload = request.Payload.Deserialize<SupplyFilterPayload>(Json) ?? throw new InvalidOperationException("供应链筛选参数无效。");
                    await _dashboard.SetSupplyFilterAsync(payload.Mode, payload.BottlenecksOnly).ConfigureAwait(true);
                    PostState(_dashboard.Current, request.Id);
                    break;
                }
                case "dashboard.setVisibleSeries":
                {
                    var payload = request.Payload.Deserialize<VisibleSeriesPayload>(Json) ?? throw new InvalidOperationException("图例参数无效。");
                    await _dashboard.SetResourceVisibilityAsync(payload.Key, payload.IsVisible).ConfigureAwait(true);
                    PostState(_dashboard.Current, request.Id);
                    break;
                }
                default:
                    throw new InvalidOperationException("不支持的仪表盘命令。");
            }
        }
        catch (Exception exception)
        {
            PostError(exception.Message, request.Id);
            PostBusy(false, request.Id);
        }
    }

    private void OnDashboardStateChanged(object? sender, DashboardState state)
    {
        if (!_documentReady || _dispatcher is null || _dispatcher.HasShutdownStarted) return;
        _ = _dispatcher.InvokeAsync(() => PostState(state));
    }

    private void PostState(DashboardState state, string? requestId = null) => Post(new DashboardWebMessage(1, requestId, "dashboard.state", state, null));

    private void PostBusy(bool isBusy, string? requestId = null) => Post(new DashboardWebMessage(1, requestId, "dashboard.busy", new { isBusy }, null));

    private void PostError(string message, string? requestId = null) => Post(new DashboardWebMessage(1, requestId, "dashboard.error", null, message));

    private void Post(DashboardWebMessage message)
    {
        if (!_documentReady && message.Type != "dashboard.error") return;
        _webView?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dashboard.StateChanged -= OnDashboardStateChanged;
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
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed record DashboardWebMessage(int V, string? Id, string Type, object? Payload, string? Error);
    private sealed record SupplyFilterPayload(string? Mode, bool BottlenecksOnly);
    private sealed record VisibleSeriesPayload(string? Key, bool IsVisible);
}

public sealed record DashboardWebStartResult(bool IsReady, bool IsRuntimeMissing, string? Error)
{
    public static DashboardWebStartResult Ready { get; } = new(true, false, null);
    public static DashboardWebStartResult RuntimeMissing { get; } = new(false, true, null);
}

internal sealed record DashboardWebRequest(int V, string? Id, string Type, JsonElement Payload);

internal static class DashboardWebProtocol
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> SupportedTypes = new(StringComparer.Ordinal)
    {
        "dashboard.ready", "dashboard.refresh", "dashboard.setSupplyFilter", "dashboard.setVisibleSeries"
    };

    public static bool IsTrustedSource(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, DashboardWebSession.HostName, StringComparison.OrdinalIgnoreCase);

    public static bool TryReadRequest(string json, out DashboardWebRequest request, out string error)
    {
        request = default!;
        error = "仪表盘消息格式无效。";
        try
        {
            var parsed = JsonSerializer.Deserialize<DashboardWebRequest>(json, Json);
            if (parsed is null || parsed.V != 1)
            {
                error = "仪表盘消息版本无效。";
                return false;
            }
            if (!SupportedTypes.Contains(parsed.Type))
            {
                error = "不支持的仪表盘命令。";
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
