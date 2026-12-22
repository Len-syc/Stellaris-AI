using StellarisAIBridge.App.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class UpdateServiceTests
{
    [Theory]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("0.3.0", 0, 3, 0)]
    public void TryParseStableVersionAcceptsSemVerTags(string raw, int major, int minor, int build)
    {
        Assert.True(UpdateService.TryParseStableVersion(raw, out var version));
        Assert.Equal(new Version(major, minor, build), version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v1.2")]
    [InlineData("v1.2.3-beta.1")]
    [InlineData("v1.2.3.4")]
    public void TryParseStableVersionRejectsNonStableTags(string raw)
    {
        Assert.False(UpdateService.TryParseStableVersion(raw, out _));
    }
}
