namespace SideHos.Core.Settings;

/// <summary>User preferences persisted between runs.</summary>
public sealed record AppSettings
{
    public const int MinPanelWidthDip = 200;
    public const int MaxPanelWidthDip = 960;
    public const int DefaultPanelWidthDip = 420;
    public const int MinSpaceForOtherWindowsDip = 520;

    /// <summary>Reserved panel width in device-independent pixels (1/96 inch).</summary>
    public int PanelWidthDip { get; init; } = DefaultPanelWidthDip;

    /// <summary>Monitor device id (for example <c>\\.\DISPLAY1</c>). Null means follow the primary display.</summary>
    public string? DisplayId { get; init; }

    /// <summary>Pause every other video when a video starts playing.</summary>
    public bool PauseOthersOnPlay { get; init; } = true;

    public AppSettings Normalize() => this with
    {
        PanelWidthDip = Math.Clamp(PanelWidthDip, MinPanelWidthDip, MaxPanelWidthDip),
        DisplayId = string.IsNullOrWhiteSpace(DisplayId) ? null : DisplayId.Trim(),
    };

    /// <summary>Largest panel that still leaves comfortable room for other windows on a display.</summary>
    public static int MaxWidthForDisplay(int displayWidthDip)
        => Math.Max(MinPanelWidthDip, Math.Min(MaxPanelWidthDip, displayWidthDip - MinSpaceForOtherWindowsDip));
}
