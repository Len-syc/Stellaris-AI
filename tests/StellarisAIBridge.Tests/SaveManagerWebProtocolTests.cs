using StellarisAIBridge.App.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class SaveManagerWebProtocolTests
{
    [Fact]
    public void TryReadRequestAcceptsOnlyVersionedSaveCommands()
    {
        var accepted = SaveManagerWebProtocol.TryReadRequest("""
            {"v":1,"id":"profile-1","type":"save.selectProfile","payload":{"profileId":"alpha"}}
            """, out var request, out var error);

        Assert.True(accepted, error);
        Assert.Equal("profile-1", request.Id);
        Assert.Equal("save.selectProfile", request.Type);
        Assert.False(SaveManagerWebProtocol.TryReadRequest("{\"v\":1,\"type\":\"save.deleteAll\"}", out _, out _));
        Assert.False(SaveManagerWebProtocol.TryReadRequest("not-json", out _, out _));
        Assert.False(SaveManagerWebProtocol.TryReadRequest("{\"v\":2,\"type\":\"save.ready\"}", out _, out _));
    }

    [Fact]
    public void TrustedSourceRequiresTheMappedSaveManagerOrigin()
    {
        Assert.True(SaveManagerWebProtocol.IsTrustedSource("https://stellaris-save-manager.local/index.html"));
        Assert.False(SaveManagerWebProtocol.IsTrustedSource("https://stellaris-dashboard.local/index.html"));
        Assert.False(SaveManagerWebProtocol.IsTrustedSource("https://example.com/index.html"));
        Assert.False(SaveManagerWebProtocol.IsTrustedSource("file:///C:/save-manager/index.html"));
    }
}
