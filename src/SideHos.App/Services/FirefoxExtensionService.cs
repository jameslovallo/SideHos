using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;

namespace SideHos.App.Services;

/// <summary>
/// Locates the packaged Firefox extension and the local Firefox install so the
/// settings view can open Firefox's add-on page and reveal the extension file.
/// </summary>
public static class FirefoxExtensionService
{
    public const string AddonPageUrl = "about:debugging#/runtime/this-firefox";

    /// <summary>
    /// Opens Firefox on its temporary add-on page. Firefox Release blocks
    /// unsigned add-ons, so this page works with any installed Firefox.
    /// </summary>
    public static string OpenAddonPage()
    {
        var firefox = FindFirefoxExecutable();
        if (firefox is null)
        {
            return "Firefox was not found. Install Firefox, then try again.";
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = firefox,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(AddonPageUrl);
            using var process = Process.Start(startInfo);
            return "Firefox is open. Click “Load Temporary Add-on…”, then pick the SideHos extension file.";
        }
        catch (Exception ex)
        {
            return "Firefox could not open: " + ex.Message;
        }
    }

    /// <summary>Selects the extension file in Explorer and copies its path to the clipboard.</summary>
    public static string ShowExtensionFile()
    {
        var file = ResolveExtensionFile();
        if (file is null)
        {
            return "The SideHos extension file was not found next to the app. Reinstall SideHos to restore it.";
        }

        try
        {
            var package = new DataPackage();
            package.SetText(file);
            Clipboard.SetContent(package);
        }
        catch
        {
            // Explorer still reveals the file if the clipboard is busy.
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{file}\"",
                UseShellExecute = true,
            });
            return "The extension file is selected in Explorer and its path is copied. Paste it in the Firefox file picker.";
        }
        catch (Exception ex)
        {
            return "Explorer could not open: " + ex.Message;
        }
    }

    /// <summary>Returns the packaged XPI, or the source manifest.json when run from a build tree.</summary>
    public static string? ResolveExtensionFile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            var xpi = Path.Combine(directory.FullName, "extension", "sidehos@local.xpi");
            if (File.Exists(xpi))
            {
                return xpi;
            }

            var manifest = Path.Combine(directory.FullName, "extension", "manifest.json");
            if (File.Exists(manifest))
            {
                return manifest;
            }
        }

        return null;
    }

    public static string? FindFirefoxExecutable()
    {
        foreach (var candidate in RegistryCandidates())
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var candidate in CommonPathCandidates())
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<string> RegistryCandidates()
    {
        var hives = new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser };
        var views = new[] { RegistryView.Registry64, RegistryView.Registry32 };
        foreach (var hive in hives)
        {
            foreach (var view in views)
            {
                string? path = null;
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var appPath = baseKey.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\firefox.exe");
                    path = appPath?.GetValue(null) as string;
                }
                catch
                {
                    // Registry access is not guaranteed; fall back to the next lookup.
                }

                if (!string.IsNullOrWhiteSpace(path))
                {
                    yield return path.Trim().Trim('"');
                }
            }
        }

        foreach (var hive in hives)
        {
            foreach (var view in views)
            {
                string? path = null;
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var mozilla = baseKey.OpenSubKey(@"SOFTWARE\Mozilla\Mozilla Firefox");
                    if (mozilla is not null)
                    {
                        var current = mozilla.GetValue("CurrentVersion") as string;
                        if (string.IsNullOrEmpty(current))
                        {
                            current = mozilla.GetSubKeyNames().FirstOrDefault();
                        }

                        if (!string.IsNullOrEmpty(current))
                        {
                            using var main = mozilla.OpenSubKey(current + @"\Main");
                            path = main?.GetValue("PathToExe") as string;
                        }
                    }
                }
                catch
                {
                    // Registry access is not guaranteed; fall back to the next lookup.
                }

                if (!string.IsNullOrWhiteSpace(path))
                {
                    yield return path.Trim().Trim('"');
                }
            }
        }
    }

    private static IEnumerable<string> CommonPathCandidates()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var names = new[]
        {
            "Mozilla Firefox",
            "Firefox Developer Edition",
            "Firefox Nightly",
        };
        var roots = new[] { programFiles, programFilesX86, localAppData };
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }

            foreach (var name in names)
            {
                yield return Path.Combine(root, name, "firefox.exe");
            }
        }
    }
}
