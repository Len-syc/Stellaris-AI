using System.Diagnostics;
using System.Windows;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StellarisAIBridge.App.ViewModels;
using StellarisAIBridge.App.Services;
using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Infrastructure.Configuration;
using StellarisAIBridge.Infrastructure.Logging;
using StellarisAIBridge.Infrastructure.Repository;
using StellarisAIBridge.Infrastructure.Services;

namespace StellarisAIBridge.App;

public partial class App
{
    private const string SingleInstanceMutexName = "StellarisAIBridge.SingleInstance";
    private const int SwRestore = 9;

    private IHost? _host;
    private Mutex? _singleInstanceMutex;
    public static IServiceProvider Services => ((App)Current)._host?.Services ?? throw new InvalidOperationException("Application services are not available.");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!TryAcquireSingleInstance())
        {
            TryActivateExistingInstance();
            Shutdown();
            return;
        }

        try
        {
            var paths = RuntimePaths.Default;
            var settings = new BridgeSettingsStore(paths);
            await settings.LoadAsync().ConfigureAwait(true);
            Environment.SetEnvironmentVariable("STELLARIS_SKILLS_PATH", Path.Combine(AppContext.BaseDirectory, "skills"));
            _host = Host.CreateDefaultBuilder()
                .ConfigureLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.AddProvider(new BridgeFileLoggerProvider(paths));
                })
                .ConfigureServices(services =>
                {
                    services.AddSingleton(paths);
                    services.AddSingleton<IBridgeSettingsStore>(settings);
                    services.AddSingleton(settings);
                    services.AddSingleton<SqliteBridgeRepository>();
                    services.AddSingleton<IGameStateRepository>(provider => provider.GetRequiredService<SqliteBridgeRepository>());
                    services.AddSingleton<IAuditRepository>(provider => provider.GetRequiredService<SqliteBridgeRepository>());
                    services.AddSingleton<ILiveLogMonitor>(provider =>
                    {
                        var bridgeSettings = provider.GetRequiredService<IBridgeSettingsStore>();
                        return new LiveLogMonitor(
                            () => Path.Combine(bridgeSettings.Current.LogDirectory, "game.log"),
                            () => bridgeSettings.Current.SnapshotTimeoutSeconds);
                    });
                    services.AddSingleton<ISavePreviewService, SavePreviewService>();
                    services.AddSingleton<IStellarisSaveIndexer, StellarisSaveIndexer>();
                    services.AddSingleton<ISaveProfileService>(provider => new SaveProfileService(
                        provider.GetRequiredService<RuntimePaths>(),
                        provider.GetRequiredService<IBridgeSettingsStore>(),
                        provider.GetRequiredService<ISavePreviewService>(),
                        provider.GetRequiredService<IStellarisSaveIndexer>()));
                    services.AddSingleton<BridgeService>();
                    services.AddSingleton<IBridgeService>(provider => provider.GetRequiredService<BridgeService>());
                    services.AddHostedService<BridgeHostedService>();
                    services.AddSingleton<OverviewViewModel>();
                    services.AddSingleton<PiAdvisorViewModel>();
                    services.AddSingleton<SaveManagerViewModel>();
                    services.AddSingleton<SaveManagerWebStateService>();
                    services.AddSingleton<KnowledgeStateService>();
                    services.AddSingleton<KnowledgeViewModel>();
                    services.AddSingleton<AuditViewModel>();
                    services.AddSingleton<SettingsViewModel>();
                    services.AddSingleton<DashboardStateService>();
                    services.AddSingleton<ShellViewModel>();
                    services.AddSingleton<DashboardViewModel>();
                    services.AddTransient<DashboardWebSession>();
                    services.AddTransient<KnowledgeWebSession>();
                    services.AddTransient<PiWebViewSession>();
                    services.AddTransient<SaveManagerWebSession>();
                    services.AddSingleton<GlobalHotkeyService>();
                    services.AddSingleton<PiWebHostService>();
                    services.AddSingleton<IPiWebHost>(provider => provider.GetRequiredService<PiWebHostService>());
                    services.AddSingleton<LegacyAiCleanupService>();
                    services.AddSingleton<SavePreviewDialogService>();
                    services.AddSingleton<IUpdateService, UpdateService>();
                    services.AddSingleton<MainWindow>();
                })
                .Build();
            var repository = _host.Services.GetRequiredService<SqliteBridgeRepository>();
            await repository.InitializeAsync(CancellationToken.None).ConfigureAwait(true);
            await _host.Services.GetRequiredService<LegacyAiCleanupService>().RunAsync().ConfigureAwait(true);
            var piWebHost = _host.Services.GetRequiredService<IPiWebHost>();
            await piWebHost.StartAsync().ConfigureAwait(true);
            var saveProfiles = _host.Services.GetRequiredService<ISaveProfileService>();
            await saveProfiles.InitializeAsync().ConfigureAwait(true);
            await piWebHost.SetContextAsync(saveProfiles.ActiveProfile).ConfigureAwait(true);
            await _host.StartAsync().ConfigureAwait(true);
            var window = _host.Services.GetRequiredService<MainWindow>();
            window.DataContext = _host.Services.GetRequiredService<ShellViewModel>();
            MainWindow = window;
            window.Show();
            await _host.Services.GetRequiredService<ShellViewModel>().InitializeAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            System.Windows.MessageBox.Show(exception.Message, "Stellaris AI Bridge", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        var host = _host;
        _host = null;
        if (host is not null)
        {
            try
            {
                host.Services.GetRequiredService<IPiWebHost>()
                    .ShutdownAsync()
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceError($"Pi Web shutdown failed: {exception}");
            }

            try
            {
                host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceError($"Application host shutdown failed: {exception}");
            }
            finally
            {
                try { host.Dispose(); }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError($"Application host disposal failed: {exception}");
                }
            }
        }

        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // The mutex is released automatically if startup failed or the process is terminating.
        }
        finally
        {
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }

    private bool TryAcquireSingleInstance()
    {
        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
        if (createdNew) return true;

        _singleInstanceMutex.Dispose();
        _singleInstanceMutex = null;
        return false;
    }

    private static void TryActivateExistingInstance()
    {
        try
        {
            var currentProcessId = Environment.ProcessId;
            foreach (var process in Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName))
            {
                using (process)
                {
                    if (process.Id == currentProcessId || process.MainWindowHandle == IntPtr.Zero) continue;
                    ShowWindow(process.MainWindowHandle, SwRestore);
                    SetForegroundWindow(process.MainWindowHandle);
                    return;
                }
            }
        }
        catch
        {
            // A second launch should still exit even if the existing window cannot be activated.
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr windowHandle, int command);
}
