---
name: stress-test
description: Load-test the real server and Godot client with reproducible scenarios (crowds of ships, gunfire, explosions, stations, dying stations, missiles and mines, the command map, dust and rocks, bot swarms, drones, a soak) and keep the ranked catalog of performance problems. Use when asked to stress test, benchmark or profile the game, when fps drops, stutters or cut-off sounds are reported, or to compare performance before and after a change to rendering, effects, audio, HUD, netcode or the sim tick.
---

# Stress test

`stress.py` starts a Release server and one client (or a bot swarm), puts a scripted crowd in front of the camera,
measures, and prints one line per run. What has been found so far is in [catalog.md](catalog.md): read it first, and
update it after every session.

```sh
S=.claude/skills/stress-test/stress.py
python3 $S build                        # after every code change
python3 $S list                         # scenarios S0-S14 and their steps
python3 $S run S2:100 --repeat 3        # one step, three times (about 45 s each)
python3 $S run S1 S3                    # all steps of two scenarios
python3 $S report                       # everything under --out as tables, medians
```

Results go to `build/stress/<scenario>-<step>/<run>/` (ignored by git): `frames.csv` has every frame, `frames.png`
shows what was on screen at the end, `result.json` has the numbers, plus both logs.

## Rules

- **Always silent, always with sound.** The runner uses `--audio-driver Dummy`: sounds load, play and are mixed as
  usual, and nothing reaches the speakers. Never silence a run by skipping sounds; that hides their cost.
- **One timing run at a time**, no builds or other heavy work meanwhile, and no other Godot running (the runner prints
  `OTHER_GODOT` when there is one). Use a background command for more than one or two steps.
- **Look at `frames.png`** before believing a number: a client that never spawned is very fast.
- **Compare medians of three runs** on the same machine. One run is a hint.
- Stop only what the runner started. It picks a free port and ends its own processes.
- Never use `--write-movie` for timing: it fakes the clock.

## Set up a fresh worktree

The client needs the import cache, which git does not have. Cloning it takes seconds on macOS:

```sh
cp -cR <main checkout>/client/.godot client/.godot
(cd <main checkout>/client && find . -name '*.import' -not -path './.godot/*' | cpio -pdm <worktree>/client)
```

## How it works

- **Server `--stress "<settings>"`** (`server/Sim/StressPlan.cs`, `Simulation.Stress.cs`): `ships=N`, `move=1`, `fire=1`,
  `ordnance=1`, `kill=K@T` (K ships blow up together every T seconds), `bases=N`, `basekill=K@T`, `at=S` (seconds until
  it all appears), `spacing=U`. The ships are scripted, never run dry and only die when told to, so the load holds.
- **Server `--tick-stats`**: `[tick-stats]` every five seconds, with the time for the step, for sending, and late ticks.
- **Client `--stress-cam`** (`StressCam.cs`): looks at the middle of the crowd, no frame limit. `--stress-map` opens
  the command map as well.
- **Client `--frame-probe=<csv>`** (`FrameProbe.cs`), ended by `--frame-probe-seconds=<n>`.
- The runner copies the content for endless credits, more drones or faster guns. Stock YAML is never touched.
- The client runs with its own HOME under `--out`, so the player's settings are neither read nor changed.

New scenario: one entry in `SCENARIOS`. New kind of load: one setting in `StressPlan` and a few lines in
`Simulation.Stress.cs`.

## Reading the numbers

| Column | Meaning |
| --- | --- |
| `frame_p50/p95/p99/max` | whole frame, ms. A fast scene stops near the display's refresh time (8.3 ms at 120 Hz) |
| `script` | all `_Process` calls |
| `mid` | tweens, deferred calls, freeing nodes, HUD drawing |
| `draw` | building and submitting the frame; also contains waiting for the GPU or the display |
| `gpu` | GPU time |
| `gc_per_s`, `gc_p50` | garbage-collection pauses per second and their length |
| `sfx_s`, `cut_s`, `cutbig_s` | world sounds started, sounds cut off by a newer one, and explosions or launches among those |
| `arrival_ms` | the worst frame while the crowd appears |
| `tick_p99`, `late` | server: slowest 1% of ticks, and ticks over 33 ms |

`script` + `mid` + `draw` near the frame time with a low `gpu`: the main thread is the limit. `gpu` near the frame
time: the graphics card is.

## Budgets

For 100 ships in one sector; 200 may slow down but not break. (Assumed, not yet confirmed by the user.)

| Measure | Pass | Fail |
| --- | --- | --- |
| Client frame, p95 | 16.7 ms or less | over 20 ms |
| Client worst frame after warm-up | 33 ms or less | over 50 ms |
| Garbage-collection pause | 5 ms or less | over 10 ms |
| Server tick, p99 | 16 ms or less | any over 33 ms |
| Explosions and missile launches cut off | none | any |
| Memory in the soak, after 5 min | under 5% growth | steady climb |

## Finding the cause

1. `frames.csv`, slowest frames: which part is long, and what do the marks say (`GC`, `net`, `remoteShip`, `effect`)?
2. Switch the suspect off in the code (an early `return` behind an environment variable, removed afterwards) and run the
   same step again. The difference is the most that a fix can win. This settled more than any profiler.
3. For hints: `--flag=--render-stats` prints `[perf-buckets]`, and `--profile <path of dotnet-trace>` records the C# side.
   Read "Traps in the measuring" in the catalog first.
4. Change one thing, run the same step three times before and after, and put both numbers in the catalog.
