using StellarisAIBridge.App.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class DashboardWebProtocolTests
{
    [Fact]
    public void TryReadRequestAcceptsOnlyVersionedSupportedCommands()
    {
        var accepted = DashboardWebProtocol.TryReadRequest("""
            {"v":1,"id":"refresh-1","type":"dashboard.refresh","payload":{}}
            """, out var request, out var error);

        Assert.True(accepted, error);
        Assert.Equal("refresh-1", request.Id);
        Assert.Equal("dashboard.refresh", request.Type);
        Assert.True(request.Payload.ValueKind == System.Text.Json.JsonValueKind.Object);

        Assert.False(DashboardWebProtocol.TryReadRequest("{" + "\"v\":1,\"type\":\"dashboard.delete\"}", out _, out var unsupported));
        Assert.Equal("不支持的仪表盘命令。", unsupported);
        Assert.False(DashboardWebProtocol.TryReadRequest("not-json", out _, out var invalid));
        Assert.Equal("仪表盘消息格式无效。", invalid);
    }

    [Fact]
    public void TrustedSourceRequiresTheMappedLocalDashboardOrigin()
    {
        Assert.True(DashboardWebProtocol.IsTrustedSource("https://stellaris-dashboard.local/index.html"));
        Assert.False(DashboardWebProtocol.IsTrustedSource("https://example.com/index.html"));
        Assert.False(DashboardWebProtocol.IsTrustedSource("file:///C:/dashboard/index.html"));
    }
}
