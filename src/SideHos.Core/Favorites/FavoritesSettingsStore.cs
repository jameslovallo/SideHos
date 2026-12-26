using System.Text.Json;

namespace SideHos.Core.Favorites;

/// <summary>Loads and atomically saves favorites settings as JSON.</summary>
public sealed class FavoritesSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public FavoritesSettingsStore(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath)
            ? DefaultFilePath
            : filePath;
    }

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SideHos",
        "favorites.json");

    public string FilePath { get; }

    public FavoritesSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new FavoritesSettings().Normalize();
            }

            var json = File.ReadAllText(FilePath);
            var settings = JsonSerializer.Deserialize<FavoritesSettings>(json, JsonOptions);
            return (settings ?? new FavoritesSettings()).Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new FavoritesSettings().Normalize();
        }
    }

    public void Save(FavoritesSettings settings)
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(settings.Normalize(), JsonOptions);
        var tempPath = FilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, FilePath, overwrite: true);
    }
}
