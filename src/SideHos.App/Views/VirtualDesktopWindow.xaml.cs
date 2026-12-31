using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using SideHos.App.Services;
using Windows.Graphics;
using WinRT.Interop;

namespace SideHos.App.Views;

/// <summary>
/// Borderless temporary virtual desktop that fills the area next to the side
/// panel. It stays behind normal windows so borderless fullscreen games show in
/// front of it, and it only has a close button.
/// </summary>
public partial class VirtualDesktopWindow : Window
{
    private readonly MainWindow _mainWindow;
    private readonly IntPtr _hwnd;
    private readonly NativeMethods.SubclassProc _subclassProc;

    public VirtualDesktopWindow(MainWindow mainWindow)
    {
        _mainWindow = mainWindow;
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        AppWindow.Title = "SideHos Virtual Desktop";
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = false;
        }

        NativeMethods.RemoveWindowFrame(_hwnd);
        NativeMethods.MakeNonActivating(_hwnd);

        _subclassProc = WndProc;
        NativeMethods.SetWindowSubclass(_hwnd, _subclassProc, (UIntPtr)2, IntPtr.Zero);

        Closed += Window_Closed;
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        SetWallpaper();
        UpdateBounds();
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        SendToBottom();
    }

    /// <summary>Locks this window to the work area next to the side panel, in physical pixels.</summary>
    public void UpdateBounds()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var area = _mainWindow.GetMaximizedAreaPixels();
        if (area.IsEmpty)
        {
            return;
        }

        try
        {
            AppWindow.MoveAndResize(new RectInt32(area.Left, area.Top, area.Width, area.Height));
        }
        catch
        {
            // Keep the current bounds if the presenter rejects the move.
        }
    }

    /// <summary>Keeps the virtual desktop behind other windows so games render in front of it.</summary>
    private void SendToBottom()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_BOTTOM,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE |
            NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_NOOWNERZORDER);
    }

    private void SetWallpaper()
    {
        var path = NativeMethods.GetDesktopWallpaperPath();
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            return;
        }

        try
        {
            WallpaperImage.Source = new BitmapImage(new Uri(path));
        }
        catch
        {
            // Keep the solid background if the wallpaper cannot be loaded.
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Close();
        args.Handled = true;
    }

    private IntPtr WndProc(
        IntPtr hwnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        IntPtr uIdSubclass,
        IntPtr dwRefData)
    {
        switch ((int)msg)
        {
            case NativeMethods.WM_MOUSEACTIVATE:
                // Clicks on the virtual desktop must not take focus from a game.
                return new IntPtr(NativeMethods.MA_NOACTIVATE);

            case NativeMethods.WM_WINDOWPOSCHANGING:
                var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if (pos.hwndInsertAfter != NativeMethods.HWND_BOTTOM)
                {
                    pos.hwndInsertAfter = NativeMethods.HWND_BOTTOM;
                    Marshal.StructureToPtr(pos, lParam, fDeleteOld: false);
                }
                break;
        }

        return NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        Closed -= Window_Closed;
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.RemoveWindowSubclass(_hwnd, _subclassProc, (UIntPtr)2);
        }
    }
}
