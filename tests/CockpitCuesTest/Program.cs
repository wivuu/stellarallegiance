// Headless unit tests for the cockpit-cue edge detectors (client/scripts/CockpitCues.cs): HullCues (shield
// down / shield back / hull critical, fed by SystemRing), MatchCues (match start / payday, fed by Hud) and
// ResourceCues (ammo/energy dry-fire + pack-load-start, fed by Hud off the local pilot's resource gate).
// Console PASS/FAIL in the repo's idiom; exits non-zero on any failure. All three are pure latches/levels
// the HUD samples every frame, so what matters is WHEN they fire: once per real edge (or, for
// ResourceCues' dry-fire, every tick the gate stays blocked — the caller's own cooldown turns that into
// "once on press, then a periodic reminder while held").
using HullCue = HullCues.Cue;
using MatchCue = MatchCues.Cue;
using ResourceCue = ResourceCues.Cue;

int failures = 0;
void Check(bool cond, string label)
{
    if (cond)
        Console.WriteLine($"PASS: {label}");
    else
    {
        Console.WriteLine($"FAIL: {label}");
        failures++;
    }
}

// A 100-hull / 60-shield fighter, the shape hulls.yaml authors.
const float MaxHull = 100f,
    MaxShield = 60f;

// ---- HullCues: no subject, and the silent seed ----------------------------------------------------------
{
    var c = new HullCues();
    Check(c.Observe(null, 0f, 0f, 0f, 0f) == HullCue.None, "no hull: nothing to say");

    var ship = new object();
    // First sight of a hull whose shield is already down and hull already critical (a gunner boarding a
    // battered captain) is not an event.
    Check(c.Observe(ship, 20f, MaxHull, 0f, MaxShield) == HullCue.None, "first sight of a battered hull seeds silently");
    Check(c.Observe(ship, 18f, MaxHull, 0f, MaxShield) == HullCue.None, "…and further damage below the line stays quiet");
    Check(c.Observe(ship, 18f, MaxHull, 9.5f, MaxShield) == HullCue.ShieldUp, "its shield coming back still counts");
}

// ---- HullCues: shield down at a tenth, and back up a little above it -------------------------------------
{
    var c = new HullCues();
    var ship = new object();
    c.Observe(ship, MaxHull, MaxHull, MaxShield, MaxShield); // launch: full shield, seeds
    Check(c.Observe(ship, MaxHull, MaxHull, 20f, MaxShield) == HullCue.None, "shield hit, not popped: quiet");
    Check(c.Observe(ship, MaxHull, MaxHull, 0f, MaxShield) == HullCue.ShieldDown, "shield popped: ShieldDown");
    Check(c.Observe(ship, 90f, MaxHull, 0f, MaxShield) == HullCue.None, "still down while the hull takes hits: once only");
    Check(c.Observe(ship, 90f, MaxHull, 7f, MaxShield) == HullCue.None, "just over a tenth: not announced yet");
    Check(c.Observe(ship, 90f, MaxHull, 9.5f, MaxShield) == HullCue.ShieldUp, "clear of the line: ShieldUp");
    Check(c.Observe(ship, 90f, MaxHull, 30f, MaxShield) == HullCue.None, "recharging: quiet");
    Check(c.Observe(ship, 90f, MaxHull, MaxShield, MaxShield) == HullCue.None, "full again: quiet (up already said)");
    Check(c.Observe(ship, 90f, MaxHull, 6f, MaxShield) == HullCue.ShieldDown, "a tenth left is down: ShieldDown again");
    Check(c.Observe(ship, 90f, MaxHull, 0.2f, MaxShield) == HullCue.None, "...and losing the rest is no news");
}

// ---- ShieldLatch: one break per collapse, although the shield recharges under fire -----------------------
{
    var s = new ShieldLatch();
    Check(!s.Observe(MaxShield, 0f), "no shield, or its maximum not known yet: never broken");
    Check(!s.Observe(MaxShield, MaxShield) && !s.Broken, "full shield: whole");
    Check(!s.Observe(7f, MaxShield) && !s.Broken, "over a tenth: still whole");
    Check(s.Observe(5f, MaxShield) && s.Broken, "under a tenth: breaks");
    Check(!s.Observe(0f, MaxShield), "still out: breaks once");
    Check(!s.Observe(1f, MaxShield) && s.Broken, "a trickle of charge does not mend it");
    Check(!s.Observe(0f, MaxShield), "...so losing the trickle is not another break");
    Check(!s.Observe(7f, MaxShield) && s.Broken, "held right at the line: still broken");
    Check(!s.Observe(9.5f, MaxShield) && !s.Broken, "clear of it: whole again");
    Check(s.Observe(0f, MaxShield), "...and can break again");

    var late = new ShieldLatch();
    Check(!late.Observe(0f, MaxShield) && late.Broken, "first seen with its shield down: broken, but no break to show");
}

// ---- HullCues: shieldless hulls (scout, pod) never speak for a shield ----------------------------------
{
    var c = new HullCues();
    var pod = new object();
    c.Observe(pod, 40f, 40f, 0f, 0f);
    Check(c.Observe(pod, 38f, 40f, 0f, 0f) == HullCue.None, "no shield capacity: no shield cues");
}

// ---- HullCues: the hull alarm, its hysteresis, and the killing blow ------------------------------------
{
    var c = new HullCues();
    var ship = new object();
    c.Observe(ship, MaxHull, MaxHull, 0f, 0f);
    Check(c.Observe(ship, 30f, MaxHull, 0f, 0f) == HullCue.None, "30%: above the line");
    Check(c.Observe(ship, 25f, MaxHull, 0f, 0f) == HullCue.HullCritical, "25%: HullCritical (at the line counts)");
    Check(c.Observe(ship, 10f, MaxHull, 0f, 0f) == HullCue.None, "deeper: once only");
    Check(c.Observe(ship, 30f, MaxHull, 0f, 0f) == HullCue.None, "healed to 30%: not re-armed yet");
    Check(c.Observe(ship, 24f, MaxHull, 0f, 0f) == HullCue.None, "dipping back under from 30%: stays quiet");
    Check(c.Observe(ship, 40f, MaxHull, 0f, 0f) == HullCue.None, "healed past 35%: re-armed, quietly");
    Check(c.Observe(ship, 20f, MaxHull, 0f, 0f) == HullCue.HullCritical, "re-armed alarm sounds again");

    var doomed = new HullCues();
    var hull = new object();
    doomed.Observe(hull, 30f, MaxHull, 0f, MaxShield);
    Check(
        doomed.Observe(hull, 0f, MaxHull, 0f, MaxShield) == HullCue.None,
        "killing blow (30% -> 0): the explosion speaks, not the alarm"
    );

    var both = new HullCues();
    var bomber = new object();
    both.Observe(bomber, 40f, MaxHull, 10f, MaxShield);
    Check(
        both.Observe(bomber, 20f, MaxHull, 0f, MaxShield) == (HullCue.ShieldDown | HullCue.HullCritical),
        "one hit pops the shield AND crosses the line: both cues"
    );
}

// ---- HullCues: a new hull re-seeds (launch, respawn, the escape pod) ----------------------------------
{
    var c = new HullCues();
    var fighter = new object();
    c.Observe(fighter, MaxHull, MaxHull, MaxShield, MaxShield);
    c.Observe(fighter, 20f, MaxHull, 0f, MaxShield); // shield down + critical
    var pod = new object();
    Check(c.Observe(pod, 40f, 40f, 0f, 0f) == HullCue.None, "fighter -> escape pod: a new hull, no cues");
    var relaunch = new object();
    Check(
        c.Observe(relaunch, MaxHull, MaxHull, MaxShield, MaxShield) == HullCue.None,
        "pod -> relaunch: no ShieldUp for a fresh shield"
    );
    Check(
        c.Observe(relaunch, MaxHull, MaxHull, 0f, MaxShield) == HullCue.ShieldDown,
        "the relaunched hull's latches are live"
    );
    Check(c.Observe(null, 0f, 0f, 0f, 0f) == HullCue.None, "docked / shipless: nothing");
    Check(
        c.Observe(relaunch, MaxHull, MaxHull, MaxShield, MaxShield) == HullCue.None,
        "the same hull after a gap re-seeds too"
    );
}

// ---- HullCues: a max not yet known (class def still streaming) is judged only once it is --------------
{
    var c = new HullCues();
    var ridden = new object();
    Check(c.Observe(ridden, 50f, 0f, 0f, 0f) == HullCue.None, "max hull 0: unjudged");
    Check(c.Observe(ridden, 20f, MaxHull, 0f, MaxShield) == HullCue.None, "def lands: the first real read seeds silently");
    Check(c.Observe(ridden, 20f, MaxHull, 9.5f, MaxShield) == HullCue.ShieldUp, "and edges from there");
}

// ---- MatchCues: the start horn only for a flip seen on this connection --------------------------------
// Phase() takes whether the reported phase is Active — Lobby and Ended both read live: false.
{
    var m = new MatchCues();
    Check(m.Phase(live: true) == MatchCue.None, "joining a live match: no horn");
    Check(m.Phase(live: true) == MatchCue.None, "…nor on the snapshots after");
    Check(m.Phase(live: false) == MatchCue.None, "Active -> Ended (not live): no start");
    Check(m.Phase(live: false) == MatchCue.None, "Ended -> Lobby (still not live): no start");
    Check(m.Phase(live: true) == MatchCue.MatchStart, "Lobby -> Active: MatchStart");
    Check(m.Phase(live: true) == MatchCue.None, "held Active: once only");

    m.Forget(); // a drop: the reconnect lands in the same live match
    Check(m.Phase(live: true) == MatchCue.None, "reconnecting into a live match: no horn");

    var fresh = new MatchCues();
    fresh.Phase(live: false);
    Check(fresh.Phase(live: true) == MatchCue.MatchStart, "a fresh client that saw the lobby hears the start");
}

// ---- MatchCues: payday on a rise, rate-limited, never on the opening balance --------------------------
{
    var m = new MatchCues();
    Check(m.Credits(0.0, 0, null) == MatchCue.None, "no balance: nothing");
    Check(m.Credits(1.0, 0, 1000) == MatchCue.None, "the opening balance seeds silently");
    Check(m.Credits(2.0, 0, 1200) == MatchCue.Payday, "paid: Payday");
    Check(m.Credits(5.0, 0, 1300) == MatchCue.None, "another deposit inside the gap: quiet");
    Check(m.Credits(6.0, 0, 900) == MatchCue.None, "spending: quiet");
    Check(m.Credits(12.0, 0, 1000) == MatchCue.Payday, "a rise after the gap: Payday");
    Check(m.Credits(30.0, 1, 5000) == MatchCue.None, "switched teams: the new team's balance seeds");
    Check(m.Credits(31.0, 1, null) == MatchCue.None, "left the match: baseline dropped");
    Check(m.Credits(32.0, 1, 5000) == MatchCue.None, "next match's opening balance seeds silently");
    m.Forget();
    Check(m.Credits(33.0, 1, 6000) == MatchCue.None, "after Forget the next balance seeds silently");
    Check(m.Credits(44.0, 1, 6500) == MatchCue.Payday, "and rises pay out again");
}

// ---- ResourceCues: dry fire on press, and again every tick it stays held+blocked -----------------------
{
    var c = new ResourceCues();
    Check(c.Observe(GateBlock.None, false) == ResourceCue.None, "affordable and idle: nothing");
    Check(c.Observe(GateBlock.NoEnergy, false) == ResourceCue.DryFireEnergy, "held against an empty energy pool");
    Check(
        c.Observe(GateBlock.NoEnergy, false) == ResourceCue.DryFireEnergy,
        "…and again next tick (still held): the caller's own cooldown throttles the repeat, not this"
    );
    Check(c.Observe(GateBlock.None, false) == ResourceCue.None, "energy recovered: quiet");
    Check(c.Observe(GateBlock.NoAmmo, false) == ResourceCue.DryFireAmmo, "held against an empty magazine, no pack aboard");
}

// ---- ResourceCues: a pack loading is quiet on the gate (it already said its piece once) ----------------
{
    var c = new ResourceCues();
    Check(c.Observe(GateBlock.NoAmmo, false) == ResourceCue.DryFireAmmo, "dry, nothing loading yet");
    Check(
        c.Observe(GateBlock.Loading, true) == ResourceCue.PackLoadStart,
        "a pack commits: PackLoadStart, not another dry click"
    );
    Check(c.Observe(GateBlock.Loading, true) == ResourceCue.None, "still loading: quiet (once only)");
    Check(c.Observe(GateBlock.None, false) == ResourceCue.None, "the charge lands, gun affordable again: quiet");
}

// ---- ResourceCues: PackLoadStart fires standalone, even with the trigger released --------------------
{
    var c = new ResourceCues();
    Check(c.Observe(GateBlock.None, false) == ResourceCue.None, "seed: not firing, nothing loading");
    Check(
        c.Observe(GateBlock.None, true) == ResourceCue.PackLoadStart,
        "a pack starts loading (turret drained it): PackLoadStart alone"
    );
    Check(c.Observe(GateBlock.None, true) == ResourceCue.None, "still loading: once only");
}

// ---- ResourceCues: energy and ammo dry-fire never combine, and a fresh instance seeds quiet -----------
{
    var c = new ResourceCues();
    Check(
        c.Observe(GateBlock.NoEnergy, true) == (ResourceCue.DryFireEnergy | ResourceCue.PackLoadStart),
        "an energy-starved cloak while a turret's ammo pack also commits: both cues, independent flags"
    );
    Check(
        c.Observe(GateBlock.NoAmmo, true) == ResourceCue.DryFireAmmo,
        "next tick: ammo dry (pack already latched loading=true so no repeat PackLoadStart)"
    );
}

// ---- LowCue: once on the way down, again only after a refill ------------------------------------------
{
    var c = LowCue.Energy();
    object ship = new();
    Check(!c.Observe(ship, 2f, 100f), "a hull first seen nearly empty: quiet");
    Check(!c.Observe(ship, 100f, 100f), "full: quiet");
    Check(!c.Observe(ship, 6f, 100f), "not low yet");
    Check(c.Observe(ship, 4f, 100f), "just ran low");
    Check(
        !c.Observe(ship, 0f, 100f) && !c.Observe(ship, 20f, 100f) && !c.Observe(ship, 4f, 100f),
        "hovering at the bottom: quiet"
    );
    Check(!c.Observe(ship, 30f, 100f) && c.Observe(ship, 4f, 100f), "filled up some and low again");
    Check(!c.Observe(new object(), 0f, 100f) && !c.Observe(null, 0f, 0f), "another hull, or none: quiet");
}

// ---- RosterCue: who comes and goes ------------------------------------------------------------------------
{
    var c = new RosterCue();
    Check(c.Observe(null, 0, 0, false) == RosterCue.Cue.None, "no match: quiet");
    Check(c.Observe(0, 2, 1, true) == RosterCue.Cue.None, "joining a match, even as its commander: quiet");
    Check(c.Observe(0, 3, 1, true) == RosterCue.Cue.Recruits, "one more on our side");
    Check(c.Observe(0, 2, 1, true) == RosterCue.Cue.None, "one of ours left: quiet");
    Check(c.Observe(0, 2, 2, true) == RosterCue.Cue.EnemyJoined, "one more against us");
    Check(c.Observe(0, 2, 1, true) == RosterCue.Cue.EnemyLeft, "one fewer against us");
    Check(c.Observe(1, 1, 3, false) == RosterCue.Cue.None, "we changed sides: quiet");
    Check(c.Observe(1, 1, 3, true) == RosterCue.Cue.MadeCommander, "the command is ours");
    Check(c.Observe(1, 1, 3, true) == RosterCue.Cue.None, "once");
}

// ---- LoadCue: the last round, and a fresh load from the hold ---------------------------------------------
{
    var c = new LoadCue();
    object ship = new();
    Check(c.Observe(ship, 3) == LoadCue.Cue.None, "a new hull: quiet");
    Check(c.Observe(ship, 2) == LoadCue.Cue.None, "one spent: quiet");
    Check(c.Observe(ship, 6) == LoadCue.Cue.Reloaded, "the rack is full again");
    Check(c.Observe(ship, 8) == LoadCue.Cue.None, "rounds picked up: quiet");
    c.Observe(ship, 1);
    Check(c.Observe(ship, 0) == LoadCue.Cue.Empty, "the last one is gone");
    Check(c.Observe(ship, 0) == LoadCue.Cue.None, "said once");
    Check(
        c.Observe(new object(), 6) == LoadCue.Cue.None && c.Observe(new object(), 0) == LoadCue.Cue.None,
        "another hull: quiet"
    );
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;
