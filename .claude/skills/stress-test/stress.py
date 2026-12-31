#!/usr/bin/env python3
"""Performance runs of the real server and client, one scenario at a time. See SKILL.md.

  stress.py build                      build Release server, client and bots
  stress.py list                       the scenarios and their steps
  stress.py run S1:100 [S3:50 ...]     run steps one after the other (S1 alone = all its steps)
  stress.py report                     all results so far as one table

Options: --out DIR (results), --repeat N, --seconds N (client run length), --map plain|heavy.
"""
import argparse, collections, json, os, platform, re, shutil, signal, socket, statistics, subprocess, sys, time
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
SERVER = ROOT / "server/bin/Release/net11.0/SimServer.dll"
BOTS = ROOT / "tools/simbot/bin/Release/net11.0/SimBot.dll"
CROWD_AT = 16  # match seconds until the crowd appears: the client has loaded and warmed up by then
SETTLE = 4     # seconds after it that are not measured (the insertion has its own numbers)


def ships(n, extra=""):
    return f"ships={n}{',' + extra if extra else ''}"


# step -> settings. stress = the server's --stress; bots = simbot connections instead of a client;
# pigs = drones per team; fire = gun cadence factor; flags = extra client flags; map = arena.
SCENARIOS = {
    "S0": ("baseline: one client, nothing else", {"1": dict(stress="ships=0")}),
    "S1": ("ships in view, flying", {str(n): dict(stress=ships(n, "move=1")) for n in (25, 50, 100, 200)}),
    "S2": ("gunfire, nobody dies", {
        **{str(n): dict(stress=ships(n, "fire=1")) for n in (25, 50, 100)},
        "100x3": dict(stress=ships(100, "fire=1"), fire=3)}),
    "S3": ("ships exploding together, every 4 s", {
        str(k): dict(stress=ships(max(k, 20), f"kill={k}@4")) for k in (5, 20, 50, 100)}),
    "S4": ("stations in one sector", {str(n): dict(stress=f"bases={n}") for n in (2, 6, 12, 24)}),
    "S5": ("stations dying together, every 6 s", {
        str(k): dict(stress=f"bases={k * 2},basekill={k}@6") for k in (1, 3, 6)}),
    "S7": ("missiles, mines, chaff, probes, salvage", {
        str(n): dict(stress=ships(n, "ordnance=1,kill=5@4")) for n in (20, 50, 100)}),
    "S9": ("command map open over a crowd", {
        str(n): dict(stress=ships(n, "move=1"), flags=["--stress-map"]) for n in (50, 100, 200)}),
    "S10": ("gunfire in dust, among rocks and planets", {
        str(n): dict(stress=ships(n, "fire=1,move=1"), map="heavy") for n in (0, 50, 100)}),
    "S11": ("server: bots packed into one knot", {str(n): dict(bots=n) for n in (50, 100, 200, 300)}),
    "S12": ("server: drones fighting", {str(n): dict(bots=2, pigs=n // 2) for n in (40, 120, 240)}),
    "S13": ("everything at once", {
        str(n): dict(stress=ships(n, f"move=1,fire=1,ordnance=1,kill={n // 10}@4,bases=6,basekill=1@8"), map="heavy")
        for n in (50, 100, 200)}),
    "S14": ("soak: everything, 10 minutes", {
        "50": dict(stress=ships(50, "move=1,fire=1,ordnance=1,kill=5@4,bases=6"), map="heavy", seconds=600)}),
}

PLAIN = """name: Stress Pit
links:
  - [0, 1]
sectors:
  - id: 0
    name: Pit West
    radius: 2500
    map-pos: [-0.5, 0]
    garrison: { team: 0 }
    asteroids: none
  - id: 1
    name: Pit East
    radius: 2500
    map-pos: [0.5, 0]
    garrison: { team: 1 }
    asteroids: none
"""
HEAVY = PLAIN.replace("    asteroids: none\n", """    asteroids: field
    asteroid-density: 2.5
    environment:
      sun: { azimuth: 40, elevation: 22, energy: 4, god-rays: 1 }
      dust: { amount: 0.6, opacity: 0.1, color: [0.3, 0.25, 0.2] }
      planets:
        - { type: gas-giant, azimuth: 200, elevation: 8, distance: 6, radius: 1.8, rings: { tilt: 16 } }
""", 1)
SETTINGS = '[display]\n\nwindow_mode="windowed"\nvsync="off"\nmax_fps=0\n'


def sh(*args, **kw):
    return subprocess.run([str(a) for a in args], check=True, **kw)


def build():
    for project in ("server", "tools/simbot", "client/stellarallegiance.csproj"):
        sh("dotnet", "build", ROOT / project, "-c", "Release", "-v", "q", "-nologo", "-clp:ErrorsOnly")
    # Godot started with --path always loads the Debug folder.
    mono = ROOT / "client/.godot/mono/temp/bin"
    if not mono.is_dir():
        sys.exit("the client has no import cache (client/.godot): see SKILL.md, Set up")
    (mono / "Debug").mkdir(exist_ok=True)
    for dll in (mono / "Release").glob("*.dll"):
        shutil.copy2(dll, mono / "Debug" / dll.name)


def godot():
    if os.environ.get("GODOT"):
        return os.environ["GODOT"]
    mac = "/Applications/Godot_mono.app/Contents/MacOS/Godot"
    return mac if os.path.exists(mac) else shutil.which("godot-mono") or shutil.which("godot") or sys.exit("no Godot: set $GODOT")


def quiet(out):
    """The launch prefix that keeps the window from taking the focus (macOS only)."""
    if platform.system() != "Darwin":
        return []
    tool = out / "quiet_launch"
    if not tool.exists():
        sh("swiftc", "-O", "-o", tool, HERE / "quiet_launch.swift")
    return [str(tool)]


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def content(work, cfg):
    """A content copy with endless credits, and this step's drones and gun cadence."""
    core = work / "core"
    shutil.rmtree(core, ignore_errors=True)
    shutil.copytree(ROOT / "server/Content/core", core)

    def edit(path, pairs):
        text = path.read_text()
        for pattern, new in pairs:
            text, n = re.subn(pattern, new, text, flags=re.M)
            assert n, f"{path.name}: nothing matches {pattern}"
        path.write_text(text)

    edit(core / "factions/iron-coalition.yaml", [(r"^bonus-money:.*", "bonus-money: 5000000"), (r"^income-money:.*", "income-money: 500000")])
    if pigs := cfg.get("pigs"):
        edit(core / "world.yaml", [
            (r"max-pigs-per-team: \d+", f"max-pigs-per-team: {pigs}"), (r"squad-delay-seconds: \d+", "squad-delay-seconds: 1"),
            (r"spawn-stagger-seconds: [\d.]+", "spawn-stagger-seconds: 0.05"), (r"wander-period-seconds: \d+", "wander-period-seconds: 5")])
    if fire := cfg.get("fire"):
        edit(core / "weapons.yaml", [(r"^(\s*fire-interval-ticks:) (\d+)", lambda m: f"{m[1]} {max(1, int(m[2]) // fire)}")])
    maps = work / "maps"
    maps.mkdir(exist_ok=True)
    (maps / "stress.yaml").write_text(HEAVY if cfg.get("map") == "heavy" else PLAIN)
    return core, maps


def stop(proc):
    if proc and proc.poll() is None:
        proc.send_signal(signal.SIGTERM)
        try:
            proc.wait(8)
        except subprocess.TimeoutExpired:
            proc.kill()


def cpu_and_memory(pid):
    p = subprocess.run(["ps", "-o", "cputime=,rss=", "-p", str(pid)], capture_output=True, text=True).stdout.split()
    if len(p) != 2:
        return None
    seconds = 0.0
    for part in re.split("[:-]", p[0]):
        seconds = seconds * 60 + float(part)
    return seconds, int(p[1]) / 1024


def run(name, step, cfg, out, seconds):
    folder = out / f"{name}-{step}"
    n = 1
    while (folder / str(n)).exists():
        n += 1
    work = folder / str(n)
    work.mkdir(parents=True)
    core, maps = content(work, cfg)
    port = free_port()
    seconds = cfg.get("seconds", seconds)
    env = os.environ | {
        "SIM_PUBLIC_NAME": "", "SIM_RNG_SEED": "1", "SIM_PIGS": "1" if cfg.get("pigs") else "0",
        "Logging__LogLevel__Default": "Debug", "Logging__LogLevel__SimServer.Sim": "Information", **cfg.get("env", {})}
    args = ["dotnet", SERVER, "--port", port, "--seed", 1, "--autostart", "--tick-stats", "--content", core / "core.manifest.yaml",
            "--world", core / "world.yaml", "--maps-dir", maps, "--map", "Stress Pit"]
    if cfg.get("stress"):
        args += ["--stress", f"at={CROWD_AT},{cfg['stress']}"]
    server = client = None
    others = subprocess.run(["pgrep", "-f", "MacOS/Godot"], capture_output=True, text=True).stdout.split()
    try:
        server = subprocess.Popen([str(a) for a in args], env=env, stdout=open(work / "server.log", "w"), stderr=subprocess.STDOUT)
        for _ in range(60):
            if server.poll() is not None:
                sys.exit("the server did not start:\n" + (work / "server.log").read_text()[-800:])
            try:
                urllib.request.urlopen(f"http://127.0.0.1:{port}/health", timeout=1)
                break
            except OSError:
                time.sleep(0.25)
        log = open(work / "client.log", "w")
        if bots := cfg.get("bots"):
            seconds = cfg.get("seconds", 25)
            client = subprocess.Popen(
                ["dotnet", str(BOTS), "--bots", str(bots), "--orbit", "--seconds", str(seconds), "--url", f"ws://127.0.0.1:{port}/game"],
                stdout=log, stderr=subprocess.STDOUT)
        else:
            home = out / "home"  # so a run neither reads nor changes the player's own settings
            app = home / "Library/Application Support/Godot/app_userdata/stellarallegiance"
            app.mkdir(parents=True, exist_ok=True)
            (app / "settings.cfg").write_text(SETTINGS)
            override = ROOT / "client/override.cfg"
            override.write_text("[display]\n\nwindow/size/no_focus=true\n")
            # The Dummy driver plays and mixes every sound, and sends the result nowhere.
            client = subprocess.Popen(
                [*quiet(out), godot(), "--audio-driver", "Dummy", "--path", str(ROOT / "client"), "--resolution", "1920x1080",
                 "--host", f"127.0.0.1:{port}", "--stress-cam", f"--frame-probe={work / 'frames.csv'}",
                 f"--frame-probe-seconds={seconds}", *cfg.get("flags", [])],
                env=os.environ | {"HOME": str(home), "SA_DISPLAY_PREFS": "1", "SA_NO_LAUNCHER_REDIRECT": "1"},
                stdout=log, stderr=subprocess.STDOUT)
        began = time.time()
        first = last = None
        memory = []
        profiler = None
        while client.poll() is None:
            if time.time() - began > seconds + 40:
                print("  the client did not end by itself; stopping it")
                break
            time.sleep(1)
            if cfg.get("profile") and not profiler and time.time() - began > CROWD_AT + 12:
                pid = subprocess.run(["pgrep", "-n", "-f", f"frame-probe={work}"], capture_output=True, text=True).stdout.strip()
                profiler = subprocess.Popen(
                    [cfg["profile"], "collect", "-p", pid, "--duration", "00:00:08", "--profile", "dotnet-sampled-thread-time",
                     "--format", "speedscope", "-o", str(work / "client.nettrace")], stdout=open(work / "profile.log", "w"), stderr=subprocess.STDOUT)
            if time.time() - began > seconds * 0.6 and (now := cpu_and_memory(server.pid)):
                first = first or (time.time(), now[0])
                last = (time.time(), now[0])
                memory.append(now[1])
    finally:
        stop(client)
        stop(server)
        (ROOT / "client/override.cfg").unlink(missing_ok=True)
        shutil.rmtree(core, ignore_errors=True)
    result = dict(scenario=name, step=step, run=n, other_godot=len(others), commit=commit())
    if first and last and last[0] > first[0]:
        result["server_core"] = round((last[1] - first[1]) / (last[0] - first[0]), 2)
        result["server_mb"] = round(memory[-1])
    result |= server_numbers(work / "server.log")
    if (work / "frames.csv").exists():
        result |= client_numbers(work / "frames.csv")
    result["client_errors"] = len(re.findall(r"SCRIPT ERROR|Exception|^ERROR(?!: \d+ resources still in use at exit)", (work / "client.log").read_text(), re.M))
    if "managed=DEBUG" in (work / "client.log").read_text():
        sys.exit("the client ran Debug code: use `stress.py build`")
    (work / "result.json").write_text(json.dumps(result, indent=1))
    return result


def commit():
    return subprocess.run(["git", "-C", str(ROOT), "describe", "--always", "--dirty"], capture_output=True, text=True).stdout.strip()


def part(values, p):
    values = sorted(values)
    return values[min(len(values) - 1, int(len(values) * p))] if values else 0


def server_numbers(path):
    text = path.read_text()
    rows = [dict(re.findall(r"(\w+)=([\d.]+)", line)) for line in text.splitlines() if "[tick-stats]" in line]
    most = max((float(r["ships"]) for r in rows), default=0)
    busy = [r for r in rows if float(r["ships"]) >= most * 0.7 and most] or rows[-3:]
    busy = busy[1:] or busy
    if not busy:
        return {}
    get = lambda key: [float(r[key]) for r in busy]
    aoi = [float(x) for x in re.findall(r"records/s=(\d+)", text)]
    return dict(tick_p99=max(get("p99")), tick_max=max(get("max")), step_p50=statistics.median(get("step_p50")),
                send_p50=statistics.median(get("send_p50")), late=int(sum(get("late"))), ticks=int(sum(get("ticks"))),
                sim_ships=int(most), records=int(max(aoi, default=0)))


def client_numbers(path):
    lines = path.read_text().splitlines()
    names = lines[0].split(",")
    rows = [dict(zip(names, line.split(",", len(names) - 1))) for line in lines[1:]]
    for r in rows:
        for key in names[:-1]:
            r[key] = float(r[key])
    # The crowd arrives when as many ships are built within a second as ever (or by the plain clock, in a run without
    # ships). Later waves of the same size don't count.
    def built(first):
        return sum(r["marks"].count("remoteShip=") for r in rows if first["t"] <= r["t"] < first["t"] + 1)

    builders = [(built(r), r) for r in rows[len(rows) // 5:] if "remoteShip=" in r["marks"]]
    most = max((n for n, _ in builders), default=0)
    arrived, arrival = next(((n, r) for n, r in builders if n > most * 0.7), (0, None))
    start = arrival["t"] if arrived > 4 else CROWD_AT + 6
    steady = [r for r in rows if r["t"] > start + SETTLE][:-2]
    if not steady:
        return dict(frames=0)
    col = lambda key: [r[key] for r in steady]
    length = steady[-1]["t"] - steady[0]["t"]
    pauses = [r["gcms"] for r in steady if r["gcms"] > 0]
    result = dict(
        frames=len(steady), fps=round(len(steady) / length), frame_p50=part(col("ms"), .5), frame_p95=part(col("ms"), .95),
        frame_p99=part(col("ms"), .99), frame_max=max(col("ms")), over33=sum(ms > 33 for ms in col("ms")),
        script_p50=part(col("script"), .5), script_p95=part(col("script"), .95), mid_p50=part(col("mid"), .5),
        draw_p50=part(col("draw"), .5), rest_p50=part(col("rest"), .5), gpu_p50=part(col("gpu"), .5), gpu_p95=part(col("gpu"), .95),
        gc_per_s=round(len(pauses) / length, 2), gc_p50=part(pauses, .5), gc_max=max(pauses, default=0),
        alloc_mb_s=round(sum(col("allockb")) / 1024 / length, 1), draws=int(part(col("draws"), .5)),
        prims_k=int(part(col("prims"), .5) / 1000), nodes=int(part(col("nodes"), .5)), ships=int(part(col("ships"), .5)),
        bolts=int(part(col("bolts"), .95)), blasts=int(max(col("blasts"))),
        sfx_s=round((steady[-1]["sfx"] - steady[0]["sfx"]) / length), cut_s=round((steady[-1]["sfxcut"] - steady[0]["sfxcut"]) / length),
        cutbig_s=round((steady[-1]["sfxcutbig"] - steady[0]["sfxcutbig"]) / length, 1),
        mem_mb=int(steady[-1]["memmb"]), vram_mb=int(steady[-1]["vrammb"]))
    if arrived > 4:
        near = [r["ms"] for r in rows if arrival["t"] - 0.5 < r["t"] < arrival["t"] + 1.5]
        result |= dict(arrival_ships=arrived, arrival_ms=max(near))
    # A long run: how things stood early and late.
    if length > 200:
        fifth = len(steady) // 5
        for key in ("ms", "memmb", "nodes", "vrammb"):
            result[f"{key}_early"] = part([r[key] for r in steady[:fifth]], .5)
            result[f"{key}_late"] = part([r[key] for r in steady[-fifth:]], .5)
    worst = sorted(steady, key=lambda r: -r["ms"])[:5]
    result["worst"] = [f"t={r['t']:.1f} {r['ms']}ms script={r['script']} draw={r['draw']} gc={r['gcms']} {tally(r['marks'])}" for r in worst]
    return result


def tally(marks):
    count, total = collections.Counter(), collections.Counter()
    for mark in marks.split():
        name, _, value = mark.partition("=")
        count[name] += 1
        try:
            total[name] += float(value)
        except ValueError:
            pass
    return " ".join(f"{k}x{count[k]}={v:.0f}" for k, v in total.most_common(4))


CLIENT = ["fps", "frame_p50", "frame_p95", "frame_p99", "frame_max", "script_p50", "script_p95", "mid_p50", "draw_p50", "gpu_p50",
          "gc_per_s", "gc_p50", "alloc_mb_s", "draws", "nodes", "ships", "bolts", "blasts", "sfx_s", "cut_s", "cutbig_s", "arrival_ms",
          "tick_p99", "vram_mb"]
SERVERS = ["sim_ships", "step_p50", "send_p50", "tick_p99", "tick_max", "late", "server_core", "server_mb", "records"]


def report(out):
    groups = collections.defaultdict(list)
    for path in out.glob("S*-*/*/result.json"):
        r = json.loads(path.read_text())
        groups[(r["scenario"], r["step"])].append(r)
    order = sorted(groups, key=lambda k: (int(k[0][1:]), int(re.match(r"\d+", k[1])[0]), k[1]))
    for title, keys, wanted in (("Client", CLIENT, True), ("Server", SERVERS, False)):
        print(f"\n{title} (median of the runs)\n| step | runs | " + " | ".join(keys) + " |\n|" + " --- |" * (len(keys) + 2))
        for key in order:
            rows = groups[key]
            if ("fps" in rows[0]) != wanted:
                continue
            cell = lambda k: (lambda v: f"{statistics.median(v):g}" if v else "")([r[k] for r in rows if k in r])
            print(f"| {key[0]}:{key[1]} | {len(rows)} | " + " | ".join(cell(k) for k in keys) + " |")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("command", choices=["build", "list", "run", "report"])
    ap.add_argument("steps", nargs="*")
    ap.add_argument("--out", type=Path, default=ROOT / "build/stress")
    ap.add_argument("--repeat", type=int, default=1)
    ap.add_argument("--seconds", type=int, default=40)
    ap.add_argument("--map", choices=["plain", "heavy"])
    ap.add_argument("--flag", action="append", default=[], help="extra client flag, e.g. --flag=--render-stats")
    ap.add_argument("--profile", metavar="DOTNET_TRACE", help="path of dotnet-trace: record 8 s of the client's C# (skews the timing)")
    a = ap.parse_args()
    a.out = a.out.resolve()
    a.out.mkdir(parents=True, exist_ok=True)
    if a.command == "build":
        build()
    elif a.command == "list":
        for name, (what, steps) in SCENARIOS.items():
            print(f"{name:4} {what}: {', '.join(steps)}")
    elif a.command == "report":
        report(a.out)
    else:
        todo = []
        for wanted in a.steps:
            name, _, step = wanted.partition(":")
            steps = SCENARIOS[name][1]
            todo += [(name, s, steps[s]) for s in ([step] if step else steps)]
        for _ in range(a.repeat):
            for name, step, cfg in todo:
                if a.map:
                    cfg = cfg | {"map": a.map}
                cfg = cfg | {"flags": cfg.get("flags", []) + a.flag, "profile": a.profile}
                r = run(name, step, cfg, a.out, a.seconds)
                keys = CLIENT if "fps" in r else SERVERS
                print(f"{name}:{step} #{r['run']} " + " ".join(f"{k}={r[k]}" for k in keys if k in r)
                      + (f" ERRORS={r['client_errors']}" if r["client_errors"] else "")
                      + (f" OTHER_GODOT={r['other_godot']}" if r["other_godot"] else ""), flush=True)
                for line in r.get("worst", [])[:2]:
                    print("    " + line, flush=True)


if __name__ == "__main__":
    main()
