using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.Infrastructure.Services;

public sealed partial class PiWebHostService : IPiWebHost, IDisposable
{
    public const string RequiredNodeVersion = "v24.15.0";
    private const int ProtocolVersion = 1;
    private static readonly HashSet<int> BrowserUnsafePorts =
    [
        1, 7, 9, 11, 13, 15, 17, 19, 20, 21, 22, 23, 25, 37, 42, 43, 53, 69, 77, 79,
        87, 95, 101, 102, 103, 104, 109, 110, 111, 113, 115, 117, 119, 123, 135, 137,
        139, 143, 161, 179, 389, 427, 465, 512, 513, 514, 515, 526, 530,
        531, 532, 540, 548, 554, 556, 563, 587, 601, 636, 993, 995, 2049, 3659,
        4045, 6000, 6566, 6665, 6666, 6667, 6668, 6669, 6697, 10080
    ];
    private readonly RuntimePaths _paths;
    private readonly ILogger<PiWebHostService> _logger;
    private readonly IBridgeSettingsStore? _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _recoverySync = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource _lifetime = new();
    private volatile Process? _process;
    private Task? _recoveryTask;
    private SaveProfile? _context;
    private long _contextRevision;
    private volatile bool _intentionalStop;
    private volatile bool _shutdownRequested;
    private volatile bool _disposed;

    public PiWebHostService(RuntimePaths paths, ILogger<PiWebHostService> logger, IBridgeSettingsStore? settings = null)
    {
        _paths = paths;
        _logger = logger;
        _settings = settings;
        SessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Status = new PiWebHostStatus(PiWebHostState.Stopped);
    }

    public PiWebHostStatus Status { get; private set; }
    public string SessionToken { get; }
    public long ContextRevision => Interlocked.Read(ref _contextRevision);
    public event EventHandler<PiWebHostStatus>? StatusChanged;
    public event EventHandler<PiWebContextChanged>? ContextChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            _shutdownRequested = false;
            if (_process is { HasExited: false } && Status.State == PiWebHostState.Ready) return;
            await StartCoreAsync(PiWebHostState.Starting, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            _shutdownRequested = false;
            Publish(new PiWebHostStatus(PiWebHostState.Restarting, Status.Origin, ProcessId: _process?.Id));
            await StopProcessCoreAsync(cancellationToken).ConfigureAwait(false);
            await StartCoreAsync(PiWebHostState.Restarting, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task SetContextAsync(SaveProfile? profile, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (SameContext(_context, profile)) return;

            var revision = checked(ContextRevision + 1);
            if (Status.State == PiWebHostState.Ready && Status.Origin is not null)
                await SendContextAsync(profile, revision, cancellationToken).ConfigureAwait(false);

            _context = profile;
            Interlocked.Exchange(ref _contextRevision, revision);
            PublishContext(profile, revision);
        }
        finally { _gate.Release(); }
    }

    public async Task StopRunsAsync(CancellationToken cancellationToken = default)
    {
        if (Status.State != PiWebHostState.Ready || Status.Origin is null) return;
        using var request = Authorized(HttpMethod.Post, new Uri(Status.Origin, "/api/stellaris/control/stop-runs"));
        request.Content = JsonContent.Create(new { v = ProtocolVersion });
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        _shutdownRequested = true;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            try { await StopRunsAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                LogControlFailure(_logger, exception, "stop-runs");
            }
            await StopProcessCoreAsync(cancellationToken).ConfigureAwait(false);
            Publish(new PiWebHostStatus(PiWebHostState.Stopped));
        }
        finally { _gate.Release(); }
    }

    private async Task StartCoreAsync(PiWebHostState startingState, CancellationToken cancellationToken)
    {
        Publish(new PiWebHostStatus(startingState));
        RuntimeLaunch launch;
        try
        {
            launch = ResolveRuntime();
            await VerifyNodeVersionAsync(launch.NodePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Publish(new PiWebHostStatus(PiWebHostState.Failed, Error: exception.Message));
            return;
        }

        Exception? lastFailure = null;
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var port = AllocateLoopbackPort();
            var origin = new Uri($"http://127.0.0.1:{port}");
            try
            {
                _intentionalStop = false;
                var process = CreateProcess(launch, port);
                if (!process.Start()) throw new InvalidOperationException("Node process did not start.");
                _process = process;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var health = await WaitForHealthAsync(origin, process, cancellationToken).ConfigureAwait(false);
                await SendContextAsync(origin, _context, ContextRevision, cancellationToken).ConfigureAwait(false);
                Publish(new PiWebHostStatus(
                    PiWebHostState.Ready,
                    origin,
                    health.ActiveRuns,
                    process.Id));
                return;
            }
            catch (Exception exception) when (exception is HttpRequestException
                or TaskCanceledException
                or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                lastFailure = exception;
                LogStartAttemptFailure(_logger, exception, attempt, port);
                await StopProcessCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        Publish(new PiWebHostStatus(
            PiWebHostState.Failed,
            Error: $"Pi Web 启动失败：{lastFailure?.Message ?? "未知错误"}"));
    }

    private Process CreateProcess(RuntimeLaunch launch, int port)
    {
        Directory.CreateDirectory(_paths.PiAgentPath);
        var info = new ProcessStartInfo
        {
            FileName = launch.NodePath,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in launch.Arguments) info.ArgumentList.Add(argument);
        info.Environment["HOSTNAME"] = "127.0.0.1";
        info.Environment["PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["NODE_ENV"] = "production";
        info.Environment["NEXT_TELEMETRY_DISABLED"] = "1";
        info.Environment["STELLARIS_SESSION_TOKEN"] = SessionToken;
        info.Environment["PI_CODING_AGENT_DIR"] = _paths.PiAgentPath;
        info.Environment["PI_WEB_NO_OPEN"] = "1";
        WikiDataPaths.ConfigureEnvironment(info.Environment, _settings?.Current.WikiRoot, WikiDataPaths.ReadInstalledRoot());

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data)) LogPiOutput(_logger, args.Data);
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data)) LogPiError(_logger, args.Data);
        };
        process.Exited += OnProcessExited;
        return process;
    }

    private async Task<HealthResponse> WaitForHealthAsync(
        Uri origin,
        Process process,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        Exception? last = null;
        while (!timeout.IsCancellationRequested)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"Node exited during startup with code {process.ExitCode}.");
            try
            {
                using var request = Authorized(HttpMethod.Get, new Uri(origin, "/api/stellaris/health"));
                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var health = await response.Content.ReadFromJsonAsync<HealthResponse>(
                        cancellationToken: timeout.Token).ConfigureAwait(false);
                    if (health is { V: ProtocolVersion, Ready: true }) return health;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                last = exception;
            }
            await Task.Delay(150, timeout.Token).ConfigureAwait(false);
        }
        throw new InvalidOperationException("Pi Web health check timed out.", last);
    }

    private async Task SendContextAsync(SaveProfile? profile, long revision, CancellationToken cancellationToken)
    {
        var origin = Status.Origin;
        if (origin is null) return;
        await SendContextAsync(origin, profile, revision, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendContextAsync(Uri origin, SaveProfile? profile, long revision, CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Post, new Uri(origin, "/api/stellaris/control/context"));
        request.Content = profile is null
            ? JsonContent.Create(new { v = ProtocolVersion, revision, clear = true })
            : JsonContent.Create(new
            {
                v = ProtocolVersion,
                revision,
                displayName = profile.DisplayName,
                archiveDirectory = profile.ArchiveDirectory
            });
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static bool SameContext(SaveProfile? left, SaveProfile? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        return string.Equals(left.Id, right.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.DisplayName, right.DisplayName, StringComparison.Ordinal)
            && string.Equals(
                Path.GetFullPath(left.ArchiveDirectory),
                Path.GetFullPath(right.ArchiveDirectory),
                StringComparison.OrdinalIgnoreCase);
    }

    private void PublishContext(SaveProfile? profile, long revision)
    {
        LogContextChanged(_logger, revision, profile?.Id ?? "(none)", profile?.DisplayName ?? "(none)");
        ContextChanged?.Invoke(this, new PiWebContextChanged(
            revision,
            profile?.Id,
            profile?.DisplayName,
            profile?.ArchiveDirectory));
    }

    private async Task StopProcessCoreAsync(CancellationToken cancellationToken)
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        _intentionalStop = true;
        process.Exited -= OnProcessExited;
        try
        {
            if (process.HasExited) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            process.Dispose();
            _intentionalStop = false;
        }
    }

    private void OnProcessExited(object? sender, EventArgs eventArgs)
    {
        if (_intentionalStop
            || _shutdownRequested
            || sender is not Process process
            || !ReferenceEquals(_process, process)) return;
        var exitCode = process.ExitCode;
        _process = null;
        Publish(new PiWebHostStatus(
            PiWebHostState.Crashed,
            Error: $"Pi Web Node 进程异常退出（代码 {exitCode}）。"));
        process.Dispose();
        QueueCrashRecovery();
    }

    private void QueueCrashRecovery()
    {
        lock (_recoverySync)
        {
            if (_disposed
                || _shutdownRequested
                || _lifetime.IsCancellationRequested
                || _recoveryTask is { IsCompleted: false }) return;
            _recoveryTask = RecoverAfterCrashAsync();
        }
    }

    private async Task RecoverAfterCrashAsync()
    {
        try
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), _lifetime.Token).ConfigureAwait(false);
                await _gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (_disposed
                        || _shutdownRequested
                        || Status.State is not (PiWebHostState.Crashed or PiWebHostState.Failed)
                        || _process is { HasExited: false }) return;

                    await StartCoreAsync(PiWebHostState.Restarting, _lifetime.Token).ConfigureAwait(false);
                    if (Status.State == PiWebHostState.Ready) return;
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || _shutdownRequested)
        {
        }
        catch (Exception exception)
        {
            LogRecoveryFailure(_logger, exception);
            if (!_disposed && !_shutdownRequested)
                Publish(new PiWebHostStatus(PiWebHostState.Failed, Error: exception.Message));
        }
        finally
        {
            var retry = false;
            lock (_recoverySync)
            {
                _recoveryTask = null;
                retry = !_disposed && !_shutdownRequested && Status.State == PiWebHostState.Crashed;
            }
            if (retry) QueueCrashRecovery();
        }
    }

    private HttpRequestMessage Authorized(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("X-Stellaris-Token", SessionToken);
        return request;
    }

    private static RuntimeLaunch ResolveRuntime()
    {
        var bundledNode = Path.Combine(AppContext.BaseDirectory, "runtime", "node", "node.exe");
        var bundledServer = Path.Combine(AppContext.BaseDirectory, "pi-web", "server.js");
        if (File.Exists(bundledNode) && File.Exists(bundledServer))
            return new RuntimeLaunch(bundledNode, [bundledServer]);

        // Source-tree fallback is development-only. Release validation requires
        // the two bundled paths above and never reaches this branch.
        var root = FindSourceRoot();
        if (root is not null)
        {
            var standalone = Path.Combine(root, "pi-web-0.7.16", ".next", "standalone", "server.js");
            var pathNode = Environment.GetEnvironmentVariable("PATH")?
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(directory => Path.Combine(directory, "node.exe"))
                .FirstOrDefault(File.Exists);
            if (File.Exists(pathNode) && File.Exists(standalone))
                return new RuntimeLaunch(pathNode, [standalone]);

            var systemNode = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "nodejs",
                "node.exe");
            if (File.Exists(systemNode) && File.Exists(standalone))
                return new RuntimeLaunch(systemNode, [standalone]);
        }

        throw new FileNotFoundException(
            "未找到内嵌 Pi Web 运行时（runtime\\node\\node.exe 与 pi-web\\server.js）。");
    }

    private static async Task VerifyNodeVersionAsync(string nodePath, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = nodePath,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("--version");
        if (!process.Start())
            throw new InvalidOperationException("Bundled Node version check could not start.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }

        var version = (await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0
            || !string.Equals(version, RequiredNodeVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Pi Web requires bundled Node {RequiredNodeVersion}; found '{version}'.");
        }
    }

    private static string? FindSourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "pi-web-0.7.16", "package.json")))
                return directory.FullName;
        }
        return null;
    }

    internal static int AllocateLoopbackPort()
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                if (IsBrowserSafePort(port)) return port;
            }
            finally { listener.Stop(); }
        }

        throw new InvalidOperationException("Could not allocate a browser-safe loopback port for Pi Web.");
    }

    internal static bool IsBrowserSafePort(int port) =>
        port is >= IPEndPoint.MinPort and <= IPEndPoint.MaxPort
        && !BrowserUnsafePorts.Contains(port);

    private void Publish(PiWebHostStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, status);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await ShutdownAsync().ConfigureAwait(false);
        _disposed = true;
        _lifetime.Cancel();
        Task? recovery;
        lock (_recoverySync) recovery = _recoveryTask;
        if (recovery is not null)
        {
            try { await recovery.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _lifetime.Dispose();
        _http.Dispose();
        _gate.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed record RuntimeLaunch(string NodePath, IReadOnlyList<string> Arguments);
    private sealed record HealthResponse(
        [property: System.Text.Json.Serialization.JsonPropertyName("v")] int V,
        [property: System.Text.Json.Serialization.JsonPropertyName("ready")] bool Ready,
        [property: System.Text.Json.Serialization.JsonPropertyName("activeRuns")] int ActiveRuns);

    [LoggerMessage(LogLevel.Debug, "Pi Web: {Line}")]
    private static partial void LogPiOutput(ILogger logger, string line);

    [LoggerMessage(LogLevel.Warning, "Pi Web: {Line}")]
    private static partial void LogPiError(ILogger logger, string line);

    [LoggerMessage(LogLevel.Warning, "Pi Web startup attempt {Attempt} failed on port {Port}.")]
    private static partial void LogStartAttemptFailure(ILogger logger, Exception exception, int attempt, int port);

    [LoggerMessage(LogLevel.Warning, "Pi Web control call {Operation} failed during shutdown.")]
    private static partial void LogControlFailure(ILogger logger, Exception exception, string operation);

    [LoggerMessage(LogLevel.Error, "Pi Web automatic crash recovery failed.")]
    private static partial void LogRecoveryFailure(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Information, "Pi Web context revision {Revision} selected profile {ProfileId} ({DisplayName}).")]
    private static partial void LogContextChanged(ILogger logger, long revision, string profileId, string displayName);
}
