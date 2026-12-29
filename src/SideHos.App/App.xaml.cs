using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SideHos.App.Services;
using SideHos.App.ViewModels;
using SideHos.Core.Settings;

namespace SideHos.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\SideHos.SingleInstance";
    private const string ActivateEventName = @"Local\SideHos.Activate";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private Thread? _activateThread;
    private bool _ownsMutex;
    private bool _isExiting;
    private bool _cleanedUp;
    private DispatcherQueue? _dispatcherQueue;
    private PlaybackService? _playbackService;
    private MainViewModel? _viewModel;
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        base.OnLaunched(args);
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            // Single instance: signal the running SideHos to restore from the tray and take focus.
            try
            {
                using var activate = EventWaitHandle.OpenExisting(ActivateEventName);
                activate.Set();
            }
            catch
            {
                try
                {
                    using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
                    activate.Set();
                }
                catch
                {
                    // The other instance is still starting; it will show itself.
                }
            }

            Exit();
            return;
        }

        try
        {
            _playbackService = new PlaybackService();
            var displays = DisplayService.GetDisplays();
            _viewModel = new MainViewModel(new SettingsStore(), _playbackService, displays);

            var window = new MainWindow(_viewModel);
            _window = window;
            window.Closed += OnMainWindowClosed;
            window.Activate();

            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _activateThread = new Thread(() =>
            {
                var waitHandle = _activateEvent;
                if (waitHandle is null)
                {
                    return;
                }

                try
                {
                    while (waitHandle.WaitOne())
                    {
                        if (_isExiting)
                        {
                            break;
                        }

                        _dispatcherQueue?.TryEnqueue(() =>
                        {
                            if (!_isExiting)
                            {
                                _window?.RestoreFromTray();
                            }
                        });
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Shutting down.
                }
            })
            {
                IsBackground = true,
                Name = "SideHos activation",
            };
            _activateThread.Start();
        }
        catch (Exception ex)
        {
            NativeMethods.MessageBoxW(
                IntPtr.Zero,
                $"SideHos could not start.\n\n{ex.Message}",
                "SideHos",
                NativeMethods.MB_OK | NativeMethods.MB_ICONERROR);
            Cleanup();
            Exit();
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        NativeMethods.MessageBoxW(
            IntPtr.Zero,
            $"SideHos hit an unexpected problem and needs to close.\n\n{e.Exception?.Message}",
            "SideHos",
            NativeMethods.MB_OK | NativeMethods.MB_ICONERROR);
        e.Handled = true;
        _isExiting = true;
        _window?.CloseForExit();
        Cleanup();
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        _isExiting = true;
        Cleanup();
    }

    private void Cleanup()
    {
        if (_cleanedUp)
        {
            return;
        }

        _cleanedUp = true;
        try
        {
            _activateEvent?.Set();
            _activateEvent?.Dispose();
        }
        catch
        {
            // Best effort while exiting.
        }

        _activateEvent = null;

        try
        {
            _viewModel?.Dispose();
        }
        catch (Exception)
        {
            // The process is exiting; release the remaining resources best-effort.
        }

        try
        {
            _playbackService?.Dispose();
        }
        catch (Exception)
        {
            // Ignore native teardown failures during exit.
        }

        if (_ownsMutex && _instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // The mutex was already released.
            }
        }

        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }
}
