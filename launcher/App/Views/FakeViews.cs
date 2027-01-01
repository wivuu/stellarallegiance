using StellarAllegiance.Launcher.Flow;
using StellarAllegiance.Launcher.Lobby;
using StellarAllegiance.Launcher.Update;

namespace StellarAllegiance.Launcher.Views;

// `--launcher-fake=<scenario>` — puts the window into any state WITHOUT an install, a feed or a game, by
// handing it a ready-made LauncherView. With `--launcher-shot=<png>` that is how every state gets captured
// to be looked at (the launcher's counterpart of the game's `--ui-open` + `--ui-shot`).
public static class FakeViews
{
    public static readonly string[] Names =
    [
        "checking",
        "rocks",
        "uptodate",
        "available",
        "downloading",
        "rebuilding",
        "applying",
        "updated",
        "checkfailed",
        "updatefailed",
        "launching",
        "adopted",
        "crashed",
        "requested",
        "missing",
        "dev",
        "translocated",
        Settings,
    ];

    public const string Settings = "settings"; // the settings over an ordinary window

    public static readonly LobbySnapshot Lobby = new(ServersOnline: 3, PilotsOnline: 12);

    private const string SampleNotes = """
        ## What's Changed
        * Crew-served **turret** stations: gunners aim freely inside a 105° cone by @onionhammer in https://github.com/wivuu/stellarallegiance/pull/84
        * Salvage: per-item drop rolls and a `cargo-capacity` hold
        * Fix the macOS app name in the release workflow

        **Full Changelog**: https://github.com/wivuu/stellarallegiance/compare/v0.0.12...v0.0.13
        """;

    // More than fits, to see it scroll.
    private const string LongNotes = """
        ## Flying
        * Crew-served **turret** stations: gunners aim freely inside a 105° cone by @onionhammer in https://github.com/wivuu/stellarallegiance/pull/84
        * Autopilot and drones only fly through alephs your side knows
        * Leaving the sector costs a tenth of the armor it used to

        ## Menus
        * The launcher looks like the game's menus
        * Settings: how much detail the nebulas have, and contact shading
        * Pilots: the ladder, with each pilot's last five matches

        ## Fixes
        * Salvage: per-item drop rolls and a `cargo-capacity` hold
        * No more stall when a station comes into view
        * The star of a warp gate stays in view from every angle
        * Fix the macOS app name in the release workflow

        **Full Changelog**: https://github.com/wivuu/stellarallegiance/compare/v0.0.12...v0.0.13
        """;

    public static LauncherView? Get(string name)
    {
        const string footer = "v0.0.12 · Stable · osx-arm64";
        var play = new ButtonView(LauncherCopy.Play, LauncherCommand.Play);
        var playCurrent = new ButtonView(LauncherCopy.PlayVersion("0.0.12"), LauncherCommand.Play);

        LauncherView Make(
            LauncherState state,
            string title,
            Tone tone,
            string pill = "",
            string subline = "",
            BarMode bar = BarMode.Hidden,
            ButtonView? primary = null,
            ButtonView? secondary = null,
            AlertView? alert = null,
            int percent = 0,
            string? notes = null,
            string notesTitle = LauncherCopy.NotesTitle,
            string foot = footer,
            int? countdown = null
        ) =>
            new(
                state,
                title,
                tone,
                pill,
                subline,
                bar,
                percent,
                primary,
                secondary,
                alert,
                notesTitle,
                notes is null ? [] : [new("0.0.13", notes)],
                foot,
                countdown
            );

        return name switch
        {
            "checking" => Make(
                LauncherState.Checking,
                "Checking for updates",
                Tone.Accent,
                bar: BarMode.Sweep,
                primary: play with
                {
                    Enabled = false,
                }
            ),
            "rocks" => Make(
                LauncherState.MakingRocks,
                "Making the asteroids",
                Tone.Accent,
                "5 of 13",
                "Made here once, to keep the download small",
                bar: BarMode.Fill,
                primary: play with
                {
                    Enabled = false,
                },
                percent: 36
            ),
            "uptodate" => Make(LauncherState.UpToDate, "Ready to play", Tone.Ok, "Up to date", primary: play),
            "available" => Make(
                LauncherState.UpdateAvailable,
                "Update available",
                Tone.Warn,
                "Version 0.0.13",
                "9.6 MB to download, 359.8 MB in full",
                primary: new ButtonView(LauncherCopy.UpdateNow, LauncherCommand.Update),
                secondary: playCurrent,
                notes: SampleNotes
            ),
            "downloading" => Make(
                LauncherState.Downloading,
                "Downloading the update",
                Tone.Accent,
                subline: "62%",
                bar: BarMode.Fill,
                secondary: new ButtonView(LauncherCopy.Cancel, LauncherCommand.Cancel),
                percent: 62,
                notes: SampleNotes
            ),
            "rebuilding" => Make(
                LauncherState.Downloading,
                "Putting the update together",
                Tone.Accent,
                subline: "This can take a minute",
                bar: BarMode.Sweep,
                secondary: new ButtonView(LauncherCopy.Cancel, LauncherCommand.Cancel, Enabled: false),
                notes: SampleNotes
            ),
            "applying" => Make(
                LauncherState.Applying,
                "Installing the update",
                Tone.Accent,
                subline: "The launcher restarts by itself",
                bar: BarMode.Sweep,
                notes: SampleNotes
            ),
            "updated" => Make(
                LauncherState.UpdatedJustNow,
                "Ready to play",
                Tone.Ok,
                "Updated to version 0.0.13",
                "Starts in 3 s, any key stops it",
                primary: play,
                notes: LongNotes,
                notesTitle: LauncherCopy.NotesTitleAfterUpdate,
                foot: "v0.0.13 · Stable · osx-arm64",
                countdown: 3
            ),
            "checkfailed" => Make(
                LauncherState.CheckFailed,
                "Ready to play",
                Tone.Neutral,
                "Couldn't check for updates",
                primary: play,
                secondary: new ButtonView(LauncherCopy.RetryCheck, LauncherCommand.RetryCheck, Enabled: false)
            ),
            "updatefailed" => Make(
                LauncherState.UpdateFailed,
                "The update failed",
                Tone.Danger,
                primary: new ButtonView(LauncherCopy.RetryUpdate, LauncherCommand.RetryUpdate),
                secondary: playCurrent,
                alert: new AlertView(Tone.Danger, "The download failed", "The version you have is untouched."),
                notes: SampleNotes
            ),
            "launching" => Make(LauncherState.Launching, "Starting the game", Tone.Accent, bar: BarMode.Sweep),
            "adopted" => Make(
                LauncherState.GameAdopted,
                "The game is running",
                Tone.Ok,
                subline: "Updates wait until you close it",
                primary: new ButtonView(LauncherCopy.SwitchToGame, LauncherCommand.SwitchToGame)
            ),
            "crashed" => Make(
                LauncherState.GameCrashed,
                "The game crashed",
                Tone.Danger,
                primary: new ButtonView(LauncherCopy.Relaunch, LauncherCommand.Relaunch),
                secondary: new ButtonView(LauncherCopy.OpenLogFolder, LauncherCommand.OpenLogFolder),
                alert: new AlertView(Tone.Danger, "Exit code 139 after 12m 04s", "Its log may say why.")
            ),
            "requested" => Make(
                LauncherState.UpdateRequestedByGame,
                "Getting the update",
                Tone.Accent,
                subline: "Looking for the newest version",
                bar: BarMode.Sweep,
                secondary: new ButtonView(LauncherCopy.Cancel, LauncherCommand.Cancel)
            ),
            "missing" => Make(
                LauncherState.GameMissing,
                "The game's files are missing",
                Tone.Warn,
                primary: new ButtonView(LauncherCopy.OpenInstallFolder, LauncherCommand.OpenInstallFolder),
                secondary: new ButtonView(LauncherCopy.OpenReleases, LauncherCommand.OpenReleases),
                alert: new AlertView(
                    Tone.Warn,
                    "Install it again to repair this",
                    "The installer is on the releases page. The game should be at …/game/stellarallegiance."
                )
            ),
            "dev" => Make(
                LauncherState.NotInstalled,
                "Development build",
                Tone.Neutral,
                subline: "Not installed, so it doesn't update",
                primary: play with
                {
                    Enabled = false,
                },
                foot: "Development build · Not installed · osx-arm64"
            ),
            "translocated" => Make(
                LauncherState.UpToDate,
                "Ready to play",
                Tone.Neutral,
                "Updates are off",
                primary: play,
                alert: new AlertView(
                    Tone.Warn,
                    "Move Stellar Allegiance to Applications",
                    "macOS runs this copy from a temporary folder, where it can't be updated. Quit, drag the app into Applications, and start it from there."
                )
            ),
            _ => null,
        };
    }
}
