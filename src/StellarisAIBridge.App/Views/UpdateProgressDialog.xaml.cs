using System.Globalization;
using System.Windows;
using StellarisAIBridge.App.Services;

namespace StellarisAIBridge.App.Views;

public partial class UpdateProgressDialog : Window
{
    public UpdateProgressDialog()
    {
        InitializeComponent();
    }

    public void UpdateProgress(UpdateDownloadProgress progress)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => UpdateProgress(progress));
            return;
        }

        StatusText.Text = progress.Status;
        if (progress.Percentage is { } percentage)
        {
            DownloadProgress.IsIndeterminate = false;
            DownloadProgress.Value = percentage;
            SizeText.Text = $"{FormatBytes(progress.DownloadedBytes)} / {FormatBytes(progress.TotalBytes ?? progress.DownloadedBytes)}  ({percentage:0}%)";
        }
        else
        {
            DownloadProgress.IsIndeterminate = true;
            SizeText.Text = FormatBytes(progress.DownloadedBytes);
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:0.0} KB";
        return $"{bytes / (1024d * 1024d):0.0} MB";
    }
}
