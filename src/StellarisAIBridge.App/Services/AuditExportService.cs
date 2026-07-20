using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.App.Services;

public static class AuditExportService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static async Task<string?> ExportAsync(IEnumerable<AuditTrace> traces, CancellationToken cancellationToken = default)
    {
        var dialog = new SaveFileDialog { Title = "导出 Bridge 审计", Filter = "JSON 文件|*.json", FileName = $"stellaris-ai-bridge-audit-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        if (dialog.ShowDialog() != true) return null;
        var json = JsonSerializer.Serialize(traces, Json);
        await File.WriteAllTextAsync(dialog.FileName, json, cancellationToken).ConfigureAwait(true);
        return dialog.FileName;
    }
}
