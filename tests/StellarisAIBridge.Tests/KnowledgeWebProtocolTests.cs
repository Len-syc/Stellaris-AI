using System.IO;
using StellarisAIBridge.App.Services;
using StellarisAIBridge.Infrastructure.Configuration;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class KnowledgeWebProtocolTests
{
    [Fact]
    public void TryReadRequestAcceptsOnlyVersionedSupportedCommands()
    {
        var accepted = KnowledgeWebProtocol.TryReadRequest("""
            {"v":1,"id":"open-tree","type":"knowledge.openTechnologyTree","payload":{}}
            """, out var request, out var error);

        Assert.True(accepted, error);
        Assert.Equal("open-tree", request.Id);
        Assert.Equal("knowledge.openTechnologyTree", request.Type);

        Assert.False(KnowledgeWebProtocol.TryReadRequest("{\"v\":1,\"type\":\"knowledge.delete\"}", out _, out _));
        Assert.False(KnowledgeWebProtocol.TryReadRequest("not-json", out _, out _));
        Assert.False(KnowledgeWebProtocol.TryReadRequest("{\"v\":2,\"type\":\"knowledge.ready\"}", out _, out _));
    }

    [Fact]
    public void TrustedSourceRequiresTheMappedLibraryOrigin()
    {
        Assert.True(KnowledgeWebProtocol.IsTrustedSource("https://stellaris-knowledge.local/index.html"));
        Assert.False(KnowledgeWebProtocol.IsTrustedSource("https://stellaris-tech-tree.local/index.html"));
        Assert.False(KnowledgeWebProtocol.IsTrustedSource("https://example.com/index.html"));
        Assert.False(KnowledgeWebProtocol.IsTrustedSource("file:///C:/knowledge/index.html"));
    }

    [Fact]
    public void TechnologyTreeLocationRequiresAbsoluteDirectoryAndEntryFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "StellarisAIBridge.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var missingDirectory = KnowledgeStateService.ResolveTechnologyTree(Path.Combine(root, "missing"));
            Assert.False(missingDirectory.IsAvailable);

            var missingEntry = KnowledgeStateService.ResolveTechnologyTree(root);
            Assert.False(missingEntry.IsAvailable);

            var entry = Path.Combine(root, "index.html");
            File.WriteAllText(entry, "<!doctype html><title>Technology tree</title>");
            var available = KnowledgeStateService.ResolveTechnologyTree(root);

            Assert.True(available.IsAvailable);
            Assert.Equal(Path.GetFullPath(root), available.RootPath);
            Assert.Equal(entry, available.EntryPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DefaultTechnologyTreeLocationIsResolvedAtRuntime()
    {
        var options = new BridgeOptions();

        Assert.Equal(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Stellaris",
                "technology-tree"),
            options.TechnologyTreeRoot);
    }
}
