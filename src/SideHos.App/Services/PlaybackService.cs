using LibVLCSharp.Shared;

namespace SideHos.App.Services;

/// <summary>Owns the single LibVLC instance shared by every video in the panel.</summary>
public sealed class PlaybackService : IDisposable
{
    private readonly LibVLC _libVlc;
    private bool _disposed;

    public PlaybackService()
    {
        LibVLCSharp.Shared.Core.Initialize();
        _libVlc = new LibVLC(
            "--no-video-title-show",
            "--no-metadata-network-access",
            "--network-caching=1200");
    }

    public LibVLC LibVlc => _libVlc;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _libVlc.Dispose();
    }
}
