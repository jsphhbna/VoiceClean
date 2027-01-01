using Microsoft.Win32;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using VoiceClean.App.Services;
using VoiceClean.App.Tray;
using VoiceClean.App.ViewModels;
using VoiceClean.Audio.Engine;
using VoiceClean.Audio.Logging;
using VoiceClean.Core.State;

namespace VoiceClean.App;

public partial class App : Application
{
    private const string MutexName = @"Local\VoiceClean_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\VoiceClean_Activate_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activateCts;

    private BoundedFileLogger? _logger;
    private JsonSettingsStore? _settingsStore;
    private AppSettings? _settings;
    private SystemRoutingController? _routingController;
    private DualPipelineHost? _host;
    private TrayIconService? _tray;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private GlobalHotkeyService? _hotkeys;
    private bool _isExiting;
    private bool _shownMinimizeHint;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Enforce single instance so two processes never fight over IPolicyConfig or recovery_state.json
        _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                using var existing = EventWaitHandle.OpenExisting(ActivateEventName);
                existing.Set();
            }
            catch
            {
                // Existing instance may be starting up or shutting down
            }

            Shutdown(0);
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateCts = new CancellationTokenSource();
        StartActivationListener(_activateCts.Token);

        _logger = new BoundedFileLogger();
        _logger.Info("VoiceClean starting up.");

        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        SessionEnding += OnSessionEnding;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _settingsStore = new JsonSettingsStore();
        _settings = _settingsStore.LoadOrDefault();
        _settings.StartWithWindows = StartupRegistryService.IsEnabled();

        _routingController = new SystemRoutingController();
        var recoveryReport = _routingController.RecoverDirtySessionIfNeeded();
        if (recoveryReport is not null)
        {
            _logger.Warn($"Recovered dirty session from previous crash/End Task (Succeeded={recoveryReport.Succeeded}).");
            if (recoveryReport.Warnings.Count > 0)
            {
                _logger.Warn($"Recovery warnings: {string.Join("; ", recoveryReport.Warnings)}");
            }

            if (recoveryReport.Errors.Count > 0)
            {
                _logger.Error($"Recovery errors: {string.Join("; ", recoveryReport.Errors)}");
            }
        }

        _host = new DualPipelineHost(routing: _routingController);
        _tray = new TrayIconService();
        _tray.Initialize("VoiceClean — Off");

        _viewModel = new MainViewModel(
            _host,
            _settingsStore,
            _settings,
            _logger,
            _tray,
            dispatchToUi: action => Dispatcher.BeginInvoke(action));

        _mainWindow = new MainWindow(_viewModel);
        var hwnd = new WindowInteropHelper(_mainWindow).EnsureHandle();
        _hotkeys = new GlobalHotkeyService(hwnd);
        _hotkeys.HotkeyPressed += id => Dispatcher.BeginInvoke(() => _viewModel.HandleHotkeyTriggered(id));
        _viewModel.SetHotkeyApplier(() => _hotkeys.ApplyBindings(
            _settings.HotkeyToggleAudioPreset,
            _settings.HotkeyToggleMicDenoise,
            _settings.HotkeyToggleAllBypass,
            _settings.HotkeyTogglePower));
        _viewModel.ApplyConfiguredHotkeys();

        _mainWindow.Closing += (_, args) =>
        {
            if (!_isExiting)
            {
                args.Cancel = true;
                _mainWindow.Hide();
                if (!_shownMinimizeHint)
                {
                    _shownMinimizeHint = true;
                    _tray.ShowBalloon("VoiceClean", "Still running in the system tray. Right-click the icon to Exit.");
                }
            }
        };

        _tray.OpenWindowRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _tray.ToggleMasterRequested += () => Dispatcher.BeginInvoke(async () => await _viewModel.ToggleMasterAsync());
        _tray.ToggleAiDenoiseRequested += () => Dispatcher.BeginInvoke(() => _viewModel.ToggleAiDenoise());
        _tray.ToggleVoiceBoostRequested += () => Dispatcher.BeginInvoke(() => _viewModel.ToggleVoiceBoost());
        _tray.SetOutputModeRequested += mode => Dispatcher.BeginInvoke(() => _viewModel.SetOutputMode(mode));
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(async () => await ExitCleanlyAsync());

        var startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowMainWindow();
        }
        else
        {
            _logger.Info("Started minimized to system tray (--minimized).");
        }
    }

    private void StartActivationListener(CancellationToken token)
    {
        _ = Task.Run(() =>
        {
            WaitHandle[] waitHandles = [_activateEvent!, token.WaitHandle];
            while (!token.IsCancellationRequested)
            {
                var idx = WaitHandle.WaitAny(waitHandles);
                if (idx == 0)
                {
                    Dispatcher.BeginInvoke(ShowMainWindow);
                }
                else
                {
                    break;
                }
            }
        }, CancellationToken.None);
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null || _isExiting)
        {
            return;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
        _mainWindow.Focus();
    }

    private async Task ExitCleanlyAsync()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        _logger?.Info("VoiceClean exiting cleanly...");

        try
        {
            _activateCts?.Cancel();
            if (_host is not null)
            {
                await _host.DisposeAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("Error during host shutdown", ex);
            TryEmergencyRestore();
        }
        finally
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _hotkeys?.Dispose();
            _hotkeys = null;
            _viewModel?.Cleanup();
            _mainWindow?.Close();
            _tray?.Dispose();
            if (_logger is not null)
            {
                await _logger.DisposeAsync().ConfigureAwait(true);
            }

            ReleaseSingleInstance();
            Shutdown(0);
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (_host is null || _isExiting)
        {
            return;
        }

        if (e.Mode == PowerModes.Suspend)
        {
            _logger?.Info("Windows suspending — pausing active audio pipelines cleanly.");
            _host.HandlePowerSuspend();
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _logger?.Info("Windows resumed — scheduling audio pipeline recovery after settle delay.");
            _host.HandlePowerResume();
        }
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        _logger?.Info($"Windows session ending ({e.ReasonSessionEnding}); restoring defaults.");
        TryEmergencyRestore();
        _logger?.Dispose();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error("Unhandled WPF dispatcher exception", e.Exception);
        TryEmergencyRestore();
    }

    private void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        _logger?.Error("Unhandled AppDomain exception", e.ExceptionObject as Exception);
        TryEmergencyRestore();
        _logger?.Dispose();
    }

    private void TryEmergencyRestore()
    {
        try
        {
            _routingController?.RestoreDefaults();
        }
        catch
        {
            // recovery_state.json remains on disk for next-launch recovery
        }
    }

    private void ReleaseSingleInstance()
    {
        try { _activateCts?.Dispose(); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch
        {
            // Already released or not owned
        }
    }
}
