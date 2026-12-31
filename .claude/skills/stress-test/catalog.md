# Performance catalog

What to optimize, best first: the size of the win, then how likely a fix is to work. Update it after every session:
new measurements, a changed rank, or a move to **Done** with the numbers before and after.

Measured 2026-12-31 on a MacBook with an M2 Pro, 1920x1080, Release build, default graphics settings.
"Win" is what a frame lost when the suspect was switched off in the code and the same step run again, so it is the most
a fix can bring. Those are single runs; the baseline below is the median of three.

## To optimize

| # | What | Most it can win | Chance | Idea |
| --- | --- | --- | --- | --- |
| 1 | **Idle smoke emitters.** Every ship carries a `GpuParticles3D` that costs time even when it never emits (`EngineGlow.BuildSmoke`) | 5.6 of 23.8 ms (S1:200) | high | hide it until the ship boosts and until the last smoke is gone; do not only set `Emitting` |
| 2 | **Every bolt is a node with a mesh node**, with its own `_Process` (`ProjectileView`, `BoltRenderer.AddBolt`) | 11.9 of 51.8 ms (S13:100), 8 of 25 ms (S10:100) | high | one MultiMesh per bolt look, moved in one loop or in the shader; no node per shot |
| 3 | **Ships that appear together are built in one frame** (`ShipRenderer.InsertShip`), about 1 ms each | freezes: 46 ms (25 ships), 115 ms (100), 212 ms (200) | high | a few per frame, nearest first, as the sector entrance does; or keep hulls for reuse |
| 4 | **Flame shapes**, three meshes per nozzle, each with its own material, so nothing is batched | 3.7 of 23.8 ms (S1:200) | high | one mesh per ship or a MultiMesh; one shared shader material |
| 5 | **Flame materials** rewritten every frame, nine properties per nozzle (`EngineGlow.ApplyVisual`) | 3.0 of 23.8 ms (S1:200) | high | instance shader parameters; comes with 4 |
| 6 | **Ships that die together are cleared in one frame** | freezes of 42-79 ms (50 at once, S3:100) | high | free a few per frame |
| 7 | **Engine sound loops** play on every ship, two each, also when silent (`EngineGlow.BuildAudio`) | 4.2 of 51.8 ms (S13:100), 50 ms of the arrival freeze (S1:200) | high | create and play them only for the nearest ships that can be heard |
| 8 | **Engine lights**, one per ship | 2.4 of 23.8 ms (S1:200) | medium | off beyond a distance, where the wash cannot be seen |
| 9 | **HUD** | 0.9 ms (S1:200) to 2.9 ms (S10:100) | medium | not split yet |
| 10 | **Trails** rebuilt every frame (`TeamTrail.Rebuild`) | 1.9 ms (S1:200) | medium | rebuild far ones less often |
| 11 | **Garbage-collection pauses** of 11-24 ms, one every 3 to 15 s | a stutter each | medium | fewer nodes per shot (2) first, then measure again |
| 12 | **Snapshot traffic** grows with the crowd: 130 KB/s per player at 100 ships, 285 at 200, 400 at 300 | bandwidth | medium | only matters above 200 ships in one place |

Not explained yet: in S13:100, about 20 of the 52 ms fall between the scripts and drawing even without bolts. In the
simpler fight (S10:100) bolts and glow account for that phase, so do 1 to 5 first and measure again.

## Baseline

Median of three runs, before any optimization. Compare with `stress.py run <step> --repeat 3 --seconds 36`.

| Step | fps | Frame p50 / p95 / worst, ms | Script / mid / draw / GPU, ms | Arrival freeze, ms |
| --- | --- | --- | --- | --- |
| S1:100 ships flying | 62 | 16.1 / 18.1 / 29 | 2.6 / 1.6 / 11.4 / 6.9 | 115 |
| S1:200 | 42 | 23.5 / 26.3 / 48 | 4.2 / 2.2 / 16.3 / 7.0 | 212 |
| S2:100 gunfire | 62 | 15.9 / 19.1 / 43 | 4.5 / 5.7 / 4.3 / 6.4 | 121 |
| S3:50 exploding together | 116 | 8.4 / 9.4 / 93 | 0.3 / 0.9 / 7.2 / 5.3 | 72 |
| S5:6 stations dying | 88 | 11.1 / 13.7 / 33 | 0.4 / 0.8 / 9.8 / 11.0 | |
| S7:100 missiles and mines | 72 | 13.5 / 17.4 / 43 | 2.2 / 1.9 / 7.3 / 5.8 | 122 |
| S10:100 gunfire, dust and rocks | 38 | 26.0 / 30.6 / 52 | 6.4 / 11.9 / 6.2 / 7.3 | 119 |
| S13:50 everything | 52 | 18.8 / 23.0 / 55 | 4.2 / 8.3 / 5.5 / 8.2 | 89 |
| S13:100 | 19 | 52.1 / 64.1 / 87 | 13.2 / 24.7 / 10.0 / 10.8 | 140 |

One run each: S13:200 7 fps, S2:100x3 (guns three times as fast) 23 fps.
Soak (S14, 10 minutes, one run): no errors, memory 568 to 571 MB, video memory 2118 to 2150 MB, server 100 MB. The
typical frame went from 21.0 to 22.7 ms; look again in a longer run.

## Done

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
