using LibVLCSharp.Shared;

namespace SideHos.App.Services;

/// <summary>
/// Initializes the native LibVLC libraries once and creates one LibVLC instance
/// per WinUI video surface. LibVLCSharp.WinUI binds a LibVLC instance to the
/// swap chain of its VideoView, so each view needs its own instance.
/// </summary>
public sealed class PlaybackService : IDisposable
{
    private static bool _initialized;
    private static readonly object InitGate = new();

    public PlaybackService()
    {
        if (_initialized)
        {
            return;
        }

        lock (InitGate)
        {
            if (!_initialized)
            {
                LibVLCSharp.Shared.Core.Initialize();
                _initialized = true;
            }
        }
    }

    public LibVLC CreateLibVlc(string[] swapChainOptions)
    {
        var options = new List<string>
        {
            "--no-video-title-show",
            "--no-metadata-network-access",
            "--network-caching=1200",
        };
        options.AddRange(swapChainOptions);
        return new LibVLC(enableDebugLogs: false, options.ToArray());
    }

    public void Dispose()
    {
        // LibVLC instances are owned and disposed by their video items.
    }
}
