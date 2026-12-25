namespace SideHos.Core.Formatting;

public static class TimeFormatter
{
    /// <summary>Formats playback time as m:ss or h:mm:ss. Unknown or negative durations become a placeholder.</summary>
    public static string Format(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
        {
            return "--:--";
        }

        var total = (long)Math.Floor(seconds);
        var hours = total / 3600;
        var minutes = (total % 3600) / 60;
        var secs = total % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{secs:00}"
            : $"{minutes}:{secs:00}";
    }

    public static string Format(TimeSpan? time) => time is { } value && value >= TimeSpan.Zero
        ? Format(value.TotalSeconds)
        : "--:--";
}
