using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace PublicLobby.Pages;

// A picture taken in the game engine (Pages/Shared/_Shot.cshtml). Until wwwroot/shots/<File>.jpg exists the
// page shows a plain panel that says which picture belongs there.
public sealed record Shot(string File, string Label, string Css = "");

// The website's drawings and the few words that go with them.
public static partial class WebArt
{
    // The star chart for a match's map, or null for a map we have no drawing of (a server can run its own).
    // The lobby only knows a map by the NAME the game server reported, so the files are named after that:
    // tools/star-charts/charts.py writes them with the same rule. kind: "", "-plain" (no names) or "-small".
    public static string? Chart(IWebHostEnvironment env, string? map, string kind = "")
    {
        if (string.IsNullOrWhiteSpace(map))
            return null;
        var slug = NotSlug().Replace(LeftOut().Replace(map.Trim().ToLowerInvariant(), ""), "-").Trim('-');
        return Existing(env, $"/maps/{slug}{kind}.svg");
    }

    public static string? Picture(IWebHostEnvironment env, Shot shot) => Existing(env, $"/shots/{shot.File}.jpg");

    static string? Existing(IWebHostEnvironment env, string path) =>
        env.WebRootFileProvider.GetFileInfo(path).Exists ? path : null;

    // The address with its content hash, for places the asp-append-version tag helper does not reach.
    public static string Versioned(HttpContext http, string path) =>
        http.RequestServices.GetRequiredService<IFileVersionProvider>().AddFileVersionToPath(http.Request.PathBase, path);

    // The sides in the colors the game gives them.
    public static (string Label, string Dot) Winner(int team) =>
        team switch
        {
            0 => ("Blue won", "bg-side-blue"),
            1 => ("Red won", "bg-side-red"),
            2 => ("Gold won", "bg-side-gold"),
            3 => ("Violet won", "bg-side-violet"),
            4 => ("Green won", "bg-side-green"),
            5 => ("Pink won", "bg-side-pink"),
            _ => ($"Side {team + 1} won", "bg-text-dim"),
        };

    public static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n:N0} {many}";

    // "today", "yesterday" or the date. Days are UTC, like every time on the site.
    public static string Day(DateTimeOffset at)
    {
        var days = (DateTimeOffset.UtcNow.UtcDateTime.Date - at.UtcDateTime.Date).Days;
        return days switch
        {
            <= 0 => "today",
            1 => "yesterday",
            _ => "on " + at.UtcDateTime.ToString("MMMM d, yyyy"),
        };
    }

    // "Dec 30, 21:14", with the year once it is not this one.
    public static string Time(DateTimeOffset at) =>
        at.UtcDateTime.ToString(at.UtcDateTime.Year == DateTime.UtcNow.Year ? "MMM d, HH:mm" : "MMM d yyyy, HH:mm");

    [GeneratedRegex("^the |['\u2019]")]
    private static partial Regex LeftOut();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotSlug();
}
