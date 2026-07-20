using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using StellarisAIBridge.Infrastructure.Configuration;
using StellarisAIBridge.Infrastructure.Repository;

namespace StellarisAIBridge.Infrastructure.Services;

/// <summary>
/// Idempotent schema-v2 cleanup. It intentionally targets only artifacts owned
/// by the retired C# model client and never enters pi-agent or per-save .pi data.
/// </summary>
public sealed partial class LegacyAiCleanupService(
    RuntimePaths paths,
    SqliteBridgeRepository repository,
    ILogger<LegacyAiCleanupService> logger,
    string? archiveRoot = null)
{
    private const uint GenericCredential = 1;
    private readonly bool _usesDefaultArchiveRoot = archiveRoot is null;
    private readonly string _legacySnapshotDirectory = Path.GetFullPath(
        Path.Combine(archiveRoot ?? SaveProfileService.DefaultArchiveRoot, "snapshots"));

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        TryDeleteFile(paths.CredentialPath);
        DeleteLegacyAuditFiles();
        DeleteLegacyCredentials();

        try { await repository.CleanupLegacyAiDataAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogCleanupFailure(logger, exception, "旧 AI 数据库表");
        }

        TryDeleteLegacySnapshotDirectory();
    }

    private void DeleteLegacyAuditFiles()
    {
        if (!Directory.Exists(paths.Root)) return;
        foreach (var prefix in new[] { "advisor.jsonl", "advisor_test.jsonl" })
        {
            foreach (var file in Directory.EnumerateFiles(paths.Root, prefix + "*", SearchOption.TopDirectoryOnly))
                TryDeleteFile(file);
        }
    }

    private void TryDeleteLegacySnapshotDirectory()
    {
        var expected = Path.GetFullPath(Path.Combine(
            SaveProfileService.DefaultArchiveRoot,
            "snapshots"));
        if (_usesDefaultArchiveRoot
            && !string.Equals(_legacySnapshotDirectory, expected, StringComparison.OrdinalIgnoreCase))
        {
            LogUnsafePath(logger, _legacySnapshotDirectory);
            return;
        }

        try
        {
            if (Directory.Exists(_legacySnapshotDirectory))
                Directory.Delete(_legacySnapshotDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogCleanupFailure(logger, exception, _legacySnapshotDirectory);
        }

    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogCleanupFailure(logger, exception, path);
        }
    }

    private void DeleteLegacyCredentials()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!CredEnumerate(null, 0, out var count, out var credentials))
        {
            if (Marshal.GetLastWin32Error() != 1168)
                LogCredentialFailure(logger, Marshal.GetLastWin32Error());
            return;
        }

        try
        {
            for (var index = 0; index < count; index++)
            {
                var pointer = Marshal.ReadIntPtr(credentials, index * IntPtr.Size);
                var credential = Marshal.PtrToStructure<Credential>(pointer);
                var target = credential.TargetName;
                if (credential.Type != GenericCredential || string.IsNullOrWhiteSpace(target)) continue;
                if (!string.Equals(target, "StellarisAIBridge", StringComparison.OrdinalIgnoreCase)
                    && !target.EndsWith("@StellarisAIBridge", StringComparison.OrdinalIgnoreCase)) continue;
                _ = CredDelete(target, GenericCredential, 0);
            }
        }
        finally { CredFree(credentials); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string? TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredEnumerate(string? filter, uint flags, out int count, out IntPtr credentials);

    [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("Advapi32.dll")]
    private static extern void CredFree(IntPtr pointer);

    [LoggerMessage(LogLevel.Warning, "Legacy AI cleanup could not remove {Target}; it will retry next startup.")]
    private static partial void LogCleanupFailure(ILogger logger, Exception exception, string target);

    [LoggerMessage(LogLevel.Warning, "Legacy credential enumeration failed with Windows error {Error}.")]
    private static partial void LogCredentialFailure(ILogger logger, int error);

    [LoggerMessage(LogLevel.Error, "Refused to delete legacy snapshot path outside the exact migration target: {Path}")]
    private static partial void LogUnsafePath(ILogger logger, string path);
}
