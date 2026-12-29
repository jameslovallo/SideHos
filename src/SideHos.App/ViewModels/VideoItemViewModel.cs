using System.Diagnostics;
using System.IO;
using Microsoft.UI.Dispatching;
using LibVLCSharp.Shared;
using SideHos.App.Services;
using SideHos.Core.Formatting;
using SideHos.Core.Models;
using SideHos.Core.Proxy;

namespace SideHos.App.ViewModels;

/// <summary>
/// State and controls for one video in the stack. All LibVLC callbacks are
/// marshalled onto the WinUI dispatcher before touching bound properties.
/// </summary>
public sealed class VideoItemViewModel : ObservableObject, IDisposable
{
    private const string PlayGlyphCode = "\uE768";
    private const string PauseGlyphCode = "\uE769";
    private const string VolumeGlyphCode = "\uE767";
    private const string MuteGlyphCode = "\uE74F";
    private const string HeartGlyphCode = "\uEB51";
    private const string HeartFillGlyphCode = "\uEB52";

    private readonly PlaybackService _playback;
    private readonly StreamSessionRegistry _registry;
    private readonly StreamSession _session;
    private readonly string _proxyUrl;
    private readonly DispatcherQueue _dispatcher;
    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private readonly bool? _isLiveHint;
    private readonly Action<VideoItemViewModel>? _toggleFavorite;
    private readonly Action<VideoItemViewModel>? _toggleRecord;
    private readonly Action<VideoItemViewModel>? _openMaximized;

    private bool _viewReady;
    private bool _started;
    private bool _disposed;
    private bool _isSeeking;
    private bool _pausedForTray;
    private bool _pausedForMaximized;
    private bool _isFavorite;
    private bool _canFavorite;
    private bool _isRecording;
    private string _recordingStatus = string.Empty;
    private bool _isPlaying;
    private bool _isPaused;
    private bool _isBuffering;
    private bool _isStarting;
    private bool _hasError;
    private bool _isEnded;
    private bool _isMuted;
    private string _errorMessage = string.Empty;
    private string _statusText = "Ready";
    private double _positionSeconds;
    private double _durationSeconds;
    private int _volume = 80;

    public VideoItemViewModel(
        PlaybackService playback,
        StreamSessionRegistry registry,
        string apiBaseUrl,
        NormalizedVideoRequest request,
        Action<VideoItemViewModel>? toggleFavorite = null,
        Action<VideoItemViewModel>? toggleRecord = null,
        Action<VideoItemViewModel>? openMaximized = null)
    {
        _playback = playback;
        _registry = registry;
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("SideHos must create videos on its UI thread.");
        _toggleFavorite = toggleFavorite;
        _toggleRecord = toggleRecord;
        _openMaximized = openMaximized;

        Id = Guid.NewGuid().ToString("N")[..12];
        Title = request.Title;
        Kind = request.Kind;
        KindLabel = BuildKindLabel(request);
        Host = request.Url.Host;
        SourceUrl = request.Url.AbsoluteUri;
        PageUrl = request.PageUrl?.AbsoluteUri;
        RefererUrl = request.Referer?.AbsoluteUri ?? PageUrl;
        Request = request;
        IsHlsOrDash = request.Kind is StreamKind.Hls or StreamKind.Dash;
        _isLiveHint = request.IsLive;

        if (request.Duration is { } duration)
        {
            _durationSeconds = duration.TotalSeconds;
        }

        _session = registry.Create(request);
        try
        {
            _proxyUrl = new ProxyUrlBuilder(apiBaseUrl).Build(_session, request.Url);
        }
        catch
        {
            registry.Remove(_session.Token);
            throw;
        }

        TogglePlayCommand = new RelayCommand(TogglePlay);
        ToggleMuteCommand = new RelayCommand(ToggleMute);
        ToggleFavoriteCommand = new RelayCommand(ToggleFavorite, () => CanFavorite);
        ToggleRecordCommand = new RelayCommand(ToggleRecord);
        OpenPageCommand = new RelayCommand(OpenPage);
        OpenMaximizedCommand = new RelayCommand(RequestMaximize);
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(this, this));
        RetryCommand = new RelayCommand(Retry);
        Autoplay = request.Autoplay;
    }

    /// <summary>Raised synchronously before this video asks LibVLC to play or resume.</summary>
    public event EventHandler? PlaybackRequested;

    public event EventHandler? PlaybackStarted;
    public event EventHandler<VideoItemViewModel>? CloseRequested;

    public string Id { get; }
    public string Title { get; }
    public StreamKind Kind { get; }
    public string KindLabel { get; }
    public bool IsHlsOrDash { get; }
    public string Host { get; }
    public string SourceUrl { get; }
    public string? PageUrl { get; }
    public string? RefererUrl { get; }
    public NormalizedVideoRequest Request { get; }
    public bool Autoplay { get; }

    public MediaPlayer? MediaPlayer => _player;
    public StreamSession Session => _session;

    public RelayCommand TogglePlayCommand { get; }
    public RelayCommand ToggleMuteCommand { get; }
    public RelayCommand ToggleFavoriteCommand { get; }
    public RelayCommand ToggleRecordCommand { get; }
    public RelayCommand OpenPageCommand { get; }
    public RelayCommand OpenMaximizedCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand RetryCommand { get; }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                RaiseTransportDerived();
            }
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
            {
                RaiseTransportDerived();
            }
        }
    }

    public bool IsBuffering
    {
        get => _isBuffering;
        private set
        {
            if (SetProperty(ref _isBuffering, value))
            {
                RaiseTransportDerived();
            }
        }
    }

    public bool IsStarting
    {
        get => _isStarting;
        private set
        {
            if (SetProperty(ref _isStarting, value))
            {
                RaiseTransportDerived();
            }
        }
    }

    public bool HasError
    {
        get => _hasError;
        private set
        {
            if (SetProperty(ref _hasError, value))
            {
                OnPropertyChanged(nameof(CanSeek));
            }
        }
    }

    public bool IsEnded
    {
        get => _isEnded;
        private set
        {
            if (SetProperty(ref _isEnded, value))
            {
                RaiseTransportDerived();
            }
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        private set
        {
            if (SetProperty(ref _isMuted, value))
            {
                OnPropertyChanged(nameof(MuteGlyph));
            }
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>Playing, buffering, or connecting; used for the play-all/pause-all state.</summary>
    public bool IsPlaybackActive => IsPlaying || IsBuffering || IsStarting;

    public string PlayPauseGlyph => IsPlaybackActive ? PauseGlyphCode : PlayGlyphCode;
    public string MuteGlyph => IsMuted || Volume == 0 ? MuteGlyphCode : VolumeGlyphCode;

    public bool IsFavorite
    {
        get => _isFavorite;
        private set
        {
            if (SetProperty(ref _isFavorite, value))
            {
                OnPropertyChanged(nameof(FavoriteGlyph));
            }
        }
    }

    public bool CanFavorite
    {
        get => _canFavorite;
        private set
        {
            if (SetProperty(ref _canFavorite, value))
            {
                ToggleFavoriteCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string FavoriteGlyph => IsFavorite ? HeartFillGlyphCode : HeartGlyphCode;

    public bool IsRecording
    {
        get => _isRecording;
        private set
        {
            if (SetProperty(ref _isRecording, value))
            {
                OnPropertyChanged(nameof(RecordLabel));
            }
        }
    }

    public string RecordingStatus
    {
        get => _recordingStatus;
        private set => SetProperty(ref _recordingStatus, value);
    }

    public string RecordLabel => IsRecording ? "Stop" : "Record";

    public double PositionSeconds
    {
        get => _positionSeconds;
        set
        {
            var maximum = Math.Max(_durationSeconds, 0);
            var clamped = Math.Clamp(value, 0, maximum);
            if (!SetProperty(ref _positionSeconds, clamped))
            {
                return;
            }

            OnPropertyChanged(nameof(PositionText));

            // Slider-driven updates seek immediately unless a thumb drag is in progress
            // or the change came from LibVLC's own TimeChanged event.
            if (!_isSeeking && _started && !_disposed && CanSeek && _durationSeconds > 0)
            {
                TrySeek(clamped);
            }
        }
    }

    public double DurationSeconds => _durationSeconds;
    public string PositionText => TimeFormatter.Format(_positionSeconds);
    public string DurationText => _durationSeconds > 0 ? TimeFormatter.Format(_durationSeconds) : "--:--";
    public double ProgressMaximum => Math.Max(_durationSeconds, 1);
    public bool CanSeek => _durationSeconds > 0 && _started && !HasError && !_disposed;

    /// <summary>
    /// Live streams have no meaningful seek position. The extension marks live
    /// HLS playlists explicitly; a manually added stream that never reports a
    /// duration is also treated as live.
    /// </summary>
    public bool IsLive => _isLiveHint == true || (_isLiveHint is null && _started && _durationSeconds <= 0);

    /// <summary>Shows the seek/progress row only for pre-recorded videos.</summary>
    public bool ShowProgress => !IsLive && (_isLiveHint == false || _durationSeconds > 0);

    /// <summary>Live HLS streams show Record/Stop instead of pause.</summary>
    public bool ShowRecordButton => IsLive && Kind == StreamKind.Hls;

    public bool ShowPlayPauseButton => !ShowRecordButton;

    public int Volume
    {
        get => _volume;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (!SetProperty(ref _volume, clamped))
            {
                return;
            }

            if (!_disposed && _player is { } player)
            {
                try
                {
                    player.Volume = clamped;
                    if (clamped > 0 && IsMuted)
                    {
                        IsMuted = false;
                        player.Mute = false;
                    }
                }
                catch (Exception)
                {
                    // The native player can disappear during shutdown; the value still sticks in the UI.
                }
            }

            OnPropertyChanged(nameof(MuteGlyph));
        }
    }

    /// <summary>
    /// Sets the height in physical pixels of the sidebar video surface so adaptive
    /// HLS/DASH streams can pick the resolution that fits the panel.
    /// </summary>
    public void SetTargetHeight(int heightPixels)
    {
        if (_disposed || heightPixels <= 0)
        {
            return;
        }

        _session.TargetHeight = heightPixels;
    }

    /// <summary>
    /// Called by the WinUI video card once its VideoView swap chain is ready.
    /// Each view gets its own LibVLC instance bound to that swap chain.
    /// </summary>
    public void AttachView(string[] swapChainOptions)
    {
        if (_disposed || _viewReady)
        {
            return;
        }

        try
        {
            _libVlc = _playback.CreateLibVlc(swapChainOptions);
            var player = new MediaPlayer(_libVlc)
            {
                Volume = _volume,
                Mute = false,
            };
            _player = player;
            player.Playing += OnPlaying;
            player.Paused += OnPaused;
            player.Stopped += OnStopped;
            player.EndReached += OnEndReached;
            player.EncounteredError += OnEncounteredError;
            player.Buffering += OnBuffering;
            player.TimeChanged += OnTimeChanged;
            player.LengthChanged += OnLengthChanged;
            _viewReady = true;

            if (Autoplay && !_started && !_disposed)
            {
                StartPlayback();
            }
        }
        catch (Exception ex)
        {
            SetError($"Playback could not start. {ex.Message}");
        }
    }

    /// <summary>Releases the player and LibVLC instance when its WinUI VideoView unloads.</summary>
    public void DetachView()
    {
        if (_disposed)
        {
            return;
        }

        _viewReady = false;
        _started = false;
        _pausedForTray = false;
        _pausedForMaximized = false;
        ReleasePlayer();
        IsStarting = false;
        IsBuffering = false;
        IsPlaying = false;
        IsPaused = false;
    }

    private void ReleasePlayer()
    {
        var player = _player;
        _player = null;
        if (player is not null)
        {
            player.Playing -= OnPlaying;
            player.Paused -= OnPaused;
            player.Stopped -= OnStopped;
            player.EndReached -= OnEndReached;
            player.EncounteredError -= OnEncounteredError;
            player.Buffering -= OnBuffering;
            player.TimeChanged -= OnTimeChanged;
            player.LengthChanged -= OnLengthChanged;

            try
            {
                player.Stop();
            }
            catch (Exception)
            {
                // Player may already be stopped.
            }

            try
            {
                player.Dispose();
            }
            catch (Exception)
            {
                // Native teardown is best-effort.
            }
        }

        var libVlc = _libVlc;
        _libVlc = null;
        try
        {
            libVlc?.Dispose();
        }
        catch (Exception)
        {
            // LibVLC disposal is best-effort.
        }
    }

    /// <summary>Updates the favorite heart on this card from the favorites list.</summary>
    public void SetFavoriteState(bool isFavorite, bool canFavorite)
    {
        CanFavorite = canFavorite;
        IsFavorite = isFavorite;
    }

    public void SetRecording(bool recording) => IsRecording = recording;

    public void SetRecordingStatus(string status) => RecordingStatus = status;

    /// <summary>Makes the player crop and fill a surface with the given aspect ratio (object-cover).</summary>
    public void SetCropGeometry(double width, double height)
    {
        if (_disposed || width <= 0 || height <= 0)
        {
            return;
        }

        try
        {
            var w = Math.Max(1, (int)Math.Round(width));
            var h = Math.Max(1, (int)Math.Round(height));
            var divisor = GreatestCommonDivisor(w, h);
            if (_player is { } player)
            {
                player.CropGeometry = $"{w / divisor}:{h / divisor}";
            }
        }
        catch (Exception)
        {
            // Cropping is cosmetic; keep playing if the native player rejects it.
        }
    }

    private static int GreatestCommonDivisor(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return Math.Max(1, a);
    }

    /// <summary>Pauses the sidebar card while its stream plays in the maximized view.</summary>
    public void PauseForMaximized()
    {
        if (_disposed || _pausedForMaximized || HasError || IsEnded || IsPaused)
        {
            return;
        }

        if (!IsPlaying && !IsBuffering && !IsStarting)
        {
            return;
        }

        _pausedForMaximized = true;
        try
        {
            if (_player is not { } player)
            {
                _pausedForMaximized = false;
                return;
            }

            player.SetPause(true);
        }
        catch (Exception)
        {
            _pausedForMaximized = false;
        }
    }

    public void ResumeFromMaximized()
    {
        if (_disposed || !_pausedForMaximized)
        {
            return;
        }

        _pausedForMaximized = false;
        try
        {
            _player?.SetPause(false);
        }
        catch (Exception)
        {
            // The stream may already be closing.
        }
    }

    public void BeginSeek() => _isSeeking = true;

    public void EndSeek(double seconds)
    {
        _isSeeking = false;
        if (CanSeek && _durationSeconds > 0)
        {
            var clamped = Math.Clamp(seconds, 0, _durationSeconds);
            SetPositionFromPlayer(clamped);
            TrySeek(clamped);
        }
    }

    public void TogglePlay()
    {
        if (_disposed || !_viewReady)
        {
            return;
        }

        _pausedForTray = false;
        try
        {
            if (HasError || IsEnded)
            {
                Retry();
                return;
            }

            if (_player is not { } player)
            {
                return;
            }

            if (IsPlaying || IsBuffering || IsStarting)
            {
                player.SetPause(true);
            }
            else if (IsPaused)
            {
                PlaybackRequested?.Invoke(this, EventArgs.Empty);
                player.SetPause(false);
            }
            else
            {
                StartPlayback();
            }
        }
        catch (Exception ex)
        {
            SetError($"Playback could not be controlled. {ex.Message}");
        }
    }

    /// <summary>Pauses a playing video when the panel hides to the tray so it can resume on restore.</summary>
    public void PauseForTray()
    {
        // A stream that is recording keeps playing while the panel is in the tray.
        if (_disposed || _pausedForTray || IsRecording || HasError || IsEnded || IsPaused)
        {
            return;
        }

        if (!IsPlaying && !IsBuffering && !IsStarting)
        {
            return;
        }

        _pausedForTray = true;
        try
        {
            if (_player is not { } player)
            {
                _pausedForTray = false;
                return;
            }

            player.SetPause(true);
        }
        catch (Exception)
        {
            _pausedForTray = false;
        }
    }

    /// <summary>Resumes a video that was paused by <see cref="PauseForTray"/> when the panel returns.</summary>
    public void ResumeFromTray()
    {
        if (_disposed || !_pausedForTray)
        {
            return;
        }

        _pausedForTray = false;
        if (!IsPaused && !IsPlaybackActive)
        {
            return;
        }

        try
        {
            // Do not raise PlaybackRequested here; resuming several videos must
            // not make the pause-others coordination pause each other.
            _player?.SetPause(false);
        }
        catch (Exception ex)
        {
            SetError($"Playback could not be resumed. {ex.Message}");
        }
    }

    /// <summary>Pauses this video without raising PlaybackStarted (used by pause-all / solo playback).</summary>
    public void PauseFromCoordinator()
    {
        if (_disposed || HasError || IsEnded || IsPaused)
        {
            return;
        }

        if (IsPlaying || IsBuffering || IsStarting)
        {
            try
            {
                _player?.SetPause(true);
            }
            catch (Exception)
            {
                // Ignore races with a stream that is still opening.
            }
        }
    }

    public void Retry()
    {
        if (_disposed || !_viewReady)
        {
            return;
        }

        HasError = false;
        ErrorMessage = string.Empty;
        IsEnded = false;
        _started = false;
        StartPlayback();
    }

    private void StartPlayback()
    {
        if (_disposed || !_viewReady || _player is not { } player || _libVlc is not { } libVlc)
        {
            return;
        }

        _started = true;
        _pausedForTray = false;
        _pausedForMaximized = false;
        HasError = false;
        ErrorMessage = string.Empty;
        IsEnded = false;
        IsPaused = false;
        IsPlaying = false;
        IsBuffering = false;
        IsStarting = true;
        SetPositionFromPlayer(0);
        StatusText = "Starting…";
        OnPropertyChanged(nameof(CanSeek));
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(ShowProgress));
        RaiseLiveDerived();

        // Tell the coordinator before LibVLC starts so it can pause the other
        // players first; otherwise two simultaneous autoplays can pause each
        // other when their Playing events race.
        PlaybackRequested?.Invoke(this, EventArgs.Empty);

        try
        {
            using var media = new Media(libVlc, new Uri(_proxyUrl));
            media.AddOption(":no-video-title-show");
            if (!player.Play(media))
            {
                SetError("This stream could not be opened.");
            }
        }
        catch (Exception ex)
        {
            SetError($"This stream could not be opened. {ex.Message}");
        }
    }

    private void TrySeek(double seconds)
    {
        try
        {
            if (_player is { } player)
            {
                player.Time = (long)Math.Round(seconds * 1000);
            }
        }
        catch (Exception)
        {
            // Seeking is best-effort; the next TimeChanged event restores the real position.
        }
    }

    private void ToggleFavorite() => _toggleFavorite?.Invoke(this);

    private void ToggleRecord() => _toggleRecord?.Invoke(this);

    private void RequestMaximize() => _openMaximized?.Invoke(this);

    private void OpenPage()
    {
        var url = PageUrl ?? SourceUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // The default browser could not be opened.
        }
    }

    private void RaiseLiveDerived()
    {
        OnPropertyChanged(nameof(ShowRecordButton));
        OnPropertyChanged(nameof(ShowPlayPauseButton));
    }

    private void ToggleMute()
    {
        if (_disposed || _player is not { } player)
        {
            return;
        }

        try
        {
            var muted = !IsMuted;
            player.Mute = muted;
            IsMuted = muted;
        }
        catch (Exception)
        {
            // Ignore native failures while closing.
        }
    }

    private void SetError(string message)
    {
        _started = false;
        _pausedForTray = false;
        _pausedForMaximized = false;
        IsStarting = false;
        IsBuffering = false;
        IsPlaying = false;
        IsPaused = false;
        HasError = true;
        ErrorMessage = message;
        StatusText = "Error";
        OnPropertyChanged(nameof(CanSeek));
    }

    private void RaiseTransportDerived()
    {
        OnPropertyChanged(nameof(IsPlaybackActive));
        OnPropertyChanged(nameof(PlayPauseGlyph));
    }

    private void UpdateStatusText()
    {
        StatusText = IsStarting ? "Starting…"
            : IsBuffering ? "Buffering…"
            : IsPlaying ? "Playing"
            : IsPaused ? "Paused"
            : IsEnded ? "Ended"
            : HasError ? "Error"
            : "Ready";
    }

    private void SetPositionFromPlayer(double seconds)
    {
        var clamped = Math.Clamp(seconds, 0, Math.Max(_durationSeconds, 0));
        if (Math.Abs(_positionSeconds - clamped) < 0.0001)
        {
            return;
        }

        _positionSeconds = clamped;
        OnPropertyChanged(nameof(PositionSeconds));
        OnPropertyChanged(nameof(PositionText));
    }

    private void SetDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0 || Math.Abs(_durationSeconds - seconds) < 0.05)
        {
            return;
        }

        _durationSeconds = seconds;
        OnPropertyChanged(nameof(DurationSeconds));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(ProgressMaximum));
        OnPropertyChanged(nameof(CanSeek));
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(ShowProgress));
        RaiseLiveDerived();
    }

    private void OnUi(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
        }
    }

    private void OnPlaying(object? sender, EventArgs e) => OnUi(() =>
    {
        IsStarting = false;
        IsBuffering = false;
        HasError = false;
        IsEnded = false;
        IsPaused = false;
        IsPlaying = true;
        var lengthMs = _player?.Length ?? 0;
        if (lengthMs > 0)
        {
            SetDuration(lengthMs / 1000.0);
        }

        UpdateStatusText();
        OnPropertyChanged(nameof(CanSeek));
        PlaybackStarted?.Invoke(this, EventArgs.Empty);
    });

    private void OnPaused(object? sender, EventArgs e) => OnUi(() =>
    {
        IsStarting = false;
        IsBuffering = false;
        IsPlaying = false;
        IsPaused = true;
        UpdateStatusText();
    });

    private void OnStopped(object? sender, EventArgs e) => OnUi(() =>
    {
        IsStarting = false;
        IsBuffering = false;
        IsPlaying = false;
        IsPaused = false;
        _started = false;
        _pausedForTray = false;
        UpdateStatusText();
        OnPropertyChanged(nameof(CanSeek));
    });

    private void OnEndReached(object? sender, EventArgs e) => OnUi(() =>
    {
        IsStarting = false;
        IsBuffering = false;
        IsPlaying = false;
        IsPaused = false;
        _pausedForTray = false;
        IsEnded = true;
        SetPositionFromPlayer(_durationSeconds);
        UpdateStatusText();
    });

    private void OnEncounteredError(object? sender, EventArgs e) => OnUi(() =>
    {
        SetError("Playback failed. The stream may be offline, DRM-protected, or need a fresh sign-in. Try reopening it from Firefox.");
    });

    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs e) => OnUi(() =>
    {
        if (IsPaused)
        {
            return;
        }

        IsStarting = false;
        if (e.Cache < 100)
        {
            IsBuffering = true;
            StatusText = e.Cache > 0 ? $"Buffering {Math.Round(e.Cache)}%" : "Buffering…";
        }
        else
        {
            IsBuffering = false;
            UpdateStatusText();
        }
    });

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e) => OnUi(() =>
    {
        if (_isSeeking || IsEnded)
        {
            return;
        }

        SetPositionFromPlayer(e.Time / 1000.0);
    });

    private void OnLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e) => OnUi(() =>
    {
        if (e.Length > 0)
        {
            SetDuration(e.Length / 1000.0);
        }
    });

    private static string BuildKindLabel(NormalizedVideoRequest request)
    {
        switch (request.Kind)
        {
            case StreamKind.Hls:
                return "HLS";
            case StreamKind.Dash:
                return "DASH";
            case StreamKind.File:
                var extension = Path.GetExtension(request.Url.AbsolutePath).TrimStart('.').ToUpperInvariant();
                return extension.Length is > 0 and <= 5 ? extension : "VIDEO";
            default:
                return "STREAM";
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _viewReady = false;
        ReleasePlayer();
        _registry.Remove(_session.Token);
    }
}
