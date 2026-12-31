# simbot

Headless bot swarm for load-testing the sim server. Each bot connects over WebSocket and does
Hello -> ready-up -> Spawn (always a Scout), then sends 30 Hz input frames **every**
tick — deliberately worst-case ingest, since real clients only send on change.

```bash
dotnet run --project tools/simbot -- --bots 50 --url ws://localhost:8090/game --seconds 60 [--orbit]
```

`--orbit` keeps the swarm packed into one sector (tiny thrust + steady turn) for sustained
worst-case AOI overlap; without it the bots thrust flat out and disperse, so load decays as the
fight spreads. Run the server with `--autostart` so the match goes live as the bots ready up.
Every ship costs credits: with the stock content only the first 16 or so bots can fly, and the rest
sit in the hangar without a word. The `stress-test` skill runs the bots with endless credits
(`stress.py run S11`).

Output is a console report covering both directions of the pipe: received snapshot bytes/rate and
the freshest server tick seen.

Frames come from the shared wire definitions (`shared/Net/Messages.cs`, generated codecs), so a
wire change is a rebuild here, never a hand edit.
