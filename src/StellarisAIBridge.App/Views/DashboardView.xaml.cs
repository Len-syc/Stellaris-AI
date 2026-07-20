using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using StellarisAIBridge.App.Services;

namespace StellarisAIBridge.App.Views;

public partial class DashboardView : UserControl
{
    private const string RuntimeDownloadUrl = "https://developer.microsoft.com/microsoft-edge/webview2/";
    private DashboardWebSession? _session;
    private bool _isStarting;

    public DashboardView()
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
            FallbackTitle.Text = "正在准备仪表盘";
            FallbackMessage.Text = "正在加载本地仪表盘资源…";
            InstallRuntimeButton.Visibility = Visibility.Collapsed;
            ReloadButton.Visibility = Visibility.Collapsed;
            var session = App.Services.GetRequiredService<DashboardWebSession>();
            _session = session;
            var result = await session.InitializeAsync(DashboardBrowser, Dispatcher);
            if (!IsLoaded || !ReferenceEquals(_session, session))
            {
                session.Dispose();
                return;
            }
            if (result.IsReady)
            {
                DashboardBrowser.Visibility = Visibility.Visible;
                FallbackPanel.Visibility = Visibility.Collapsed;
                return;
            }

            session.Dispose();
            _session = null;
            DashboardBrowser.Visibility = Visibility.Collapsed;
            FallbackPanel.Visibility = Visibility.Visible;
            FallbackTitle.Text = result.IsRuntimeMissing ? "需要 WebView2 Runtime" : "仪表盘暂不可用";
            FallbackMessage.Text = result.IsRuntimeMissing
                ? "此设备尚未安装 Microsoft Edge WebView2 Runtime。安装后重新打开仪表盘即可继续；其他 WPF 页面不受影响。"
                : result.Error ?? "无法初始化本地仪表盘。";
            InstallRuntimeButton.Visibility = result.IsRuntimeMissing ? Visibility.Visible : Visibility.Collapsed;
            ReloadButton.Visibility = result.IsRuntimeMissing ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            _isStarting = false;
        }
    }

    private async void OnReloadClick(object sender, RoutedEventArgs eventArgs)
    {
        if (_session is not null)
        {
            await _session.ReloadAsync();
            return;
        }
        await StartAsync();
    }

    private void OnInstallRuntimeClick(object sender, RoutedEventArgs eventArgs)
    {
        Process.Start(new ProcessStartInfo(RuntimeDownloadUrl) { UseShellExecute = true });
    }

    private void OnUnloaded(object sender, RoutedEventArgs eventArgs)
    {
        _session?.Dispose();
        _session = null;
        DashboardBrowser.Dispose();
    }
}
