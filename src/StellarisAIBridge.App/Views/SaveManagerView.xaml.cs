using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using StellarisAIBridge.App.Services;

namespace StellarisAIBridge.App.Views;

public partial class SaveManagerView : UserControl
{
    private const string RuntimeDownloadUrl = "https://developer.microsoft.com/microsoft-edge/webview2/";
    private SaveManagerWebSession? _session;
    private bool _isStarting;

    public SaveManagerView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs eventArgs) => await StartAsync();

    private async Task StartAsync()
    {
        if (_isStarting || _session is not null) return;
        _isStarting = true;
        try
        {
            FallbackTitle.Text = "正在准备存档管理";
            FallbackMessage.Text = "正在加载本地存档管理页面资源…";
            ReloadButton.Visibility = Visibility.Collapsed;
            InstallRuntimeButton.Visibility = Visibility.Collapsed;
            var session = App.Services.GetRequiredService<SaveManagerWebSession>();
            _session = session;
            session.Failed += OnSessionFailed;
            var result = await session.InitializeAsync(SaveManagerBrowser, Dispatcher);
            if (!IsLoaded || !ReferenceEquals(_session, session))
            {
                session.Failed -= OnSessionFailed;
                session.Dispose();
                return;
            }
            if (result.IsReady)
            {
                SaveManagerBrowser.Visibility = Visibility.Visible;
                FallbackPanel.Visibility = Visibility.Collapsed;
                return;
            }

            session.Failed -= OnSessionFailed;
            session.Dispose();
            _session = null;
            ShowFallback(result.IsRuntimeMissing ? "需要 WebView2 Runtime" : "存档管理暂不可用",
                result.IsRuntimeMissing ? "此设备尚未安装 Microsoft Edge WebView2 Runtime。安装后重新打开存档管理即可继续；其他 WPF 页面不受影响。" : result.Error ?? "无法初始化本地存档管理。",
                result.IsRuntimeMissing);
        }
        finally { _isStarting = false; }
    }

    private async void OnReloadClick(object sender, RoutedEventArgs eventArgs)
    {
        if (_session is not null) { await _session.ReloadAsync(); return; }
        await StartAsync();
    }

    private void OnInstallRuntimeClick(object sender, RoutedEventArgs eventArgs) => Process.Start(new ProcessStartInfo(RuntimeDownloadUrl) { UseShellExecute = true });

    private void OnSessionFailed(object? sender, string message) => _ = Dispatcher.InvokeAsync(() => ShowFallback("存档管理暂不可用", message, false));

    private void ShowFallback(string title, string message, bool runtimeMissing)
    {
        SaveManagerBrowser.Visibility = Visibility.Collapsed;
        FallbackPanel.Visibility = Visibility.Visible;
        FallbackTitle.Text = title;
        FallbackMessage.Text = message;
        InstallRuntimeButton.Visibility = runtimeMissing ? Visibility.Visible : Visibility.Collapsed;
        ReloadButton.Visibility = runtimeMissing ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnUnloaded(object sender, RoutedEventArgs eventArgs)
    {
        if (_session is not null) _session.Failed -= OnSessionFailed;
        _session?.Dispose();
        _session = null;
        SaveManagerBrowser.Dispose();
    }
}
