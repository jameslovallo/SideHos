using SideHos.Core.Settings;

namespace SideHos.Core.Tests;

public sealed class SettingsStoreTests
{
    [Fact]
    public void Load_MissingFile_ReturnsDefaults()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.File("missing.json"));

        var settings = store.Load();

        Assert.Equal(AppSettings.DefaultPanelWidthDip, settings.PanelWidthDip);
        Assert.Null(settings.DisplayId);
        Assert.True(settings.PauseOthersOnPlay);
    }

    [Fact]
    public void Save_ThenLoad_RoundTripsValues()
    {
        using var temp = new TempDirectory();
        var file = temp.File("nested/settings.json");
        var store = new SettingsStore(file);

        store.Save(new AppSettings
        {
            PanelWidthDip = 512,
            DisplayId = @"\\.\DISPLAY2",
            PauseOthersOnPlay = false,
        });

        var loaded = store.Load();

        Assert.True(File.Exists(file));
        Assert.Equal(512, loaded.PanelWidthDip);
        Assert.Equal(@"\\.\DISPLAY2", loaded.DisplayId);
        Assert.False(loaded.PauseOthersOnPlay);
    }

    [Fact]
    public void Save_WritesCamelCaseJsonAndClampsValues()
    {
        using var temp = new TempDirectory();
        var file = temp.File("settings.json");
        var store = new SettingsStore(file);

        store.Save(new AppSettings
        {
            PanelWidthDip = 5000,
            DisplayId = "  \\\\.\\DISPLAY3  ",
        });

        var json = File.ReadAllText(file);
        Assert.Contains("\"panelWidthDip\"", json);
        Assert.Contains("\"pauseOthersOnPlay\"", json);

        var loaded = store.Load();
        Assert.Equal(AppSettings.MaxPanelWidthDip, loaded.PanelWidthDip);
        Assert.Equal(@"\\.\DISPLAY3", loaded.DisplayId);
        Assert.False(File.Exists(file + ".tmp"));
    }

    [Theory]
    [InlineData(0, AppSettings.MinPanelWidthDip)]
    [InlineData(-100, AppSettings.MinPanelWidthDip)]
    [InlineData(200, 200)]
    [InlineData(260, 260)]
    [InlineData(420, 420)]
    [InlineData(960, 960)]
    [InlineData(1200, AppSettings.MaxPanelWidthDip)]
    public void Load_ClampsWidth(int stored, int expected)
    {
        using var temp = new TempDirectory();
        var file = temp.File("settings.json");
        File.WriteAllText(file, $$"""{ "panelWidthDip": {{stored}} }""");

        var loaded = new SettingsStore(file).Load();

        Assert.Equal(expected, loaded.PanelWidthDip);
    }

    [Fact]
    public void Load_BlankDisplayId_BecomesNull()
    {
        using var temp = new TempDirectory();
        var file = temp.File("settings.json");
        File.WriteAllText(file, """{ "displayId": "   " }""");

        var loaded = new SettingsStore(file).Load();

        Assert.Null(loaded.DisplayId);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("")]
    public void Load_CorruptOrUnexpectedJson_ReturnsDefaults(string contents)
    {
        using var temp = new TempDirectory();
        var file = temp.File("settings.json");
        File.WriteAllText(file, contents);

        var loaded = new SettingsStore(file).Load();

        Assert.Equal(AppSettings.DefaultPanelWidthDip, loaded.PanelWidthDip);
        Assert.Null(loaded.DisplayId);
        Assert.True(loaded.PauseOthersOnPlay);
    }

    [Theory]
    [InlineData(1920, 960)]
    [InlineData(1440, 920)]
    [InlineData(1280, 760)]
    [InlineData(1024, 504)]
    [InlineData(780, 260)]
    [InlineData(600, 200)]
    public void MaxWidthForDisplay_LeavesSpaceForOtherWindows(int displayWidthDip, int expected)
    {
        Assert.Equal(expected, AppSettings.MaxWidthForDisplay(displayWidthDip));
    }

    [Fact]
    public void DefaultFilePath_IsUnderAppDataSideHos()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SideHos",
            "settings.json");

        Assert.Equal(expected, SettingsStore.DefaultFilePath);
    }
}
