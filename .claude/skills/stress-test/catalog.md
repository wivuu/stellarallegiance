# Performance catalog

What to optimize, best first: the size of the win, then how likely a fix is to work. Update it after every session:
new measurements, a changed rank, or a move to **Done** with the numbers before and after.

Measured 2026-12-31 on a MacBook with an M2 Pro, 1920x1080, Release build, default graphics settings.
"Win" is what a frame lost when the suspect was switched off in the code and the same step run again, so it is the most
a fix can bring. Those are single runs; the baseline below is the median of three.

## To optimize

| # | What | Most it can win | Chance | Idea |
| --- | --- | --- | --- | --- |
| 1 | **Explosions**, five nodes each, about 230 at a time | up to 0.9 of 11.5 ms and 1.5 ms of GPU time (S13:100), without their lights | medium | one MultiMesh per layer for all blasts, as `BoltField` does; smoke then needs sorting |
| 2 | **HUD** | 0.9 of 11.5 ms (S13:100) | low | spread over about eight parts that redraw every frame, none of which stood out when hidden in turn; redraw them only when what they show changes |
| 3 | **Garbage that is left**: missiles being built, `MeshRaycaster` (a Dictionary per hit), `HullDamage.Upload` | pauses are 2 ms now | low | reuse missile views |
| 4 | **Snapshot traffic** grows with the crowd: 130 KB/s per player at 100 ships, 285 at 200, 400 at 300 | bandwidth | medium | only matters above 200 ships in one place |

In S13:100 the GPU now needs nearly as long as the main thread, so from here a win in the scripts alone shows less.

## Baseline

Median of three runs on 2026-12-31: at the start, after round 1, after round 2 and after round 3 on a quiet machine. The
milliseconds are from the last round a step was run in; round 3 repeated only the five heaviest. The screen shows 120
frames a second, so no step can be faster. Compare with `stress.py run <step> --repeat 3 --seconds 32`.

| Step | fps at the start | round 1 | round 2 | round 3 | Frame p50 / p95 / worst, ms | Script / mid / draw / GPU, ms | Arrival freeze, ms: start | round 1 | now |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| S1:100 ships flying | 62 | 110 | 120 | – | 8.4 / 9.3 / 10 | 1.3 / 1.0 / 6.2 / 5.7 | 115 | 36 | 17 |
| S1:200 | 42 | 86 | 115 | 120 | 8.2 / 9.4 / 10 | 1.3 / 1.2 / 5.5 / 5.7 | 212 | 32 | 18 |
| S2:100 gunfire | 62 | 81 | 113 | 118 | 8.4 / 9.6 / 13 | 1.5 / 1.7 / 4.8 / 5.1 | 121 | 33 | 14 |
| S3:50 exploding together | 116 | 119 | 120 | – | 8.4 / 9.3 / 17 (was 93, then 35) | 0.2 / 0.9 / 7.2 / 5.4 | 72 | 24 | 12 |
| S7:100 missiles and mines | 72 | 95 | 120 | – | 8.3 / 9.5 / 11 | 1.0 / 1.2 / 5.8 / 5.6 | 122 | 34 | 16 |
| S10:100 gunfire, dust and rocks | 38 | 74 | 106 | 119 | 8.3 / 9.5 / 13 | 1.4 / 1.3 / 5.3 / 6.9 | 119 | 36 | 14 |
| S13:50 everything | 52 | 82 | 118 | 119 | 8.3 / 9.3 / 20 | 1.1 / 1.7 / 5.3 / 7.7 | 89 | 44 | 25 |
| S13:100 | 19 | 39 | 71 | 96 | 10.3 / 12.5 / 23 | 2.3 / 3.6 / 4.0 / 9.3 | 140 | 51 | 27 |

Not repeated since: S5:6 stations dying 88 fps, S13:200 7 fps, S2:100x3 (guns three times as fast) 23 fps, and the
10-minute soak (S14): no errors, memory 568 to 571 MB, video memory 2118 to 2150 MB, server 100 MB, the typical frame from
21.0 to 22.7 ms.

## Done

All on 2026-12-31. The numbers are one run each, one change after the other.

- **Engine glow** (`EngineGlow`, `EngineFlame`). The smoke emitter is hidden unless there is smoke; all flames of a ship are
  one mesh, and all ships share one material. S1:200 23.5 to 11.4 ms, S10:100 26.0 to 16.3, S13:100 52.1 to 36.2.
- **Bolts** (`BoltField`). No node per shot: one MultiMesh per look, moved in one loop. S10:100 16.3 to 13.3 ms, S13:100
  36.2 to 30.5.
- **Ships that arrive together** are built nearest first within a time budget per frame (`FrameApplier.InsertWaiting`); **ships
  that die together** are hidden at once and freed three per frame (`ShipRenderer.Discard`). Freezes: see the table.
- **Engine sounds** play for the 16 nearest engines that can be heard, and **engine lights** go out where their wash cannot be
  seen (`EngineGlow.ChooseNearest`). With the two above, S13:100 30.5 to 25.7 ms.
- **Explosions** stop updating layers that have burnt out, and stand still unless they drift: about 1.7 ms in S13:100.
- **The first ship of each kind** took 10-38 ms: `EngineFlame` built its mesh from engine shapes, and reading one
  (`GetMeshArrays`, `SurfaceGetArrays`) waits for the GPU. One cone and one quad are read at startup now: 1-3 ms.
- **Lights of the ships' blinking beacons** (`BaseBeacon`) are hidden while dark, three quarters of the time, and beyond
  150 times their reach. Every moving light is matched against every mesh around it: without these lights the part between
  scripts and drawing fell from 7.2 to 4.9 ms in S13:100.
- **Missile smoke** is one pool for all missiles (`MissileSmoke`), and trails now outlive their missile: about 2 ms in S13:100.
- **Explosion lights**: only the 24 that look biggest have one. Not timed alone.
- **Garbage** (`GcPacer`): collected 1 MB at a time, pauses 13.6 to 2.6 ms in S13:100, 0.6% of the time in all. And there
  is less of it: objects waiting for a finalizer 80,000 to 26,000 in 8 s. The worst were a node looked up by name for every
  ship row, a new node per muzzle flash and walks through a model's nodes. That halved how often the runtime stopped.
- **What a bolt hits** (`TargetGrid`). Every bolt was compared with every ship, missile, probe and gate; now only with those
  near it. 2.2 to 0.25 ms in S13:100, and the same hits on 800,000 bolts. It was not on this list: `--render-stats` prints
  the script time by part (`[perf-buckets]`), look there first.
- **Ships' trails** (`TrailField`) are drawn in one go, and the shader turns them to the camera: 0.6 to 0.05 ms of script,
  about 1 ms of the frame in S13:100.
- **Explosions' age** comes from one clock (`ExplosionLayers.Tick`) instead of a call per layer and frame: about 0.1 ms.
- **Explosions and launches cut off by other sounds** (2026-12-31, `SfxManager.PlayAt`). Guns and what they hit fade twice
  as fast, are not played beyond 700 units and have their own 16 players; everything else has 32. Two sounds of a kind
  within 80 ms play as one, the louder. Cut off within their first second, per second: S13:100 99 to 22, S13:50 45 to 12,
  S7:100 23 to 5. No change in frame time. Still over budget in the largest fights; the range and the curve have not been
  judged by ear yet. Before that, importance alone (guns give way first) did not help: blasts cut off each other, and
  guns went silent.

## Checked and fine

- 24 stations in one sector (120 fps), the command map over a crowd (as fast as without it), dust and planets.
- Drawing explosions. The freezes in S3 come from building and clearing ships.
- Hit effects, muzzle flashes and starting one-shot sounds: about 1 ms or less in the biggest fight.
- The server: 300 bots in a knot or 240 drones without a late tick, p99 below 9 ms.

## Traps in the measuring

- `dotnet-trace` charges time spent inside the engine to whichever C# function ran last. Use it for hints, and switch
  things off to be sure.
- Look at what else runs before a session (`ps -Ao pcpu,comm -r`): a browser that animates something on the GPU cost up to 5 ms
  a frame, and S13:50 fell from 118 to 65 fps. When in doubt, build the old commit in a second worktree and alternate the two.
- `arrival_ms` is the worst frame around the arrival, and that can be a GPU stall just before it.
- `[perf-buckets] other` and the HUD's `proc_ms` disagree with the Frame Probe. Trust the probe.
- The Frame Probe itself cost 3 ms a frame and most of the garbage in a big fight until 2026-12-31 (naming every new
  effect). It no longer does that in timed runs.
- A crowd that arrives is not complete at once, and the server updates distant ships seldom: a ship that misses its turn must
  wait in a queue, not for its next record. Compare the ship count over time with an older run before believing a win.
- A choice made every N frames shows only in p95. Look at the script time of single frames too.
