using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using SideHos.App.Models;
using SideHos.App.Services;
using SideHos.Core.Models;
using SideHos.Core.Proxy;
using SideHos.Core.Settings;
using SideHos.Core.Validation;

namespace SideHos.App.ViewModels;

/// <summary>
/// Screen-level view model: the video queue, panel settings, add-URL sheet and
/// the loopback bridge used by the Firefox extension.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly PlaybackService _playback;
    private readonly StreamSessionRegistry _registry = new();
    private readonly Dispatcher _dispatcher;
    private readonly RelayCommand _pauseAllCommand;

    private LocalApiServer? _apiServer;
    private StreamProxy? _proxy;
    private VideoItemViewModel? _activeVideo;
    private IReadOnlyList<DisplayOption> _displays;
    private DisplayOption _selectedDisplay;
    private AppSettings _settings;
    private int _panelWidth;
    private bool _pauseOthersOnPlay;
    private bool _isSettingsOpen;
    private bool _isAddPanelOpen;
    private string _addUrl = string.Empty;
    private string _addError = string.Empty;
    private bool _isAnyPlaying;
    private bool _isBridgeReady;
    private string _bridgeStatusText = "Bridge starting";
    private string _bridgeDetail = "The local bridge for the Firefox extension is starting.";
    private string _settingsNotice = string.Empty;
    private string _apiBaseUrl = $"http://127.0.0.1:{LocalApiServer.DefaultPort}";
    private bool _disposed;

    public MainViewModel(SettingsStore settingsStore, PlaybackService playback, IReadOnlyList<DisplayOption> displays)
    {
        _settingsStore = settingsStore;
        _playback = playback;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        _displays = displays.Count > 0 ? displays : [FallbackDisplay()];
        Displays = new ObservableCollection<DisplayOption>(_displays);

        _settings = settingsStore.Load();
        _selectedDisplay = Displays.FirstOrDefault(display => display.Id == _settings.DisplayId)
            ?? Displays.FirstOrDefault(display => display.IsPrimary)
            ?? Displays[0];

        _panelWidth = Math.Clamp(_settings.PanelWidthDip, AppSettings.MinPanelWidthDip, MaxPanelWidth);
        _pauseOthersOnPlay = _settings.PauseOthersOnPlay;

        OpenSettingsCommand = new RelayCommand(OpenSettings);
        CloseSettingsCommand = new RelayCommand(CloseSettings);
        OpenAddPanelCommand = new RelayCommand(OpenAddPanel);
        CloseAddPanelCommand = new RelayCommand(CloseAddPanel);
        AddManualUrlCommand = new RelayCommand(AddManualUrl);
        RestoreDefaultsCommand = new RelayCommand(RestoreDefaults);
        _pauseAllCommand = new RelayCommand(PauseAll, () => IsAnyPlaying);
    }

    /// <summary>Raised when the appbar should be re-reserved (width or display changed).</summary>
    public event Action? LayoutChanged;

    public ObservableCollection<VideoItemViewModel> Videos { get; } = [];
    public ObservableCollection<DisplayOption> Displays { get; }

    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand CloseSettingsCommand { get; }
    public RelayCommand OpenAddPanelCommand { get; }
    public RelayCommand CloseAddPanelCommand { get; }
    public RelayCommand AddManualUrlCommand { get; }
    public RelayCommand RestoreDefaultsCommand { get; }
    public RelayCommand PauseAllCommand => _pauseAllCommand;

    public int MinPanelWidth => AppSettings.MinPanelWidthDip;

    public int MaxPanelWidth => AppSettings.MaxWidthForDisplay(_selectedDisplay.WidthDip);

    public DisplayOption SelectedDisplay
    {
        get => _selectedDisplay;
        set
        {
            if (value is null || ReferenceEquals(_selectedDisplay, value) || !SetProperty(ref _selectedDisplay, value))
            {
                return;
            }

            OnPropertyChanged(nameof(MaxPanelWidth));

            var clamped = Math.Clamp(_panelWidth, MinPanelWidth, MaxPanelWidth);
            if (clamped != _panelWidth)
            {
                _panelWidth = clamped;
                OnPropertyChanged(nameof(PanelWidth));
                RaiseSizeSummaries();
            }

            SaveSettings();
            LayoutChanged?.Invoke();
        }
    }

    public int PanelWidth
    {
        get => _panelWidth;
        set
        {
            var clamped = Math.Clamp(value, MinPanelWidth, MaxPanelWidth);
            if (!SetProperty(ref _panelWidth, clamped))
            {
                return;
            }

            RaiseSizeSummaries();
            SaveSettings();
            LayoutChanged?.Invoke();
        }
    }

    public string WidthSummary => $"{PanelWidth} px wide";

    public string WidthDetail
    {
        get
        {
            var percent = _selectedDisplay.WidthDip > 0
                ? (int)Math.Round(100.0 * PanelWidth / _selectedDisplay.WidthDip)
                : 0;
            return $"{percent}% of your {_selectedDisplay.WidthDip} px display";
        }
    }

    public string SpaceSummary => SelectedDisplay is { } display
        ? $"Other windows maximize in the remaining {Math.Max(0, display.WidthDip - PanelWidth)} px."
        : string.Empty;

    public bool PauseOthersOnPlay
    {
        get => _pauseOthersOnPlay;
        set
        {
            if (SetProperty(ref _pauseOthersOnPlay, value))
            {
                SaveSettings();
            }
        }
    }

    public bool HasVideos => Videos.Count > 0;
    public bool IsEmpty => Videos.Count == 0;
    public int VideoCount => Videos.Count;
    public bool IsAnyPlaying => _isAnyPlaying;

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set
        {
            var changed = SetProperty(ref _isSettingsOpen, value);
            if (changed && value)
            {
                IsAddPanelOpen = false;
            }

            if (changed)
            {
                OnPropertyChanged(nameof(IsVideoStackVisible));
            }
        }
    }

    public bool IsAddPanelOpen
    {
        get => _isAddPanelOpen;
        set
        {
            var changed = SetProperty(ref _isAddPanelOpen, value);
            if (changed && value)
            {
                IsSettingsOpen = false;
            }

            if (changed)
            {
                OnPropertyChanged(nameof(IsVideoStackVisible));
            }
        }
    }

    /// <summary>
    /// The native video surfaces sit in their own HWNDs, which always render
    /// above WPF content. Collapse the stack while a sheet covers it so videos
    /// never bleed through the settings or add-URL overlay.
    /// </summary>
    public bool IsVideoStackVisible => !IsSettingsOpen && !IsAddPanelOpen;

    public string AddUrl
    {
        get => _addUrl;
        set
        {
            if (SetProperty(ref _addUrl, value) && AddError.Length > 0)
            {
                AddError = string.Empty;
            }
        }
    }

    public string AddError
    {
        get => _addError;
        private set
        {
            if (SetProperty(ref _addError, value))
            {
                OnPropertyChanged(nameof(HasAddError));
            }
        }
    }

    public bool HasAddError => AddError.Length > 0;

    public bool IsBridgeReady
    {
        get => _isBridgeReady;
        private set => SetProperty(ref _isBridgeReady, value);
    }

    public string BridgeStatusText
    {
        get => _bridgeStatusText;
        private set => SetProperty(ref _bridgeStatusText, value);
    }

    public string BridgeDetail
    {
        get => _bridgeDetail;
        private set => SetProperty(ref _bridgeDetail, value);
    }

    public string ApiBaseUrl
    {
        get => _apiBaseUrl;
        private set => SetProperty(ref _apiBaseUrl, value);
    }

    public string SettingsNotice
    {
        get => _settingsNotice;
        private set => SetProperty(ref _settingsNotice, value);
    }

    public bool HasSettingsNotice => SettingsNotice.Length > 0;

    /// <summary>Starts the loopback API on the first free port and wires up the stream proxy.</summary>
    public async Task StartBridgeAsync()
    {
        if (_apiServer is not null || _disposed)
        {
            return;
        }

        try
        {
            var server = await LocalApiServer.StartAsync(
                _registry,
                HandleExtensionAddAsync,
                GetVideosOnUiThread).ConfigureAwait(true);

            if (_disposed)
            {
                server.Dispose();
                return;
            }

            _apiServer = server;
            ApiBaseUrl = server.BaseUrl;
            _proxy = new StreamProxy(server.BaseUrl);
            server.AttachProxy(_proxy);

            IsBridgeReady = true;
            BridgeStatusText = "Bridge ready";
            BridgeDetail = $"Firefox extension bridge is listening on {ApiBaseUrl}.";
        }
        catch (Exception ex)
        {
            IsBridgeReady = false;
            BridgeStatusText = "Bridge off";
            BridgeDetail = $"The Firefox extension bridge could not start. {ex.Message}";
        }
    }

    /// <summary>Refreshes display metrics (DPI or monitor changes) while keeping the current selection when possible.</summary>
    public void RefreshDisplays(IReadOnlyList<DisplayOption> displays)
    {
        if (displays.Count == 0)
        {
            return;
        }

        var selectedId = _selectedDisplay.Id;
        _displays = displays;

        Displays.Clear();
        foreach (var display in displays)
        {
            Displays.Add(display);
        }

        var replacement = Displays.FirstOrDefault(display => display.Id == selectedId)
            ?? Displays.FirstOrDefault(display => display.IsPrimary)
            ?? Displays[0];

        if (!ReferenceEquals(replacement, _selectedDisplay))
        {
            _selectedDisplay = replacement;
            OnPropertyChanged(nameof(SelectedDisplay));
        }

        OnPropertyChanged(nameof(MaxPanelWidth));
        var clamped = Math.Clamp(_panelWidth, MinPanelWidth, MaxPanelWidth);
        if (clamped != _panelWidth)
        {
            _panelWidth = clamped;
            OnPropertyChanged(nameof(PanelWidth));
        }

        RaiseSizeSummaries();
        SaveSettings();
        LayoutChanged?.Invoke();
    }

    private void OpenSettings()
    {
        IsSettingsOpen = true;
    }

    private void CloseSettings()
    {
        IsSettingsOpen = false;
    }

    private void OpenAddPanel()
    {
        AddUrl = string.Empty;
        AddError = string.Empty;
        IsAddPanelOpen = true;
    }

    private void CloseAddPanel()
    {
        IsAddPanelOpen = false;
        AddError = string.Empty;
    }

    private void AddManualUrl()
    {
        var validation = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = AddUrl,
            Kind = StreamKindNames.Auto,
            Autoplay = true,
        });

        if (!validation.IsValid)
        {
            AddError = validation.Error ?? "Enter a valid video URL.";
            return;
        }

        var video = validation.Video!;
        if (Videos.Any(item => string.Equals(item.SourceUrl, video.Url.AbsoluteUri, StringComparison.Ordinal)))
        {
            AddError = "That video is already in the panel.";
            return;
        }

        try
        {
            CreateVideoItem(video);
            AddUrl = string.Empty;
            AddError = string.Empty;
            IsAddPanelOpen = false;
        }
        catch (Exception ex)
        {
            AddError = $"Couldn't add that video. {ex.Message}";
        }
    }

    private void RestoreDefaults()
    {
        var primary = Displays.FirstOrDefault(display => display.IsPrimary) ?? Displays[0];
        if (!ReferenceEquals(SelectedDisplay, primary))
        {
            SelectedDisplay = primary;
        }

        PauseOthersOnPlay = true;
        PanelWidth = Math.Clamp(AppSettings.DefaultPanelWidthDip, MinPanelWidth, MaxPanelWidth);
    }

    private void PauseAll()
    {
        _activeVideo = null;
        foreach (var item in Videos.ToList())
        {
            item.PauseFromCoordinator();
        }
    }

    private void SaveSettings()
    {
        _settings = new AppSettings
        {
            PanelWidthDip = PanelWidth,
            DisplayId = SelectedDisplay.Id,
            PauseOthersOnPlay = PauseOthersOnPlay,
        };

        try
        {
            _settingsStore.Save(_settings);
            SettingsNotice = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SettingsNotice = $"Settings could not be saved: {ex.Message}";
        }

        OnPropertyChanged(nameof(HasSettingsNotice));
    }

    private void RaiseSizeSummaries()
    {
        OnPropertyChanged(nameof(WidthSummary));
        OnPropertyChanged(nameof(WidthDetail));
        OnPropertyChanged(nameof(SpaceSummary));
    }

    private VideoItemViewModel CreateVideoItem(NormalizedVideoRequest request)
    {
        var item = new VideoItemViewModel(_playback, _registry, ApiBaseUrl, request);
        item.PlaybackRequested += OnItemPlaybackRequested;
        item.PlaybackStarted += OnItemPlaybackStarted;
        item.CloseRequested += OnItemCloseRequested;
        item.PropertyChanged += OnItemPropertyChanged;
        Videos.Add(item);

        RaiseQueueChanged();
        return item;
    }

    private void OnItemPlaybackRequested(object? sender, EventArgs e)
    {
        if (!PauseOthersOnPlay || sender is not VideoItemViewModel item)
        {
            return;
        }

        // The last video the user (or autoplay) asked to start wins. Pausing
        // the others now, before LibVLC has opened anything, avoids two
        // simultaneous autoplays pausing each other through racing events.
        _activeVideo = item;
        PauseOtherVideos(item);
    }

    private void OnItemPlaybackStarted(object? sender, EventArgs e)
    {
        if (!PauseOthersOnPlay || sender is not VideoItemViewModel item)
        {
            return;
        }

        if (_activeVideo is null)
        {
            _activeVideo = item;
        }

        if (!ReferenceEquals(_activeVideo, item))
        {
            // A late Playing event from a video that has already been replaced
            // by a newer start request: keep it paused instead of letting it
            // interrupt the active video.
            item.PauseFromCoordinator();
            return;
        }

        PauseOtherVideos(item);
    }

    private void PauseOtherVideos(VideoItemViewModel active)
    {
        foreach (var item in Videos.ToList())
        {
            if (!ReferenceEquals(item, active))
            {
                item.PauseFromCoordinator();
            }
        }
    }

    private void OnItemCloseRequested(object? sender, VideoItemViewModel item)
    {
        if (!Videos.Remove(item))
        {
            return;
        }

        if (ReferenceEquals(_activeVideo, item))
        {
            _activeVideo = null;
        }

        item.PlaybackRequested -= OnItemPlaybackRequested;
        item.PlaybackStarted -= OnItemPlaybackStarted;
        item.CloseRequested -= OnItemCloseRequested;
        item.PropertyChanged -= OnItemPropertyChanged;

        RaiseQueueChanged();

        // Let WPF unload the VideoCard (and detach its native surface) before the
        // LibVLC player is disposed.
        _dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(item.Dispose));
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VideoItemViewModel.IsPlaybackActive)
            or nameof(VideoItemViewModel.IsPlaying)
            or nameof(VideoItemViewModel.IsBuffering)
            or nameof(VideoItemViewModel.IsStarting))
        {
            UpdatePlayingState();
        }
    }

    private void RaiseQueueChanged()
    {
        OnPropertyChanged(nameof(HasVideos));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(VideoCount));
        UpdatePlayingState();
    }

    private void UpdatePlayingState()
    {
        var any = Videos.Any(item => item.IsPlaybackActive);
        if (SetProperty(ref _isAnyPlaying, any, nameof(IsAnyPlaying)))
        {
            _pauseAllCommand.RaiseCanExecuteChanged();
        }
    }

    private Task<AddVideosResponse> HandleExtensionAddAsync(AddVideosRequest request)
    {
        if (_dispatcher.CheckAccess())
        {
            return Task.FromResult(AddVideosCore(request));
        }

        return _dispatcher.InvokeAsync(() => AddVideosCore(request)).Task;
    }

    private IReadOnlyList<VideoInfoDto> GetVideosOnUiThread()
    {
        if (_dispatcher.CheckAccess())
        {
            return BuildVideoInfo();
        }

        return _dispatcher.Invoke(BuildVideoInfo);
    }

    private IReadOnlyList<VideoInfoDto> BuildVideoInfo()
        => Videos.Select(item => new VideoInfoDto
        {
            Id = item.Id,
            Title = item.Title,
            Url = item.SourceUrl,
            Kind = StreamKindNames.ToApiString(item.Kind),
            PageUrl = item.PageUrl,
            IsPlaying = item.IsPlaying,
            IsPaused = item.IsPaused,
            HasError = item.HasError,
            Error = item.HasError ? item.ErrorMessage : null,
        }).ToList();

    private AddVideosResponse AddVideosCore(AddVideosRequest request)
    {
        var results = new List<AddVideoResultDto>();
        var accepted = 0;
        var duplicates = 0;
        var rejected = 0;

        foreach (var dto in request.Videos ?? [])
        {
            var validation = VideoRequestValidator.Validate(dto);
            if (!validation.IsValid)
            {
                rejected++;
                results.Add(new AddVideoResultDto
                {
                    Url = dto?.Url ?? string.Empty,
                    Status = AddVideoStatus.Rejected,
                    Error = validation.Error,
                });
                continue;
            }

            var video = validation.Video!;
            var existing = Videos.FirstOrDefault(item =>
                string.Equals(item.SourceUrl, video.Url.AbsoluteUri, StringComparison.Ordinal));
            if (existing is not null)
            {
                duplicates++;
                results.Add(new AddVideoResultDto
                {
                    Url = existing.SourceUrl,
                    Status = AddVideoStatus.Duplicate,
                    Id = existing.Id,
                    Title = existing.Title,
                });
                continue;
            }

            try
            {
                var item = CreateVideoItem(video);
                accepted++;
                results.Add(new AddVideoResultDto
                {
                    Url = item.SourceUrl,
                    Status = AddVideoStatus.Added,
                    Id = item.Id,
                    Title = item.Title,
                });
            }
            catch (Exception ex)
            {
                rejected++;
                results.Add(new AddVideoResultDto
                {
                    Url = video.Url.AbsoluteUri,
                    Status = AddVideoStatus.Rejected,
                    Error = $"Couldn't create a player for this video. {ex.Message}",
                });
            }
        }

        return new AddVideosResponse
        {
            Accepted = accepted,
            Duplicates = duplicates,
            Rejected = rejected,
            Results = results,
        };
    }

    private static DisplayOption FallbackDisplay() => new()
    {
        Id = "primary",
        Label = "Display 1 · Primary",
        Detail = "1920 × 1080 · 100% scaling",
        X = 0,
        Y = 0,
        WidthPixels = 1920,
        HeightPixels = 1080,
        Scale = 1.0,
        WidthDip = 1920,
        HeightDip = 1080,
        IsPrimary = true,
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var item in Videos.ToList())
        {
            item.PlaybackRequested -= OnItemPlaybackRequested;
            item.PlaybackStarted -= OnItemPlaybackStarted;
            item.CloseRequested -= OnItemCloseRequested;
            item.PropertyChanged -= OnItemPropertyChanged;
            item.Dispose();
        }

        _activeVideo = null;

        Videos.Clear();
        _apiServer?.Dispose();
        _apiServer = null;
        _proxy?.Dispose();
        _proxy = null;
    }
}
