namespace SideHos.App.Models;

/// <summary>A selectable monitor with both physical and DIP measurements.</summary>
public sealed record DisplayOption
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string Detail { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int WidthPixels { get; init; }
    public required int HeightPixels { get; init; }
    public required double Scale { get; init; }
    public required int WidthDip { get; init; }
    public required int HeightDip { get; init; }
    public required bool IsPrimary { get; init; }

    public int Dpi => (int)Math.Round(96 * Scale);
}
