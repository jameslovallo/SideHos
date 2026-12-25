using System.Windows;
using System.Windows.Threading;
using SideHos.App.Services;
using SideHos.App.ViewModels;
using SideHos.Core.Settings;

namespace SideHos.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\SideHos.SingleInstance";

    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private PlaybackService? _playbackService;
    private MainViewModel? _viewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            MessageBox.Show(
                "SideHos is already running. Use the existing panel or its Firefox extension.",
                "SideHos",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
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
            MainWindow = window;
            window.Show();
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
