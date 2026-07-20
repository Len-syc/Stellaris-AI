using Microsoft.Win32;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.App.Services;

public sealed class SavePreviewDialogService(ISavePreviewService preview)
{
    public async Task<SavePreview?> PickAndPreviewAsync(CancellationToken cancellationToken = default)
    {
        var dialog = new OpenFileDialog { Title = "选择群星存档（只读诊断）", Filter = "Stellaris save|*.sav|所有文件|*.*", CheckFileExists = true };
        return dialog.ShowDialog() == true ? await preview.PreviewAsync(dialog.FileName, cancellationToken).ConfigureAwait(true) : null;
    }
}
