# Performance catalog

What to optimize, best first: the size of the win, then how likely a fix is to work. Update it after every session:
new measurements, a changed rank, or a move to **Done** with the numbers before and after.

Measured 2026-12-31 on a MacBook with an M2 Pro, 1920x1080, Release build, default graphics settings.
"Win" is what a frame lost when the suspect was switched off in the code and the same step run again, so it is the most
a fix can bring. Those are single runs; the baseline below is the median of three.

## To optimize

| # | What | Most it can win | Chance | Idea |
| --- | --- | --- | --- | --- |
| 1 | **Missile exhaust.** Every missile carries a whole `EngineGlow`: a smoke emitter that always runs, a flame, a light | 5.2 of 24.0 ms (S13:100) | medium | smoke of all missiles in one emitter or one MultiMesh of motes, as `AlephWake` does |
| 2 | **Explosions**, five layers and a light each, about 270 at a time | 3.9 of 24.0 ms (S13:100), 1.6 of it the lights | medium | run `age` and the drift in the shader; no light beyond a distance |
| 3 | **Garbage-collection pauses** of 11-25 ms, one every 3 to 10 s. They are the worst frames now (35-48 ms) | a stutter each | medium | about 65,000 objects wait for a finalizer each time: find who makes them |
| 4 | **HUD** | 0.9 ms (S1:200) to 2.9 ms (S10:100), measured before the work below | medium | not split yet |
| 5 | **Trails** rebuilt every frame (`TeamTrail.Rebuild`) | 1.9 ms (S1:200), measured before the work below | medium | rebuild far ones less often, or turn the ribbon in the shader |
| 6 | **Snapshot traffic** grows with the crowd: 130 KB/s per player at 100 ships, 285 at 200, 400 at 300 | bandwidth | medium | only matters above 200 ships in one place |

Not explained: with everything on in S13:100, 10.5 ms fall between the scripts and drawing. Missiles and explosions are
about 2.6 ms of that each.

## Baseline

Median of three runs, after the work of 2026-12-31. Compare with `stress.py run <step> --repeat 3 --seconds 36`.

| Step | fps, was | fps | Frame p50 / p95 / worst, ms | Script / mid / draw / GPU, ms | Arrival freeze, ms, was | now |
| --- | --- | --- | --- | --- | --- | --- |
| S1:100 ships flying | 62 | 110 | 9.1 / 10.0 / 29 | 1.8 / 1.2 / 5.8 / 5.5 | 115 | 36 |
| S1:200 | 42 | 86 | 11.4 / 12.9 / 38 | 2.4 / 1.7 / 7.1 / 6.1 | 212 | 32 |
| S2:100 gunfire | 62 | 81 | 11.9 / 14.3 / 36 | 3.2 / 3.9 / 4.1 / 5.6 | 121 | 33 |
| S3:50 exploding together | 116 | 119 | 8.4 / 9.3 / 35 (was 93) | 0.3 / 0.9 / 7.1 / 5.2 | 72 | 24 |
| S7:100 missiles and mines | 72 | 95 | 10.1 / 13.0 / 36 | 1.4 / 1.5 / 6.5 / 6.0 | 122 | 34 |
| S10:100 gunfire, dust and rocks | 38 | 74 | 13.3 / 15.9 / 38 | 4.0 / 1.7 / 6.9 / 7.3 | 119 | 36 |
| S13:50 everything | 52 | 82 | 11.3 / 14.1 / 39 | 2.5 / 3.6 / 5.3 / 8.4 | 89 | 44 |
| S13:100 | 19 | 39 | 25.5 / 29.5 / 48 | 7.2 / 10.5 / 6.6 / 10.8 | 140 | 51 |

Not repeated since: S5:6 stations dying 88 fps, S13:200 7 fps, S2:100x3 (guns three times as fast) 23 fps, and the
10-minute soak (S14): no errors, memory 568 to 571 MB, video memory 2118 to 2150 MB, server 100 MB, the typical frame from
21.0 to 22.7 ms.

## Done

All on 2026-12-31. The first numbers are one run each, one change after the other.

- **Engine glow** (`EngineGlow`, `EngineFlame`). The smoke emitter is hidden unless there is smoke; all flames of a ship are
  one mesh, and all ships share one material. S1:200 23.5 to 11.4 ms, S10:100 26.0 to 16.3, S13:100 52.1 to 36.2.
- **Bolts** (`BoltField`). No node per shot: one MultiMesh per look, moved in one loop. S10:100 16.3 to 13.3 ms, S13:100
  36.2 to 30.5.
- **Ships that arrive together** are built nearest first within a time budget per frame (`FrameApplier.InsertWaiting`); **ships
  that die together** are hidden at once and freed three per frame (`ShipRenderer.Discard`). Freezes: see the table.
- **Engine sounds** play for the 16 nearest engines that can be heard, and **engine lights** go out where their wash cannot be
  seen (`EngineGlow.ChooseNearest`). With the two above, S13:100 30.5 to 25.7 ms.
- **Explosions** stop updating layers that have burnt out, and stand still unless they drift: about 1.7 ms in S13:100.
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
- `[perf-buckets] other` and the HUD's `proc_ms` disagree with the Frame Probe. Trust the probe.
- The Frame Probe itself cost 3 ms a frame and most of the garbage in a big fight until 2026-12-31 (naming every new
  effect). It no longer does that in timed runs.
- A crowd that arrives is not complete at once, and the server updates distant ships seldom: a ship that misses its turn must
  wait in a queue, not for its next record. Compare the ship count over time with an older run before believing a win.
- A choice made every N frames shows only in p95. Look at the script time of single frames too.
