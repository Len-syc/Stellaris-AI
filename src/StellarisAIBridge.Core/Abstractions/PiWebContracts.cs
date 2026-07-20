using StellarisAIBridge.Core.Models;

namespace StellarisAIBridge.Core.Abstractions;

public enum PiWebHostState
{
    Stopped,
    Starting,
    Ready,
    Restarting,
    Failed,
    Crashed
}

public sealed record PiWebHostStatus(
    PiWebHostState State,
    Uri? Origin = null,
    int ActiveRuns = 0,
    int? ProcessId = null,
    string? Error = null);

public sealed record PiWebContextChanged(
    long Revision,
    string? ProfileId,
    string? DisplayName,
    string? ArchiveDirectory);

public interface IPiWebHost : IAsyncDisposable
{
    PiWebHostStatus Status { get; }
    string SessionToken { get; }
    long ContextRevision { get; }
    event EventHandler<PiWebHostStatus>? StatusChanged;
    event EventHandler<PiWebContextChanged>? ContextChanged;
    Task StartAsync(CancellationToken cancellationToken = default);
    Task RestartAsync(CancellationToken cancellationToken = default);
    Task SetContextAsync(SaveProfile? profile, CancellationToken cancellationToken = default);
    Task StopRunsAsync(CancellationToken cancellationToken = default);
    Task ShutdownAsync(CancellationToken cancellationToken = default);
}
