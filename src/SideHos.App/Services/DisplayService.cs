using SideHos.App.Models;

namespace SideHos.App.Services;

/// <summary>Enumerates monitors using physical pixels (the process is PerMonitorV2 aware).</summary>
public static class DisplayService
{
    public static IReadOnlyList<DisplayOption> GetDisplays()
    {
        var screens = System.Windows.Forms.Screen.AllScreens
            .OrderByDescending(screen => screen.Primary)
            .ThenBy(screen => screen.Bounds.X)
            .ThenBy(screen => screen.Bounds.Y)
            .ToList();

        var displays = new List<DisplayOption>(screens.Count);
        for (var index = 0; index < screens.Count; index++)
        {
            var screen = screens[index];
            var bounds = screen.Bounds;
            var scale = GetScale(bounds);
            var dpi = (int)Math.Round(96 * scale);
            var widthDip = (int)Math.Round(bounds.Width * 96.0 / dpi);
            var heightDip = (int)Math.Round(bounds.Height * 96.0 / dpi);
            var label = $"Display {index + 1}" + (screen.Primary ? " · Primary" : string.Empty);
            var detail = $"{bounds.Width} × {bounds.Height} · {Math.Round(scale * 100)}% scaling";

            displays.Add(new DisplayOption
            {
                Id = screen.DeviceName,
                Label = label,
                Detail = detail,
                X = bounds.X,
                Y = bounds.Y,
                WidthPixels = bounds.Width,
                HeightPixels = bounds.Height,
                Scale = scale,
                WidthDip = widthDip,
                HeightDip = heightDip,
                IsPrimary = screen.Primary,
            });
        }

        return displays;
    }

    private static double GetScale(System.Drawing.Rectangle bounds)
    {
        try
        {
            var center = new POINT { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
            var monitor = NativeMethods.MonitorFromPoint(center, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                // GetDpiForMonitor reports 96 for DPI-unaware callers (which is
                // what the UI thread is before the first window is created), so
                // prefer the scale factor API, which always reflects the
                // effective monitor scaling (150 means 150%).
                if (NativeMethods.GetScaleFactorForMonitor(monitor, out var scaleFactor) == 0 && scaleFactor > 0)
                {
                    return scaleFactor / 100.0;
                }

                if (NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 &&
                    dpiX > 0)
                {
                    return dpiX / 96.0;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Fall through to the 96 DPI assumption.
        }

        return 1.0;
    }
}
