using System.Globalization;

namespace StellarAllegiance.Launcher.Flow;

// The words on the buttons, and how sizes and times are written; what a state says is in LauncherFlow.Build.
// Voice = the game's menus (DESIGN.md): sentence case, whole and plain words. Symbols are NOT part of these
// strings: Saira has none, so the UI draws them as vector icons next to the text.
public static class LauncherCopy
{
    public const string NotesTitle = "Release notes";
    public const string NotesTitleAfterUpdate = "What's new";
    public const string ReleasesUrl = "https://github.com/wivuu/stellarallegiance/releases";

    public const string Play = "Play";
    public const string UpdateNow = "Update now";
    public const string RetryUpdate = "Try again";
    public const string RetryCheck = "Check again";
    public const string Cancel = "Cancel";
    public const string Relaunch = "Start it again";
    public const string OpenLogFolder = "Open the log folder";
    public const string SwitchToGame = "Switch to the game";
    public const string OpenReleases = "Releases page";
    public const string OpenInstallFolder = "Open its folder";

    public static string PlayVersion(string? version) => version is null ? Play : $"Play v{version}";

    public static string ReleaseTagUrl(string version) => $"{ReleasesUrl}/tag/v{version}";

    // "48.2 MB" — decimal megabytes, like every download UI. Invariant culture: the launcher runs with
    // InvariantGlobalization.
    public static string Bytes(long bytes)
    {
        if (bytes < 0)
            bytes = 0;
        if (bytes < 1_000_000)
            return (bytes / 1000.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
        if (bytes < 1_000_000_000)
            return (bytes / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        return (bytes / 1_000_000_000.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m"
        : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds:00}s"
        : $"{Math.Max(0, (int)t.TotalSeconds)}s";
}
