using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.App.Services;

/// <summary>Security boundary between the WPF shell and the loopback Pi Web origin.</summary>
public sealed partial class PiWebViewSession(
    IPiWebHost host,
    RuntimePaths paths,
    ILogger<PiWebViewSession> logger) : IDisposable
{
    private WebView2? _webView;
    private Dispatcher? _dispatcher;
    private Uri? _origin;
    private int? _lastProcessId;
    private long _lastContextRevision;
    private bool _failureObserved;
    private bool _disposed;

    public event EventHandler<string>? Failed;
    public event EventHandler? Recovered;

    public async Task<PiWebViewStartResult> InitializeAsync(WebView2 webView, Dispatcher dispatcher)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_webView is not null) return PiWebViewStartResult.Ready;
        _webView = webView;
        _dispatcher = dispatcher;

        try
        {
            await host.StartAsync().ConfigureAwait(true);
            var status = host.Status;
            if (status.State != PiWebHostState.Ready || status.Origin is null)
                return new PiWebViewStartResult(false, false, status.Error ?? "Pi Web 尚未就绪。");

            _origin = status.Origin;
            Directory.CreateDirectory(paths.PiWebView2Path);
            var environment = await CoreWebView2Environment.CreateAsync(
                userDataFolder: paths.PiWebView2Path).ConfigureAwait(true);
            await webView.EnsureCoreWebView2Async(environment).ConfigureAwait(true);
            ObjectDisposedException.ThrowIf(_disposed, this);
            Configure(webView.CoreWebView2);
            host.StatusChanged += OnHostStatusChanged;
            host.ContextChanged += OnHostContextChanged;
            _lastProcessId = status.ProcessId;
            _lastContextRevision = host.ContextRevision;
            NavigateRoot(_lastContextRevision);
            return PiWebViewStartResult.Ready;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return PiWebViewStartResult.RuntimeMissing;
        }
        catch (Exception exception)
        {
            return new PiWebViewStartResult(false, false, $"Pi WebView 初始化失败：{exception.Message}");
        }
    }

    public async Task RestartAsync()
    {
        try
        {
            await host.RestartAsync().ConfigureAwait(true);
            var status = host.Status;
            if (status.State != PiWebHostState.Ready || status.Origin is null)
                throw new InvalidOperationException(host.Status.Error ?? "Pi Web 重启失败。");
            ApplyReadyStatus(status);
        }
        catch (Exception exception)
        {
            Failed?.Invoke(this, exception.Message);
        }
    }

    private void Configure(CoreWebView2 core)
    {
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = true;
        core.Settings.AreBrowserAcceleratorKeysEnabled = true;

        core.AddWebResourceRequestedFilter(
            "*",
            CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.WebResourceResponseReceived += OnWebResourceResponseReceived;
        core.NavigationStarting += OnNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        core.PermissionRequested += OnPermissionRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.ProcessFailed += OnProcessFailed;
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (IsPiOrigin(args.Request.Uri))
            args.Request.Headers.SetHeader("X-Stellaris-Token", host.SessionToken);
    }

    private void OnWebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
    {
        if (args.Response.StatusCode < 400
            || !IsPiOrigin(args.Request.Uri)
            || !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri)
            || !uri.AbsolutePath.StartsWith("/api/agent", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var route = uri.AbsolutePath.StartsWith("/api/agent/new", StringComparison.OrdinalIgnoreCase)
            ? "/api/agent/new"
            : "/api/agent/{session}";
        LogAgentRequestFailure(logger, args.Response.StatusCode, route, host.ContextRevision);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (args.Uri == "about:blank" || IsPiOrigin(args.Uri)) return;
        args.Cancel = true;
        OpenExternal(args.Uri);
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (IsPiOrigin(args.Uri)) _webView?.CoreWebView2.Navigate(args.Uri);
        else OpenExternal(args.Uri);
    }

    private static void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs args)
    {
        // Pi does not need camera, microphone, location, notifications, MIDI,
        // sensors, or other device capabilities. Clipboard writes continue to
        // use the WPF/JS user gesture path without granting persistent access.
        args.State = CoreWebView2PermissionState.Deny;
        args.SavesInProfile = false;
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args)
    {
        if (!IsPiOrigin(args.DownloadOperation.Uri)) args.Cancel = true;
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        _failureObserved = true;
        Failed?.Invoke(this, $"Pi WebView 渲染进程失败：{args.ProcessFailedKind}");
    }

    private void OnHostStatusChanged(object? sender, PiWebHostStatus status)
    {
        if (status.State is PiWebHostState.Crashed or PiWebHostState.Failed)
        {
            _ = _dispatcher?.InvokeAsync(() =>
            {
                if (_disposed) return;
                _failureObserved = true;
                Failed?.Invoke(this, status.Error ?? "Pi Web 进程已停止。");
            });
            return;
        }

        if (status.State == PiWebHostState.Ready && status.Origin is not null)
            _ = _dispatcher?.InvokeAsync(() => ApplyReadyStatus(status));
    }

    private void ApplyReadyStatus(PiWebHostStatus status)
    {
        if (_disposed || status.Origin is null) return;
        var changed = !Equals(_origin, status.Origin) || _lastProcessId != status.ProcessId;
        var recovered = _failureObserved;
        _origin = status.Origin;
        _lastProcessId = status.ProcessId;
        _lastContextRevision = host.ContextRevision;
        if (changed || recovered) NavigateRoot(_lastContextRevision);
        if (!recovered) return;
        _failureObserved = false;
        Recovered?.Invoke(this, EventArgs.Empty);
    }

    private void OnHostContextChanged(object? sender, PiWebContextChanged context)
    {
        if (context.Revision <= Interlocked.Read(ref _lastContextRevision)) return;
        Interlocked.Exchange(ref _lastContextRevision, context.Revision);
        if (host.Status.State != PiWebHostState.Ready || _origin is null) return;
        _ = _dispatcher?.InvokeAsync(() => NavigateRoot(context.Revision));
    }

    private void NavigateRoot(long revision)
    {
        if (_origin is null || _webView?.CoreWebView2 is null) return;
        var target = new UriBuilder(_origin)
        {
            Query = $"contextRevision={revision}"
        };
        _webView.CoreWebView2.Navigate(target.Uri.AbsoluteUri);
    }

    private bool IsPiOrigin(string? value)
    {
        if (_origin is null || !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, _origin.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, _origin.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == _origin.Port;
    }

    private static void OpenExternal(string? uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https")) return;
        Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        host.StatusChanged -= OnHostStatusChanged;
        host.ContextChanged -= OnHostContextChanged;
        if (_webView?.CoreWebView2 is { } core)
        {
            core.WebResourceRequested -= OnWebResourceRequested;
            core.WebResourceResponseReceived -= OnWebResourceResponseReceived;
            core.NavigationStarting -= OnNavigationStarting;
            core.NewWindowRequested -= OnNewWindowRequested;
            core.PermissionRequested -= OnPermissionRequested;
            core.DownloadStarting -= OnDownloadStarting;
            core.ProcessFailed -= OnProcessFailed;
        }
        _webView = null;
    }

    [LoggerMessage(
        LogLevel.Warning,
        "Pi Web agent request failed with HTTP {StatusCode} at {Route}; context revision {Revision}.")]
    private static partial void LogAgentRequestFailure(ILogger logger, int statusCode, string route, long revision);
}

public sealed record PiWebViewStartResult(bool IsReady, bool IsRuntimeMissing, string? Error)
{
    public static PiWebViewStartResult Ready { get; } = new(true, false, null);
    public static PiWebViewStartResult RuntimeMissing { get; } = new(false, true, null);
}
