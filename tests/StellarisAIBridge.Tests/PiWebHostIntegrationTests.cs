using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Infrastructure.Configuration;
using StellarisAIBridge.Infrastructure.Services;
using Xunit;

namespace StellarisAIBridge.Tests;

public sealed class PiWebHostIntegrationTests
{
    [Theory]
    [InlineData(6668, false)]
    [InlineData(6667, false)]
    [InlineData(10080, false)]
    [InlineData(6664, true)]
    [InlineData(30141, true)]
    public void BrowserPortSafetyMatchesChromiumRules(int port, bool expectedSafe)
    {
        Assert.Equal(expectedSafe, PiWebHostService.IsBrowserSafePort(port));
    }

    [Fact]
    public void AllocatedLoopbackPortsAreBrowserSafe()
    {
        for (var attempt = 0; attempt < 128; attempt++)
        {
            var port = PiWebHostService.AllocateLoopbackPort();
            Assert.True(PiWebHostService.IsBrowserSafePort(port), $"Unsafe port allocated: {port}");
        }
    }

    [Fact]
    public async Task ContextRevisionOnlyChangesWhenTheEffectiveContextChangesAsync()
    {
        var root = TemporaryDirectory();
        var archive = Path.Combine(root, "archive", "campaign-alpha");
        var profile = Profile(root, archive, "地球联合国");
        await using var host = new PiWebHostService(
            new RuntimePaths(Path.Combine(root, "state")),
            NullLogger<PiWebHostService>.Instance);
        var revisions = new List<long>();
        host.ContextChanged += (_, context) => revisions.Add(context.Revision);

        await host.SetContextAsync(profile);
        await host.SetContextAsync(profile with { LastModified = profile.LastModified.AddMinutes(1) });
        await host.SetContextAsync(profile with { CountryName = "人类联邦" });
        await host.SetContextAsync(null);

        Assert.Equal(3, host.ContextRevision);
        Assert.Equal([1L, 2L, 3L], revisions);
    }

    [Fact]
    public async Task HostProtectsControlApiAutomaticallyRestoresContextAfterCrashAndLeavesNoProcessAsync()
    {
        if (!SourceStandaloneExists()) return;

        var root = TemporaryDirectory();
        var archive = Path.Combine(root, "archive", "campaign-alpha");
        Directory.CreateDirectory(archive);
        var profile = new SaveProfile(
            "campaign-alpha",
            "campaign-alpha",
            Path.Combine(root, "saves", "campaign-alpha"),
            archive,
            Path.Combine(archive, "parsed"),
            Path.Combine(archive, "snapshots"),
            [],
            [],
            DateTimeOffset.UtcNow,
            null,
            SaveLogBindingStatus.WaitingForLog,
            true);

        await using var host = new PiWebHostService(
            new RuntimePaths(Path.Combine(root, "state")),
            NullLogger<PiWebHostService>.Instance);
        var states = new System.Collections.Concurrent.ConcurrentQueue<PiWebHostState>();
        host.StatusChanged += (_, status) => states.Enqueue(status.State);
        await host.StartAsync();
        Assert.Equal(PiWebHostState.Ready, host.Status.State);
        Assert.Equal(IPAddress.Loopback, IPAddress.Parse(host.Status.Origin!.Host));
        Assert.Equal(64, host.SessionToken.Length);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using (var unauthorized = await http.GetAsync(new Uri(host.Status.Origin, "/api/stellaris/health")))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        http.DefaultRequestHeaders.Add("X-Stellaris-Token", host.SessionToken);
        await host.SetContextAsync(profile);
        var context = await http.GetFromJsonAsync<ContextResponse>(
            new Uri(host.Status.Origin, "/api/stellaris/context"));
        Assert.Equal("campaign-alpha", context?.DisplayName);
        Assert.Equal(Path.GetFullPath(archive), context?.ArchiveDirectory);
        Assert.True(Directory.Exists(Path.Combine(archive, ".pi", "sessions")));

        var crashedProcessId = Assert.IsType<int>(host.Status.ProcessId);
        using (var process = Process.GetProcessById(crashedProcessId))
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        await WaitUntilAsync(
            () => host.Status.State == PiWebHostState.Ready
                && host.Status.ProcessId is { } processId
                && processId != crashedProcessId,
            TimeSpan.FromSeconds(20));

        Assert.Contains(PiWebHostState.Crashed, states);
        Assert.Equal(PiWebHostState.Ready, host.Status.State);
        Assert.NotEqual(crashedProcessId, host.Status.ProcessId);
        http.DefaultRequestHeaders.Clear();
        http.DefaultRequestHeaders.Add("X-Stellaris-Token", host.SessionToken);
        context = await http.GetFromJsonAsync<ContextResponse>(
            new Uri(host.Status.Origin!, "/api/stellaris/context"));
        Assert.Equal("campaign-alpha", context?.DisplayName);

        var restartedProcessId = Assert.IsType<int>(host.Status.ProcessId);
        await host.ShutdownAsync();
        Assert.Equal(PiWebHostState.Stopped, host.Status.State);
        Assert.False(IsProcessAlive(restartedProcessId));
    }

    private static SaveProfile Profile(string root, string archive, string countryName) => new(
        "campaign-alpha",
        "campaign-alpha",
        Path.Combine(root, "saves", "campaign-alpha"),
        archive,
        Path.Combine(archive, "parsed"),
        Path.Combine(archive, "snapshots"),
        [],
        [],
        DateTimeOffset.UtcNow,
        null,
        SaveLogBindingStatus.WaitingForLog,
        true,
        CountryName: countryName);

    private static bool SourceStandaloneExists()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "pi-web-0.7.16", ".next", "standalone", "server.js")))
                return true;
        }
        return false;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(5));
        while (!predicate() && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(50);
        Assert.True(predicate());
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string TemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "StellarisAIBridgeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record ContextResponse(
        [property: System.Text.Json.Serialization.JsonPropertyName("displayName")] string? DisplayName,
        [property: System.Text.Json.Serialization.JsonPropertyName("archiveDirectory")] string? ArchiveDirectory);
}
