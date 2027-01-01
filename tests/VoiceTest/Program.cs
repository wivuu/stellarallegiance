// VoiceTest: every alert and quick call has its spoken line (client/scripts/VoiceLines.cs), every line its file and every
// file its use, and a speaker never talks over itself (VoiceQueue.cs).

using System.Text.RegularExpressions;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

int failures = 0;
void Check(bool cond, string pass, string fail = "")
{
    Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {pass}: {fail}");
    if (!cond)
        failures++;
}

var files = Directory
    .GetFiles(Path.Combine(AppContext.BaseDirectory, "audio"), "voice_*.ogg")
    .Select(f => Path.GetFileNameWithoutExtension(f)["voice_".Length..])
    .ToHashSet();
var said = new HashSet<string>();

// ---- alerts ----
string[] models = ["ic_garrison", "ic_outpost", "ic_supremacy", "ic_shipyard", "ic_teleport", "ic_expansion", "ic_tactical"];
byte[] aboutBases =
[
    AlertKind.BaseAttacked,
    AlertKind.ConstructorAttacked,
    AlertKind.ConstructorLost,
    AlertKind.BaseLost,
    AlertKind.SectorLost,
    AlertKind.EnemyBaseLost,
];
foreach (byte kind in aboutBases)
foreach (string model in models)
foreach (bool captured in new[] { false, true })
    Expect(new AlertMessage { Kind = kind, Captured = captured }, model);
foreach (
    byte kind in new[]
    {
        AlertKind.MinerAttacked,
        AlertKind.MinerLost,
        AlertKind.CarrierAttacked,
        AlertKind.CarrierLost,
        AlertKind.SectorSecured,
        AlertKind.SectorLost,
        AlertKind.ResearchDone,
    }
)
    Expect(new AlertMessage { Kind = kind }, null);
foreach (var threat in Enum.GetValues<AlertThreat>().Where(t => t != AlertThreat.None))
    Expect(new AlertMessage { Kind = AlertKind.ThreatSpotted, About = (byte)threat }, null);
Check(
    VoiceLines.Of(new AlertMessage { Kind = AlertKind.ConstructorLost }, null).Length == 0,
    "a drone that builds no base is lost without a word"
);

void Expect(AlertMessage alert, string? model)
{
    string[] lines = VoiceLines.Of(alert, model);
    said.UnionWith(lines);
    // Allegiance recorded no line for a receiver that is captured.
    string[] missing = [.. lines.Where(l => !files.Contains(l) && !l.EndsWith("teleport_captured"))];
    Check(
        lines.Length > 0 && missing.Length == 0,
        $"alert {alert.Kind} {model} {(alert.Captured ? "captured" : "")}",
        $"no file for {string.Join(", ", missing)}"
    );
}

// ---- quick calls ----
foreach (var call in QuickCalls.All)
{
    string? line = VoiceLines.OfCall(call.Id);
    if (line is not null)
        said.Add(line);
    Check(line is null ? call.Id == 65 : files.Contains(line), $"call {call.Id} \"{call.Text}\"", $"{line ?? "no line"}");
}
Check(
    QuickCalls.All.Select(c => VoiceLines.OfCall(c.Id)).OfType<string>().GroupBy(l => l).All(g => g.Count() == 1),
    "no two calls share a line"
);

// ---- what the server has said aloud ----
foreach (var line in Enum.GetValues<SpokenLine>())
foreach (
    byte about in line switch
    {
        SpokenLine.ConstructorWantsRock => [.. Enum.GetValues<RockClass>().Select(r => (byte)r), SpokenMessage.AnyRock],
        SpokenLine.LayerWantsPlace => [(byte)WeaponKind.Mine, (byte)WeaponKind.Probe],
        _ => new byte[] { 0 },
    }
)
foreach (string? model in line == SpokenLine.BaseBuilt ? models : new string?[] { null })
{
    string? spoken = VoiceLines.Of(new SpokenMessage { Line = (byte)line, About = about }, model);
    Check(spoken is not null && files.Contains(spoken), $"spoken {line} {about} {model}", spoken ?? "no line");
    said.Add(spoken ?? "");
}
Check(
    VoiceLines.Of(new SpokenMessage { Line = byte.MaxValue }, null) is null,
    "a line this client does not know is not said"
);

// ---- the countdown and the station's announcements, by number ----
said.UnionWith(Enumerable.Range(1, 10).Select(n => $"ship_countdown_{n}"));
said.UnionWith(Enumerable.Range(1, 13).Select(n => $"hangar_{n}"));

// ---- the ship's own lines, which the HUD names in place ----
string code = string.Join(
    "\n",
    Directory
        .GetFiles(Path.Combine(AppContext.BaseDirectory, "scripts"), "*.cs", SearchOption.AllDirectories)
        .Select(File.ReadAllText)
);
foreach (Match m in Regex.Matches(code, @"Voice\.(Ship|News)\(([^;]*)\);"))
foreach (Match name in Regex.Matches(m.Groups[2].Value, "(?<!\\$)\"([a-z_]+)\""))
    said.Add((m.Groups[1].Value == "Ship" ? "ship_" : "") + name.Groups[1].Value);
foreach (string what in new[] { "missiles", "chaff", "dispenser" }) // HudAlerts.WatchStores puts these together
    said.UnionWith([$"ship_{what}_empty", $"ship_{what}_reload"]);
string[] unheard = [.. files.Except(said)],
    absent = [.. said.Except(files).Where(l => !l.EndsWith("teleport_captured"))];
Check(absent.Length == 0, "every line has its file", string.Join(", ", absent));
Check(unheard.Length == 0, "every file is used", string.Join(", ", unheard));

// ---- the queue ----
{
    var q = new VoiceQueue();
    Check(q.Next(0) is null, "nothing to say");
    q.Add("a", 0);
    Check(q.Next(0) == "a", "a line is said");
    q.Add("a", 0.5);
    q.Add("b", 0.5);
    q.Add("b", 0.6);
    Check(q.Next(1) == "b", "not again what is being said");
    Check(q.Next(2) is null, "nor twice what is waiting");
    q.Add("b", 3);
    Check(q.Next(3) == "b", "but again once it is over");
    q.Next(4);

    q.Add("news 1", 5);
    q.Add("news 2", 5);
    q.Add("hull", 5, urgent: true);
    q.Add("shield", 5, urgent: true);
    Check(
        q.Next(5) == "hull" && q.Next(6) == "shield" && q.Next(7) == "news 1" && q.Next(8) == "news 2",
        "our ship's lines go ahead of the news, each in order"
    );
    q.Add("old", 10);
    q.Add("fresh", 15);
    Check(q.Next(10 + VoiceQueue.KeepSec + 1) == "fresh", "what waited too long is dropped");
}

Console.WriteLine(failures == 0 ? "All voice tests passed." : $"{failures} failure(s).");
return failures == 0 ? 0 : 1;
