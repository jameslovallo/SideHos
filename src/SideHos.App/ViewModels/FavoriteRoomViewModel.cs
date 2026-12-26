using SideHos.Core.Favorites;

namespace SideHos.App.ViewModels;

/// <summary>One favorite room row in the favorites sheet.</summary>
public sealed class FavoriteRoomViewModel : ObservableObject
{
    private static readonly uint[] Qualities = [0, 1080, 720, 480];
    private static readonly string[] QualityLabels = ["Auto", "1080p", "720p", "480p"];

    private readonly Action<FavoriteRoomViewModel> _removeRequested;
    private readonly Action<FavoriteRoomViewModel> _enabledChanged;
    private readonly Action<FavoriteRoomViewModel> _qualityChanged;

    private bool _online;
    private bool _recording;
    private bool _enabled;
    private int _qualityIndex;
    private uint _height;
    private string _statusText = "Waiting for the first check";
    private string? _thumbnailUrl;

    public FavoriteRoomViewModel(
        RoomInfo room,
        FavoriteRoomSettings saved,
        Action<FavoriteRoomViewModel> removeRequested,
        Action<FavoriteRoomViewModel> enabledChanged,
        Action<FavoriteRoomViewModel> qualityChanged)
    {
        Room = room;
        _enabled = saved.Enabled;
        _qualityIndex = QualityToIndex(saved.Quality);
        _removeRequested = removeRequested;
        _enabledChanged = enabledChanged;
        _qualityChanged = qualityChanged;
        RemoveCommand = new RelayCommand(() => _removeRequested(this));
    }

    public RoomInfo Room { get; }

    public string Name => Room.Name;
    public string SiteName => Room.SiteName;
    public string Url => Room.Url;
    public RelayCommand RemoveCommand { get; }

    public static IReadOnlyList<string> QualityOptions => QualityLabels;

    public IReadOnlyList<string> QualityChoices => QualityLabels;

    public bool Online
    {
        get => _online;
        private set
        {
            if (SetProperty(ref _online, value))
            {
                OnPropertyChanged(nameof(StatusSummary));
            }
        }
    }

    public bool Recording
    {
        get => _recording;
        private set => SetProperty(ref _recording, value);
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!SetProperty(ref _enabled, value))
            {
                return;
            }

            _enabledChanged(this);
        }
    }

    public int QualityIndex
    {
        get => _qualityIndex;
        set
        {
            if (value < 0)
            {
                return;
            }

            var clamped = Math.Clamp(value, 0, Qualities.Length - 1);
            if (!SetProperty(ref _qualityIndex, clamped))
            {
                return;
            }

            OnPropertyChanged(nameof(Quality));
            _qualityChanged(this);
        }
    }

    public uint Quality => Qualities[_qualityIndex];

    public uint Height
    {
        get => _height;
        private set
        {
            if (SetProperty(ref _height, value))
            {
                OnPropertyChanged(nameof(StatusSummary));
            }
        }
    }

    public string StatusSummary => Online
        ? Height > 0 ? $"Online · {Height}p" : "Online"
        : "Offline";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string? ThumbnailUrl
    {
        get => _thumbnailUrl;
        private set
        {
            if (SetProperty(ref _thumbnailUrl, value))
            {
                OnPropertyChanged(nameof(HasThumbnail));
            }
        }
    }

    public bool HasThumbnail => !string.IsNullOrWhiteSpace(ThumbnailUrl);

    public FavoriteRoomSettings ToSettings() => new()
    {
        Url = Url,
        Quality = Quality,
        Enabled = Enabled,
    };

    public void SetOnline(bool online, uint height)
    {
        Online = online;
        Height = height;
        if (!online)
        {
            StatusText = Enabled ? "Offline" : "Offline · recording off";
        }
        else if (!Recording)
        {
            StatusText = height > 0 ? $"Online at {height}p" : "Online";
        }
    }

    public void SetRecording(bool recording)
    {
        Recording = recording;
    }

    public void SetStatus(string status)
    {
        StatusText = status;
    }

    public void SetThumbnailUrl(string? url)
    {
        ThumbnailUrl = string.IsNullOrWhiteSpace(url) ? null : url;
    }

    private static int QualityToIndex(uint quality) => quality switch
    {
        1080 => 1,
        720 => 2,
        480 => 3,
        _ => 0,
    };
}
