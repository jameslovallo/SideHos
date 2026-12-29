using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using SideHos.App.Models;
using SideHos.App.Services;
using SideHos.Core.Favorites;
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
    private readonly FavoritesSettingsStore _favoritesStore;
    private readonly SiteResolver _resolver;
    private readonly RecordingEngine _recorder;
    private readonly DispatcherTimer _pollTimer;
    private FavoritesSettings _favoritesSettings;
    private bool _isSidebarOpen;
    private uint _defaultQuality = FavoritesSettings.DefaultRecordQuality;
    private bool _favoritesStarted;
    private bool _isCheckingFavorites;
    private bool _installingFfmpeg;
    private string _newFavoriteUrl = string.Empty;
    private string _favoriteError = string.Empty;
    private string _favoriteStatus = string.Empty;
    private string _outputPath = string.Empty;
    private int _pollIntervalIndex = 2;
    private bool _isFfmpegAvailable = true;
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

        _favoritesStore = new FavoritesSettingsStore();
        _resolver = new SiteResolver();
        _recorder = new RecordingEngine(_resolver);
        _favoritesSettings = _favoritesStore.Load();
        _outputPath = _favoritesSettings.OutputPath;
        _pollIntervalIndex = PollIntervalToIndex(_favoritesSettings.PollIntervalSeconds);
        _defaultQuality = FavoritesSettings.NormalizeQuality(_favoritesSettings.DefaultQuality);
        _isFfmpegAvailable = RecordingEngine.FfmpegAvailable;
        LoadFavoriteRooms();
        RefreshRecordingDirectoryChoices();

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(IntervalFromPollIndex(_pollIntervalIndex)),
        };
        _pollTimer.Tick += OnPollTimerTick;
        _pollTimer.Start();

        OpenSidebarCommand = new RelayCommand(OpenSidebar);
        CloseSidebarCommand = new RelayCommand(CloseSidebar);
        AddManualUrlCommand = new RelayCommand(AddManualUrl);
        RestoreDefaultsCommand = new RelayCommand(RestoreDefaults);
        _pauseAllCommand = new RelayCommand(PauseAll, () => IsAnyPlaying);
        AddFavoriteCommand = new RelayCommand(AddFavorite);
        InstallFfmpegCommand = new RelayCommand(InstallFfmpeg, () => !_installingFfmpeg && IsFfmpegMissing);
        CheckFavoritesCommand = new RelayCommand(CheckFavoritesNow, () => Favorites.Count > 0 && !_isCheckingFavorites);
    }

    /// <summary>Raised when the user clicks a video card body to open it in the maximized view.</summary>
    public event Action<VideoItemViewModel>? MaximizeRequested;

    /// <summary>Raised when the appbar should be re-reserved (width or display changed).</summary>
    public event Action? LayoutChanged;

    public ObservableCollection<VideoItemViewModel> Videos { get; } = [];
    public ObservableCollection<DisplayOption> Displays { get; }
    public ObservableCollection<FavoriteRoomViewModel> Favorites { get; } = [];
    public ObservableCollection<string> RecordingDirectoryChoices { get; } = [];

    public RelayCommand OpenSidebarCommand { get; }
    public RelayCommand CloseSidebarCommand { get; }
    public RelayCommand AddManualUrlCommand { get; }
    public RelayCommand RestoreDefaultsCommand { get; }
    public RelayCommand PauseAllCommand => _pauseAllCommand;
    public RelayCommand AddFavoriteCommand { get; }
    public RelayCommand InstallFfmpegCommand { get; }
    public RelayCommand CheckFavoritesCommand { get; }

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

    public bool IsSidebarOpen
    {
        get => _isSidebarOpen;
        set
        {
            if (SetProperty(ref _isSidebarOpen, value))
            {
                OnPropertyChanged(nameof(IsVideoStackVisible));
            }
        }
    }

    /// <summary>
    /// The native video surfaces sit in their own HWNDs, which always render
    /// above WPF content. Collapse the stack while the sidebar covers it so
    /// videos never bleed through.
    /// </summary>
    public bool IsVideoStackVisible => !IsSidebarOpen;

    public bool HasFavorites => Favorites.Count > 0;
    public bool HasNoFavorites => Favorites.Count == 0;
    public int ActiveRecordings => Favorites.Count(room => room.Recording) + Videos.Count(item => item.IsRecording);

    public string NewFavoriteUrl
    {
        get => _newFavoriteUrl;
        set
        {
            if (SetProperty(ref _newFavoriteUrl, value) && FavoriteError.Length > 0)
            {
                FavoriteError = string.Empty;
            }
        }
    }

    public string FavoriteError
    {
        get => _favoriteError;
        private set
        {
            if (SetProperty(ref _favoriteError, value))
            {
                OnPropertyChanged(nameof(HasFavoriteError));
            }
        }
    }

    public bool HasFavoriteError => FavoriteError.Length > 0;

    public string FavoriteStatus
    {
        get => _favoriteStatus;
        private set
        {
            if (SetProperty(ref _favoriteStatus, value))
            {
                OnPropertyChanged(nameof(HasFavoriteStatus));
            }
        }
    }

    public bool HasFavoriteStatus => FavoriteStatus.Length > 0;

    public string OutputPath
    {
        get => _outputPath;
        private set => SetProperty(ref _outputPath, value);
    }

    public int PollIntervalIndex
    {
        get => _pollIntervalIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, 3);
            if (!SetProperty(ref _pollIntervalIndex, clamped))
            {
                return;
            }

            _pollTimer.Interval = TimeSpan.FromSeconds(IntervalFromPollIndex(clamped));
            SaveFavorites();
        }
    }

    private static readonly uint[] RecordingQualities = [0, 1080, 720, 480];
    private static readonly string[] RecordingQualityLabels = ["Auto", "1080p", "720p", "480p"];

    public IReadOnlyList<string> RecordingQualityChoices => RecordingQualityLabels;

    /// <summary>Default recording quality for new favorite rooms and Record/Stop cards.</summary>
    public uint DefaultQuality => _defaultQuality;

    public int DefaultQualityIndex
    {
        get => QualityToIndex(_defaultQuality);
        set
        {
            var clamped = Math.Clamp(value, 0, RecordingQualities.Length - 1);
            var quality = RecordingQualities[clamped];
            if (_defaultQuality == quality)
            {
                return;
            }

            _defaultQuality = quality;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultQuality));
            SaveFavorites();
        }
    }

    private static int QualityToIndex(uint quality) => quality switch
    {
        1080 => 1,
        720 => 2,
        480 => 3,
        _ => 0,
    };

    private const string DefaultDirectoryLabel = "~/Videos/SideHos";
    private const string ChooseDirectoryLabel = "Choose folder…";

    /// <summary>Index of the selected recording directory in the settings dropdown.</summary>
    public int RecordingDirectoryIndex
    {
        get
        {
            if (string.IsNullOrWhiteSpace(OutputPath) ||
                string.Equals(OutputPath, FavoritesSettings.DefaultOutputPath, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            return 1;
        }
        set
        {
            if (value < 0 || value >= RecordingDirectoryChoices.Count)
            {
                return;
            }

            if (value == RecordingDirectoryChoices.Count - 1)
            {
                PickOutputFolder();
                OnPropertyChanged();
                return;
            }

            var path = value == 0 ? FavoritesSettings.DefaultOutputPath : RecordingDirectoryChoices[value];
            if (string.Equals(path, OutputPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            OutputPath = path;
            RefreshRecordingDirectoryChoices();
            SaveFavorites();
        }
    }

    private void RefreshRecordingDirectoryChoices()
    {
        RecordingDirectoryChoices.Clear();
        RecordingDirectoryChoices.Add(DefaultDirectoryLabel);
        if (!string.IsNullOrWhiteSpace(OutputPath) &&
            !string.Equals(OutputPath, FavoritesSettings.DefaultOutputPath, StringComparison.OrdinalIgnoreCase))
        {
            RecordingDirectoryChoices.Add(OutputPath);
        }

        RecordingDirectoryChoices.Add(ChooseDirectoryLabel);
        OnPropertyChanged(nameof(RecordingDirectoryIndex));
    }

    public bool IsFfmpegAvailable
    {
        get => _isFfmpegAvailable;
        private set
        {
            if (SetProperty(ref _isFfmpegAvailable, value))
            {
                OnPropertyChanged(nameof(IsFfmpegMissing));
                InstallFfmpegCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsFfmpegMissing => !IsFfmpegAvailable;

    public string AddUrl
    {
        get => _addUrl;
        set
        {
            if (!SetProperty(ref _addUrl, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsAddUrlEmpty));
            if (AddError.Length > 0)
            {
                AddError = string.Empty;
            }
        }
    }

    public bool IsAddUrlEmpty => string.IsNullOrEmpty(AddUrl);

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
                GetVideosOnUiThread,
                GetPanelSizeOnUiThread).ConfigureAwait(true);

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

    private void OpenSidebar()
    {
        IsFfmpegAvailable = RecordingEngine.FfmpegAvailable;
        IsSidebarOpen = true;
    }

    private void CloseSidebar()
    {
        IsSidebarOpen = false;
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
        }
        catch (Exception ex)
        {
            AddError = $"Couldn't add that video. {ex.Message}";
        }
    }

    private static readonly int[] PollIntervals = [30, 60, 120, 300];

    private static int IntervalFromPollIndex(int index) => PollIntervals[Math.Clamp(index, 0, PollIntervals.Length - 1)];

    private static int PollIntervalToIndex(int seconds) => seconds switch
    {
        30 => 0,
        60 => 1,
        300 => 3,
        _ => 2,
    };

    private readonly Dictionary<string, int> _recordingGenerations = new(StringComparer.OrdinalIgnoreCase);

    private void LoadFavoriteRooms()
    {
        foreach (var saved in _favoritesSettings.Rooms)
        {
            var room = SiteResolver.ParseRoomUrl(saved.Url);
            if (room is null || Favorites.Any(existing =>
                    string.Equals(existing.Room.Key, room.Key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            AddFavoriteViewModel(room, saved);
        }

        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasNoFavorites));
    }

    private FavoriteRoomViewModel AddFavoriteViewModel(RoomInfo room, FavoriteRoomSettings saved)
    {
        var item = new FavoriteRoomViewModel(
            room,
            saved,
            RemoveFavorite,
            OnFavoriteEnabledChanged,
            OnFavoriteQualityChanged);
        Favorites.Add(item);
        return item;
    }

    /// <summary>Starts thumbnail loading and the first favorite-room check after the window is shown.</summary>
    public async Task StartFavoritesAsync()
    {
        if (_favoritesStarted || _disposed)
        {
            return;
        }

        _favoritesStarted = true;
        if (Favorites.Count == 0)
        {
            return;
        }

        foreach (var room in Favorites.ToList())
        {
            _ = FetchThumbnailAsync(room);
        }

        await CheckFavoritesAsync();
    }

    private void AddFavorite()
    {
        _ = AddFavoriteAsync();
    }

    private void CheckFavoritesNow()
    {
        _ = CheckFavoritesAsync();
    }

    private async Task AddFavoriteAsync()
    {
        var input = NewFavoriteUrl.Trim();
        if (input.Length == 0)
        {
            FavoriteError = "Paste a room URL from a supported site.";
            return;
        }

        var room = SiteResolver.ParseRoomUrl(input);
        if (room is null)
        {
            FavoriteError = "Enter a room URL from Chaturbate, Stripchat, Cam4, CamSoda, BongaCams, Flirt4Free, MyFreeCams, Streamate, XloveCam, Dreamcam or FC2Live.";
            return;
        }

        if (Favorites.Any(existing => string.Equals(existing.Room.Key, room.Key, StringComparison.OrdinalIgnoreCase)))
        {
            FavoriteError = "That room is already in your favorites.";
            return;
        }

        var item = AddFavoriteViewModel(room, new FavoriteRoomSettings { Url = room.Url, Enabled = true, Quality = _defaultQuality });
        NewFavoriteUrl = string.Empty;
        FavoriteError = string.Empty;
        SaveFavorites();
        RaiseFavoritesChanged();

        _ = FetchThumbnailAsync(item);
        await CheckFavoriteAsync(item);
        FavoriteStatus = "Favorites are checked every " + FormatInterval(IntervalFromPollIndex(PollIntervalIndex)) + ".";
    }

    private async Task FetchThumbnailAsync(FavoriteRoomViewModel room)
    {
        try
        {
            var url = await _resolver.GetThumbnailAsync(room.Room);
            if (!_disposed && !string.IsNullOrWhiteSpace(url))
            {
                if (_dispatcher.CheckAccess())
                {
                    room.SetThumbnailUrl(url);
                }
                else
                {
                    _ = _dispatcher.BeginInvoke(new Action(() => room.SetThumbnailUrl(url)));
                }
            }
        }
        catch
        {
            // Thumbnails are optional.
        }
    }

    private void OnPollTimerTick(object? sender, EventArgs e)
    {
        _ = CheckFavoritesAsync();
    }

    private async Task CheckFavoritesAsync()
    {
        if (_disposed || _isCheckingFavorites || Favorites.Count == 0)
        {
            return;
        }

        _isCheckingFavorites = true;
        CheckFavoritesCommand.RaiseCanExecuteChanged();
        var rooms = Favorites.ToList();
        FavoriteStatus = rooms.Count == 1 ? "Checking 1 favorite room..." : $"Checking {rooms.Count} favorite rooms...";
        IsFfmpegAvailable = RecordingEngine.FfmpegAvailable;
        try
        {
            foreach (var room in rooms)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    await CheckFavoriteAsync(room);
                }
                catch (Exception ex)
                {
                    room.SetStatus("Check failed: " + ex.Message);
                }
            }

            FavoriteStatus = rooms.Count == 1
                ? "Checked 1 favorite room."
                : $"Checked {rooms.Count} favorite rooms.";
        }
        finally
        {
            _isCheckingFavorites = false;
            CheckFavoritesCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task CheckFavoriteAsync(FavoriteRoomViewModel room)
    {
        var result = await _resolver.CheckRoomAsync(room.Room, room.Quality);
        if (_disposed || !Favorites.Contains(room))
        {
            return;
        }

        IsFfmpegAvailable = RecordingEngine.FfmpegAvailable;
        room.SetOnline(result.Online, result.Height);
        if (!result.Online)
        {
            if (room.Recording)
            {
                StopRecording(room);
            }

            return;
        }

        if (room.Enabled)
        {
            TryStartRecording(room);
        }
    }

    private void TryStartRecording(FavoriteRoomViewModel room)
    {
        if (_disposed || !room.Online || !room.Enabled || room.Recording)
        {
            return;
        }

        IsFfmpegAvailable = RecordingEngine.FfmpegAvailable;
        if (!IsFfmpegAvailable)
        {
            room.SetStatus("Online; install FFmpeg to record.");
            return;
        }

        if (string.IsNullOrWhiteSpace(OutputPath))
        {
            room.SetStatus("Choose a save folder first.");
            return;
        }

        var generation = _recordingGenerations.GetValueOrDefault(room.Room.Key) + 1;
        _recordingGenerations[room.Room.Key] = generation;
        var started = _recorder.Start(
            room.Room,
            room.Quality,
            OutputPath,
            message => OnRecordingStatus(room, generation, message));
        if (!started)
        {
            return;
        }

        room.SetRecording(true);
        room.SetStatus("Starting recording...");
        RaiseRecordingCountChanged();
    }

    private void OnRecordingStatus(FavoriteRoomViewModel room, int generation, string message)
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed || _recordingGenerations.GetValueOrDefault(room.Room.Key) != generation)
            {
                return;
            }

            room.SetStatus(message);
            var isStartNotice = message.StartsWith("Recording ", StringComparison.Ordinal) &&
                                !message.StartsWith("Recording stopped", StringComparison.Ordinal) &&
                                !message.StartsWith("Recording failed", StringComparison.Ordinal);
            if (isStartNotice)
            {
                if (!room.Recording)
                {
                    room.SetRecording(true);
                    RaiseRecordingCountChanged();
                }

                return;
            }

            if (message.StartsWith("Combining ", StringComparison.Ordinal))
            {
                return;
            }

            var terminal = message.StartsWith("Recording failed:", StringComparison.Ordinal) ||
                           message.StartsWith("Recording stopped", StringComparison.Ordinal) ||
                           message.StartsWith("Stream ended", StringComparison.Ordinal) ||
                           message.Contains("saved to", StringComparison.Ordinal) ||
                           message.Contains("could be saved", StringComparison.Ordinal);
            if (terminal && room.Recording)
            {
                room.SetRecording(false);
                RaiseRecordingCountChanged();
            }
        }));
    }

    private void StopRecording(FavoriteRoomViewModel room)
    {
        if (!room.Recording)
        {
            return;
        }

        _recorder.Stop(room.Room.Key);
        room.SetRecording(false);
        room.SetStatus("Stopping recording...");
        RaiseRecordingCountChanged();
    }

    private void RemoveFavorite(FavoriteRoomViewModel room)
    {
        StopRecording(room);
        if (!Favorites.Remove(room))
        {
            return;
        }

        _recordingGenerations.Remove(room.Room.Key);
        SaveFavorites();
        RaiseFavoritesChanged();
    }

    private void OnFavoriteEnabledChanged(FavoriteRoomViewModel room)
    {
        SaveFavorites();
        RefreshVideoFavoriteStates();
        if (!room.Enabled)
        {
            StopRecording(room);
            room.SetStatus(room.Online ? "Online · recording off" : "Offline · recording off");
            return;
        }

        if (room.Online)
        {
            TryStartRecording(room);
        }
    }

    private void OnFavoriteQualityChanged(FavoriteRoomViewModel room)
    {
        SaveFavorites();
        if (room.Recording)
        {
            // Changing quality stops the current file; the next check starts
            // a new recording at the selected height.
            StopRecording(room);
        }
    }

    private void PickOutputFolder()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Choose where SideHos saves recordings",
                InitialDirectory = Directory.Exists(OutputPath)
                    ? OutputPath
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            };
            if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                OutputPath = dialog.FolderName;
                RefreshRecordingDirectoryChoices();
                SaveFavorites();
            }
        }
        catch (Exception ex)
        {
            FavoriteStatus = "Could not open the folder picker: " + ex.Message;
        }
    }

    private void InstallFfmpeg()
    {
        if (_installingFfmpeg)
        {
            return;
        }

        _installingFfmpeg = true;
        InstallFfmpegCommand.RaiseCanExecuteChanged();
        FavoriteStatus = "Installing FFmpeg with WinGet...";
        Task.Run(() =>
        {
            try
            {
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "winget",
                        Arguments = "install --id Gyan.FFmpeg --exact --source winget --accept-package-agreements --accept-source-agreements --disable-interactivity",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    },
                };
                if (!process.Start())
                {
                    return "WinGet could not start. Install FFmpeg from ffmpeg.org, then restart SideHos.";
                }

                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(300_000))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // Best effort.
                    }

                    return "WinGet timed out while installing FFmpeg.";
                }

                var output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
                if (process.ExitCode == 0)
                {
                    return "FFmpeg installed. If recording still asks for FFmpeg, restart SideHos.";
                }

                var detail = output.Trim();
                if (detail.Length > 220)
                {
                    detail = detail[^220..];
                }

                return string.IsNullOrEmpty(detail)
                    ? $"WinGet exited with code {process.ExitCode}."
                    : $"WinGet could not install FFmpeg: {detail}";
            }
            catch (Exception ex)
            {
                return "FFmpeg could not be installed: " + ex.Message;
            }
        }).ContinueWith(task =>
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _installingFfmpeg = false;
                IsFfmpegAvailable = RecordingEngine.FfmpegAvailable;
                InstallFfmpegCommand.RaiseCanExecuteChanged();
                FavoriteStatus = task.IsFaulted ? "FFmpeg could not be installed." : task.Result;
                if (IsFfmpegAvailable)
                {
                    foreach (var room in Favorites.ToList())
                    {
                        if (room.Online && room.Enabled && !room.Recording)
                        {
                            TryStartRecording(room);
                        }
                    }
                }
            }));
        });
    }

    private void SaveFavorites()
    {
        _favoritesSettings = new FavoritesSettings
        {
            PollIntervalSeconds = IntervalFromPollIndex(PollIntervalIndex),
            DefaultQuality = _defaultQuality,
            OutputPath = OutputPath,
            Rooms = Favorites.Select(room => room.ToSettings()).ToList(),
        };

        try
        {
            _favoritesStore.Save(_favoritesSettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FavoriteStatus = "Favorites could not be saved: " + ex.Message;
        }
    }

    private void RaiseFavoritesChanged()
    {
        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasNoFavorites));
        RaiseRecordingCountChanged();
        RefreshVideoFavoriteStates();
        CheckFavoritesCommand.RaiseCanExecuteChanged();
    }

    private void RaiseRecordingCountChanged()
    {
        OnPropertyChanged(nameof(ActiveRecordings));
    }

    private static string FormatInterval(int seconds) => seconds < 60
        ? $"{seconds} seconds"
        : seconds == 60 ? "minute" : $"{seconds / 60} minutes";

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

    /// <summary>
    /// Pauses playing videos while the panel is hidden in the tray. Favorites
    /// polling and recording are separate and keep running without interruption.
    /// </summary>
    public void PausePlaybackForTray()
    {
        foreach (var item in Videos.ToList())
        {
            item.PauseForTray();
        }
    }

    /// <summary>Resumes videos paused for the tray when the panel is shown again.</summary>
    public void ResumePlaybackFromTray()
    {
        foreach (var item in Videos.ToList())
        {
            item.ResumeFromTray();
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
        var item = new VideoItemViewModel(
            _playback,
            _registry,
            ApiBaseUrl,
            request,
            ToggleFavoriteForVideo,
            ToggleRecordingForVideo,
            video => MaximizeRequested?.Invoke(video));
        item.PlaybackRequested += OnItemPlaybackRequested;
        item.PlaybackStarted += OnItemPlaybackStarted;
        item.CloseRequested += OnItemCloseRequested;
        item.PropertyChanged += OnItemPropertyChanged;
        Videos.Add(item);
        UpdateVideoFavoriteState(item);

        RaiseQueueChanged();
        return item;
    }

    /// <summary>Creates a separate highest-quality player for the maximized view.</summary>
    public VideoItemViewModel CreateMaximizedVideo(VideoItemViewModel source)
    {
        var request = source.Request with { Autoplay = true };
        var item = new VideoItemViewModel(_playback, _registry, ApiBaseUrl, request);
        // A very large target height selects the largest, highest-bandwidth variant.
        item.SetTargetHeight(int.MaxValue);
        return item;
    }

    private static RoomInfo? ResolveRoomForVideo(VideoItemViewModel item)
        => SiteResolver.ParseRoomUrl(item.PageUrl ?? string.Empty)
           ?? SiteResolver.ParseRoomUrl(item.SourceUrl);

    private void UpdateVideoFavoriteState(VideoItemViewModel item)
    {
        var room = ResolveRoomForVideo(item);
        var favorite = room is null
            ? null
            : Favorites.FirstOrDefault(existing =>
                string.Equals(existing.Room.Key, room.Key, StringComparison.OrdinalIgnoreCase));
        item.SetFavoriteState(favorite is not null && favorite.Enabled, room is not null);
    }

    private void RefreshVideoFavoriteStates()
    {
        foreach (var item in Videos)
        {
            UpdateVideoFavoriteState(item);
        }
    }

    private void ToggleFavoriteForVideo(VideoItemViewModel item)
    {
        var room = ResolveRoomForVideo(item);
        if (room is null)
        {
            return;
        }

        var existing = Favorites.FirstOrDefault(favorite =>
            string.Equals(favorite.Room.Key, room.Key, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!existing.Enabled)
            {
                existing.Enabled = true;
            }
            else
            {
                RemoveFavorite(existing);
            }

            RefreshVideoFavoriteStates();
            return;
        }

        var added = AddFavoriteViewModel(
            room,
            new FavoriteRoomSettings { Url = room.Url, Enabled = true, Quality = _defaultQuality });
        SaveFavorites();
        RaiseFavoritesChanged();
        _ = FetchThumbnailAsync(added);
        _ = CheckFavoriteAsync(added);
    }

    private readonly Dictionary<string, int> _videoRecordingGenerations = new(StringComparer.OrdinalIgnoreCase);

    private void ToggleRecordingForVideo(VideoItemViewModel item)
    {
        if (item.IsRecording)
        {
            StopVideoRecording(item);
        }
        else
        {
            StartVideoRecording(item);
        }
    }

    private void StartVideoRecording(VideoItemViewModel item)
    {
        if (_disposed || item.IsRecording)
        {
            return;
        }

        if (item.Kind != StreamKind.Hls)
        {
            item.SetRecordingStatus("Recording supports HLS streams.");
            return;
        }

        IsFfmpegAvailable = RecordingEngine.FfmpegAvailable;
        if (!IsFfmpegAvailable)
        {
            item.SetRecordingStatus("Install FFmpeg to record.");
            return;
        }

        if (string.IsNullOrWhiteSpace(OutputPath))
        {
            item.SetRecordingStatus("Choose a recording folder first.");
            return;
        }

        var key = "video:" + item.Id;
        var generation = _videoRecordingGenerations.GetValueOrDefault(key) + 1;
        _videoRecordingGenerations[key] = generation;
        var started = _recorder.StartStream(
            key,
            item.Host,
            item.Title,
            item.Title,
            item.RefererUrl ?? item.SourceUrl,
            item.SourceUrl,
            _defaultQuality,
            OutputPath,
            message => OnVideoRecordingStatus(item, key, generation, message));
        if (!started)
        {
            item.SetRecordingStatus("Recording could not start.");
            return;
        }

        item.SetRecording(true);
        item.SetRecordingStatus("Starting recording...");
        RaiseRecordingCountChanged();
    }

    private void StopVideoRecording(VideoItemViewModel item)
    {
        var key = "video:" + item.Id;
        if (item.IsRecording)
        {
            _recorder.Stop(key);
            item.SetRecording(false);
            item.SetRecordingStatus("Stopping recording...");
            RaiseRecordingCountChanged();
        }
    }

    private void OnVideoRecordingStatus(VideoItemViewModel item, string key, int generation, string message)
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed || _videoRecordingGenerations.GetValueOrDefault(key) != generation)
            {
                return;
            }

            item.SetRecordingStatus(message);
            var isStartNotice = message.StartsWith("Recording ", StringComparison.Ordinal) &&
                                !message.StartsWith("Recording stopped", StringComparison.Ordinal) &&
                                !message.StartsWith("Recording failed", StringComparison.Ordinal);
            if (isStartNotice)
            {
                if (!item.IsRecording)
                {
                    item.SetRecording(true);
                    RaiseRecordingCountChanged();
                }

                return;
            }

            if (message.StartsWith("Combining ", StringComparison.Ordinal))
            {
                return;
            }

            var terminal = message.StartsWith("Recording failed:", StringComparison.Ordinal) ||
                           message.StartsWith("Recording stopped", StringComparison.Ordinal) ||
                           message.StartsWith("Stream ended", StringComparison.Ordinal) ||
                           message.Contains("saved to", StringComparison.Ordinal) ||
                           message.Contains("could be saved", StringComparison.Ordinal);
            if (terminal && item.IsRecording)
            {
                item.SetRecording(false);
                RaiseRecordingCountChanged();
            }
        }));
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
        StopVideoRecording(item);
        _videoRecordingGenerations.Remove("video:" + item.Id);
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
        if (e.PropertyName == nameof(VideoItemViewModel.IsRecording))
        {
            RaiseRecordingCountChanged();
            return;
        }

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

    private PanelSizeDto GetPanelSizeOnUiThread()
    {
        if (_dispatcher.CheckAccess())
        {
            return BuildPanelSize();
        }

        return _dispatcher.Invoke(BuildPanelSize);
    }

    /// <summary>
    /// Estimates the sidebar's 16:9 video frame size from the panel width so
    /// the extension can choose a matching resolution for auto-sent streams.
    /// The card itself reports the exact surface height to its own player.
    /// </summary>
    private PanelSizeDto BuildPanelSize()
    {
        const int chromeWidthDip = 24; // list margins and scrollbar
        var frameWidthDip = Math.Max(1, PanelWidth - chromeWidthDip);
        var frameHeightDip = Math.Max(1, (int)Math.Round(frameWidthDip * 9.0 / 16.0));
        var scale = _selectedDisplay.Scale > 0 ? _selectedDisplay.Scale : 1.0;
        return new PanelSizeDto
        {
            PanelWidthDip = PanelWidth,
            VideoHeightDip = frameHeightDip,
            VideoHeightPixels = Math.Max(1, (int)Math.Ceiling(frameHeightDip * scale)),
            Scale = scale,
        };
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

        _videoRecordingGenerations.Clear();
        _activeVideo = null;

        Videos.Clear();
        _pollTimer.Stop();
        try
        {
            _recorder.Dispose();
        }
        catch
        {
            // Best effort while exiting.
        }

        _resolver.Dispose();
        _apiServer?.Dispose();
        _apiServer = null;
        _proxy?.Dispose();
        _proxy = null;
    }
}
