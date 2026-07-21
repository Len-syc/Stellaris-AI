using System.Diagnostics;
using System.Globalization;
using System.Windows;
using StellarisAIBridge.App.Services;

namespace StellarisAIBridge.App.Views;

public partial class UpdateDialog : Window
{
    public bool InstallRequested { get; private set; }

    public UpdateDialog(UpdateInfo update)
    {
        InitializeComponent();
        DataContext = update;
        PublishedText.Text = update.PublishedAt is { } publishedAt
            ? $"发布于 {publishedAt.ToLocalTime():yyyy-MM-dd HH:mm}"
            : "发布日期未知";
        SizeText.Text = FormatBytes(update.Installer.SizeBytes);
        if (string.IsNullOrWhiteSpace(update.ReleaseNotes))
        {
            ReleaseNotesText.Text = "此版本未提供更新说明。";
        }
    }

    private void OpenGitHubButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            var update = (UpdateInfo)DataContext;
            Process.Start(new ProcessStartInfo(update.ReleasePageUrl) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"无法打开 GitHub：{exception.Message}", "Stellaris AI Bridge", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LaterButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        DialogResult = false;
    }

    private void InstallButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        InstallRequested = true;
        DialogResult = true;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:0.0} KB";
        return $"{bytes / (1024d * 1024d):0.0} MB";
    }
}
