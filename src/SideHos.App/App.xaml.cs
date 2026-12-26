using System.Windows;
using System.Windows.Threading;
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
    private PlaybackService? _playbackService;
    private MainViewModel? _viewModel;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            // ShowMo-style single instance: signal the running SideHos to
            // restore from the tray and take focus instead of showing a dialog.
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

            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            _playbackService = new PlaybackService();
            var displays = DisplayService.GetDisplays();
            _viewModel = new MainViewModel(new SettingsStore(), _playbackService, displays);

            var window = new MainWindow(_viewModel);
            _window = window;
            MainWindow = window;
            window.Show();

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

                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!_isExiting)
                            {
                                _window?.RestoreFromTray();
                            }
                        }));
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
            MessageBox.Show(
                $"SideHos could not start.\n\n{ex.Message}",
                "SideHos",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"SideHos hit an unexpected problem and needs to close.\n\n{e.Exception.Message}",
            "SideHos",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;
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

        base.OnExit(e);
    }
}
