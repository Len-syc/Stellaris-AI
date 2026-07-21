using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using StellarisAIBridge.App.Services;
using StellarisAIBridge.App.ViewModels;
using StellarisAIBridge.App.Views;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.App;

public partial class MainWindow : Window
{
    private const string UpdateUrl = "https://github.com/Len-syc/Stellaris-AI";
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private readonly GlobalHotkeyService _hotkey;
    private readonly IBridgeSettingsStore _settings;
    private readonly IUpdateService _updates;
    private ShellViewModel? _shell;
    private HwndSource? _windowSource;
    private bool _isCheckingForUpdates;
    private bool _automaticUpdateCheckStarted;

    public MainWindow(GlobalHotkeyService hotkey, IBridgeSettingsStore settings, IUpdateService updates)
    {
        _hotkey = hotkey;
        _settings = settings;
        _updates = updates;
        SourceInitialized += OnSourceInitialized;
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        SizeChanged += (_, _) => UpdateHeaderLayout();
        Closed += OnClosed;
        _hotkey.Pressed += OnHotkeyPressed;
    }

    private void OnSourceInitialized(object? sender, EventArgs eventArgs)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _windowSource = HwndSource.FromHwnd(handle);
        _windowSource?.AddHook(WindowProc);
        _hotkey.Attach(handle, _settings.Current.AdvisorHotkey);
    }

    private static IntPtr WindowProc(
        IntPtr handle,
        int message,
        IntPtr wordParameter,
        IntPtr longParameter,
        ref bool handled)
    {
        if (message == WmGetMinMaxInfo)
        {
            ConstrainMaximizedWindowToWorkArea(handle, longParameter);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private static void ConstrainMaximizedWindowToWorkArea(IntPtr windowHandle, IntPtr minMaxInfoPointer)
    {
        var monitor = MonitorFromWindow(windowHandle, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return;

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(minMaxInfoPointer);
        minMaxInfo.MaxPosition.X = monitorInfo.WorkArea.Left - monitorInfo.MonitorArea.Left;
        minMaxInfo.MaxPosition.Y = monitorInfo.WorkArea.Top - monitorInfo.MonitorArea.Top;
        minMaxInfo.MaxSize.X = monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left;
        minMaxInfo.MaxSize.Y = monitorInfo.WorkArea.Bottom - monitorInfo.WorkArea.Top;
        minMaxInfo.MaxTrackSize = minMaxInfo.MaxSize;
        Marshal.StructureToPtr(minMaxInfo, minMaxInfoPointer, false);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        _shell = eventArgs.NewValue as ShellViewModel;
    }

    private void OnLoaded(object sender, RoutedEventArgs eventArgs)
    {
        UpdateHeaderLayout();
        _updates.CleanupStaleDownloads();
        if (_automaticUpdateCheckStarted) return;

        _automaticUpdateCheckStarted = true;
        _ = CheckForUpdatesAsync(automatic: true);
    }

    private void UpdateHeaderLayout()
    {
        var labels = ActualWidth >= 1440 ? Visibility.Visible : Visibility.Collapsed;
        AdvisorNavLabel.Visibility = labels;
        SaveNavLabel.Visibility = labels;
        TelemetryNavLabel.Visibility = labels;
        KnowledgeNavLabel.Visibility = labels;
        AuditNavLabel.Visibility = labels;
        SettingsNavLabel.Visibility = labels;
        UpdateNavLabel.Visibility = labels;
        GitHubNavLabel.Visibility = labels;
        HeaderMetrics.Visibility = ActualWidth >= 1880 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CheckForUpdatesButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        await CheckForUpdatesAsync(automatic: false);
    }

    private void OpenGitHubButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            Process.Start(new ProcessStartInfo(UpdateUrl) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"无法打开 GitHub：{exception.Message}", "Stellaris AI Bridge", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task CheckForUpdatesAsync(bool automatic)
    {
        if (_isCheckingForUpdates) return;

        _isCheckingForUpdates = true;
        CheckForUpdatesButton.IsEnabled = false;
        UpdateNavLabel.Text = "检查中…";
        try
        {
            var result = await _updates.CheckLatestAsync();
            if (!result.Succeeded)
            {
                if (!automatic)
                {
                    MessageBox.Show(this, result.ErrorMessage ?? "无法检查更新。", "检查更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                return;
            }

            if (result.Update is null)
            {
                if (!automatic)
                {
                    MessageBox.Show(this, "当前已是最新版本。", "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                }

                return;
            }

            var dialog = new UpdateDialog(result.Update) { Owner = this };
            if (dialog.ShowDialog() != true || !dialog.InstallRequested) return;

            await DownloadAndInstallAsync(result.Update);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"更新失败：{exception.Message}", "Stellaris AI Bridge", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isCheckingForUpdates = false;
            CheckForUpdatesButton.IsEnabled = true;
            UpdateNavLabel.Text = "检查更新";
        }
    }

    private async Task DownloadAndInstallAsync(UpdateInfo update)
    {
        var progressDialog = new UpdateProgressDialog { Owner = this };
        progressDialog.Show();
        IsEnabled = false;

        string? installerPath = null;
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(progressDialog.UpdateProgress);
            var downloadedInstallerPath = await _updates.DownloadInstallerAsync(update, progress);
            installerPath = downloadedInstallerPath;
            var process = Process.Start(new ProcessStartInfo(downloadedInstallerPath) { UseShellExecute = true });
            if (process is null) throw new InvalidOperationException("无法启动更新安装程序。");
        }
        finally
        {
            if (progressDialog.IsVisible) progressDialog.Close();
            IsEnabled = true;
        }

        if (installerPath is not null)
        {
            Application.Current.Shutdown();
        }
    }

    private void OnHotkeyPressed(object? sender, EventArgs eventArgs)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
        _shell?.ShowAdvisorCommand.Execute(null);
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs eventArgs) => SystemCommands.MinimizeWindow(this);

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
        UpdateMaximizeRestoreGlyph();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs eventArgs) => SystemCommands.CloseWindow(this);

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateMaximizeRestoreGlyph();
    }

    private void UpdateMaximizeRestoreGlyph() =>
        MaximizeRestoreGlyph.Data = Geometry.Parse(WindowState == WindowState.Maximized
            ? "M 4,2 H 11 V 9 H 9 V 11 H 2 V 4 H 4 Z M 4,4 H 9 V 9 H 4 Z"
            : "M 2,2 H 10 V 10 H 2 Z");

    private void OnClosed(object? sender, EventArgs eventArgs)
    {
        _windowSource?.RemoveHook(WindowProc);
        _windowSource = null;
        _hotkey.Pressed -= OnHotkeyPressed;
        _hotkey.Detach();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitorHandle, ref MonitorInfo monitorInfo);
}
