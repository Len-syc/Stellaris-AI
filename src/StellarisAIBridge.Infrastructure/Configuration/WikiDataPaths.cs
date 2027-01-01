using Microsoft.Win32;

namespace StellarisAIBridge.Infrastructure.Configuration;

/// <summary>Installer location is a default, not an instruction to migrate user data.</summary>
public static class WikiDataPaths
{
    public const string LegacyRoot = @"D:\Stellari\Wiki";
    internal const string RegistryKey = @"Software\StellarisAIBridge";
    internal const string RegistryValue = "WikiRoot";
    internal const string WikiVariable = "STELLARIS_WIKI_PATH";
    internal const string KnowledgeVariable = "STELLARIS_KNOWLEDGE_PATH";

    internal static string? ReadInstalledRoot()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Registry.CurrentUser.OpenSubKey(RegistryKey);
        return key?.GetValue(RegistryValue) as string;
    }

    // Explicit app setting > the corresponding inherited environment variable
    // > installer selection > the v0.4.0 legacy default. Never probe or move data.
    internal static void ConfigureEnvironment(
        IDictionary<string, string?> environment, string? configuredRoot, string? installedRoot)
    {
        var configured = NonEmpty(configuredRoot);
        var fallback = NonEmpty(installedRoot) ?? LegacyRoot;
        foreach (var name in new[] { WikiVariable, KnowledgeVariable })
        {
            environment.TryGetValue(name, out var inherited);
            environment[name] = configured ?? NonEmpty(inherited) ?? fallback;
        }
    }

    private static string? NonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
