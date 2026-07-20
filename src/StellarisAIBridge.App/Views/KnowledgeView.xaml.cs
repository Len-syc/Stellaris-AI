using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using StellarisAIBridge.App.Services;

namespace StellarisAIBridge.App.Views;

public partial class KnowledgeView : UserControl
{
    private const string RuntimeDownloadUrl = "https://developer.microsoft.com/microsoft-edge/webview2/";
    private KnowledgeWebSession? _session;
    private bool _isStarting;

    public KnowledgeView()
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
            TechnologyTreeBar.Visibility = Visibility.Collapsed;
            FallbackTitle.Text = "正在准备银河档案";
            FallbackMessage.Text = "正在加载本地档案资源…";
            InstallRuntimeButton.Visibility = Visibility.Collapsed;
            ReloadButton.Visibility = Visibility.Collapsed;
            var session = App.Services.GetRequiredService<KnowledgeWebSession>();
            _session = session;
            session.TechnologyTreeModeChanged += OnTechnologyTreeModeChanged;
            session.Failed += OnSessionFailed;
            var result = await session.InitializeAsync(KnowledgeBrowser, Dispatcher);
            if (!IsLoaded || !ReferenceEquals(_session, session))
            {
                session.TechnologyTreeModeChanged -= OnTechnologyTreeModeChanged;
                session.Failed -= OnSessionFailed;
                session.Dispose();
                return;
            }
            if (result.IsReady)
            {
                KnowledgeBrowser.Visibility = Visibility.Visible;
                FallbackPanel.Visibility = Visibility.Collapsed;
                return;
            }

            DisposeSession();
            KnowledgeBrowser.Visibility = Visibility.Collapsed;
            FallbackPanel.Visibility = Visibility.Visible;
            FallbackTitle.Text = result.IsRuntimeMissing ? "需要 WebView2 Runtime" : "银河档案暂不可用";
            FallbackMessage.Text = result.IsRuntimeMissing
                ? "此设备尚未安装 Microsoft Edge WebView2 Runtime。安装后重新打开银河档案即可继续；其他 WPF 页面不受影响。"
                : result.Error ?? "无法初始化本地银河档案。";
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
            KnowledgeBrowser.Visibility = Visibility.Visible;
            FallbackPanel.Visibility = Visibility.Collapsed;
            await _session.ReloadAsync();
            return;
        }
        await StartAsync();
    }

    private async void OnReturnToLibraryClick(object sender, RoutedEventArgs eventArgs)
    {
        if (_session is not null) await _session.ReturnToLibraryAsync();
    }

    private void OnInstallRuntimeClick(object sender, RoutedEventArgs eventArgs) =>
        Process.Start(new ProcessStartInfo(RuntimeDownloadUrl) { UseShellExecute = true });

    private void OnTechnologyTreeModeChanged(object? sender, bool isTechnologyTree) =>
        _ = Dispatcher.InvokeAsync(() => TechnologyTreeBar.Visibility = isTechnologyTree ? Visibility.Visible : Visibility.Collapsed);

    private void OnSessionFailed(object? sender, string message) =>
        _ = Dispatcher.InvokeAsync(() =>
        {
            TechnologyTreeBar.Visibility = Visibility.Collapsed;
            KnowledgeBrowser.Visibility = Visibility.Collapsed;
            FallbackPanel.Visibility = Visibility.Visible;
            FallbackTitle.Text = "银河档案暂不可用";
            FallbackMessage.Text = message;
            InstallRuntimeButton.Visibility = Visibility.Collapsed;
            ReloadButton.Visibility = Visibility.Visible;
        });

    private void OnUnloaded(object sender, RoutedEventArgs eventArgs)
    {
        DisposeSession();
        KnowledgeBrowser.Dispose();
    }

    private void DisposeSession()
    {
        if (_session is null) return;
        _session.TechnologyTreeModeChanged -= OnTechnologyTreeModeChanged;
        _session.Failed -= OnSessionFailed;
        _session.Dispose();
        _session = null;
    }
}
