# Releasing

A release is a git tag. Pushing `vX.Y.Z` runs `.github/workflows/release.yml`, which publishes — per
desktop OS — a **Velopack package** (Game Launcher + Godot client): an installer, a self-updating
portable zip, and the update feed installed clients read. It packages the game **server** the same way,
per Linux arch, as a single self-updating `.AppImage`; the GHCR image is *assembled* from that AppImage
rather than built from source. Installed clients and listed game servers then update **themselves** — see
"How game servers update" below for the server's half (`docs/adr/0005`).

```
prepare ──┬─► import ─► package (linux | macos | windows) ──┬─► upload (one per channel) ──┬─► publish
          └─► package-server (x64 | arm64) ─────────────────┤                              │
                                                            └─► server-image ──────────────┘
```

## Cutting a release

1. *(optional)* Create the GitHub release for the tag as a **draft** with a hand-written changelog. Its
   body becomes the launcher's **Release notes**; without it, GitHub's generated notes are used.
2. `git tag v0.0.13 && git push origin v0.0.13`
3. Wait for `publish`. Nothing is visible before it: the release stays a draft while the OS jobs run.

**Pre-releases:** a tag containing `-` (e.g. `v0.1.0-rc.1`) is published as a pre-release, does not move
the `:latest` image tag, and is offered only to players who set the launcher to the **Beta** channel.
Use **dotted** labels (`-rc.1`, not `-rc1`): SemVer compares `rc10` < `rc2` as text.

**Never reuse a version.** Velopack refuses to pack a version that is not greater than the newest one in
its output folder, and clients never "update" to the same version.

## What ends up on the release

| Asset | For |
|---|---|
| `StellarAllegiance-win-Setup.exe` | Windows install (per-user, no admin prompt, shortcuts, uninstall entry) |
| `StellarAllegiance-osx-Portable.zip` | **macOS install** — unzip, drag into Applications |
| `StellarAllegiance-osx-Setup.pkg` | macOS alternative. *Install for all users* (the Installer's default) writes the app **root-owned** into `/Applications`, so every later update asks for an admin password; *Install for me only* goes to `~/Applications` and avoids that. The zip sidesteps the choice — prefer it |
| `StellarAllegiance.AppImage` | Linux (replaces itself when it updates — keep it somewhere writable) |
| `StellarAllegiance-win-Portable.zip` | Windows without installing |
| `*-full.nupkg`, `*-delta.nupkg` | What updates download. Deltas are tiny (0.0.11→0.0.12: macOS 343 MiB → 9 MiB, Windows 282 MiB → 0.8 MiB) |
| `releases.<win\|osx\|linux>.json`, `RELEASES` | The update feed (`assets.<channel>.json` is a build-side manifest: it tells `vpk upload` what to send and is not uploaded itself) |
| `StellarAllegianceServer-server-linux-<x64\|arm64>.AppImage` | The game server install for that arch — the same file the GHCR image is assembled from; replaces itself in place when the server updates |
| `StellarAllegianceServer-<ver>-server-linux-<x64\|arm64>-full.nupkg`, `…-delta.nupkg` | What a server's own auto-update downloads |
| `releases.server-linux-<x64\|arm64>.json` | The server's update feed, one per arch — never merged with the desktop `win`/`osx`/`linux` channels above |

The file names are stable, so `https://github.com/wivuu/stellarallegiance/releases/latest/download/<name>`
is a permanent download link (server assets included).

## How clients update

The launcher reads the 10 newest releases through the GitHub API (one unauthenticated call per check —
60/hour/IP, failures are silent and never block PLAY), chains up to 10 deltas, verifies checksums, and
falls back to the full package if any delta is missing or fails. A fresh macOS/Linux install has no cached
base package, so its **first** update is a full download; Windows' `Setup.exe` seeds the cache.

Things that would quietly break updating — the workflow asserts all but the last:

- **`zstd` must be installed** on the macOS/Linux build machine. Without it `vpk` silently writes *bsdiff*
  deltas, which the 1.2.0 updater rejects → every update becomes a full download.
- **No single file ≥ 1 GiB** in a package (delta generation hard-fails). On Linux the package *is* one
  file — the whole AppImage — so that limit applies to the full image there.
- **`vpk` and the `Velopack` NuGet must be the same version** (root `dotnet-tools.json` ↔
  `launcher/Core/StellarLauncher.Core.csproj`).
- A launcher that cannot update itself strands every player on that version **forever**. A release does **not** test
  this: run `scripts/launcher-e2e.ps1` before tagging if the launcher, packaging or Velopack changed.

One thing would quietly break **playing**, and `package-clients.ps1` owns both halves of it on every real
export:

- **It writes the collision sidecars** (`tools/collision-sidecars`, right before the Godot export): one
  `<name>.glb.simmodel` beside every base / ship / asteroid GLB, shipped by the presets'
  `include_filter="*.simmodel"`. A package holds **no raw `.glb`** — Godot exports an imported GLB as its
  imported scene only — so these ~270 KiB are the client's collision data. They are generated, gitignored
  and rebuilt from the GLBs each time, so they cannot go stale.
- **It proves the staged game can use them** (step 3b, `scripts/verify-game-assets.ps1`): the staged,
  re-signed game is run with `--headless --verify-assets` and must report that every base, ship and
  asteroid model both renders *and* collides (`ASSET_VERIFY: OK 31/31 … 31 from collision sidecars`). A
  build that fails is not packed. It runs the artifact on purpose — from source every raw `.glb` is on
  disk and the check can only pass.

v0.0.13 and v0.0.14 shipped with neither: the client predicted a sphere where the server had a station,
the ship rubber-banded near every base, and it read as server lag. See GLOSSARY → *Collision Sidecar* /
*Collision Model Fault* / *Asset Verification*. Exporting from the Godot editor UI skips both steps —
the game says so at the server browser (a red alert), but do not ship such a build.

## How game servers update

A listed game server never polls GitHub itself. The **public lobby** is the one watcher of the release
feed (`docs/adr/0005`, `public-lobby/README.md` → "Release Adverts") and tells every server it's connected
to — over `/servers/ws` — the moment a release is confirmed, or the moment the server (re)connects. A
server treats that as a doorbell, not an install order: it still asks its own Velopack feed what to
install and whether it's really newer, and only ever while **empty**. No update work — download or apply
— starts while a single player is connected, and the swap only happens once the server has gone empty for
an idle window (`SIM_UPDATE_IDLE_SECONDS`, default 60 s) — see `docs/DEPLOY.md` for the full knob table.
Deltas work the same way as the desktop client's (chained, checksum-verified, falling back to the full
package); a freshly pulled container has no cached base package, so its first update is a full download.

**Deploying the lobby after publishing is what flips every listed server at once.** `aspire do
deploy-lobby` stamps `LOBBY_RELEASE_VERSION` from the latest **stable** git tag reachable from HEAD
(pre-release tags excluded), and that baked version reaches every listed server the instant the lobby is
back up — which is exactly when they all reconnect. Skip the lobby deploy and servers still update: the
lobby's own `ReleaseWatcher` polls the server feed every `LOBBY_RELEASE_POLL_SECONDS` (default 300 s) and
pushes the confirmed version the moment it notices, so the fleet catches up on its own within about 5
minutes.

A server that cannot update itself stays on that version until its operator steps in, and a release does
**not** test this: run `scripts/server-update-e2e.ps1` before tagging if the server's startup, update path or
packaging changed. It covers both ways a packaged server restarts: inside the release image
(exit `85`, the entrypoint relaunches) and hand-run (the bare AppImage over FUSE, which relaunches itself).

**Rehearsals:** the lobby only ever advertises **stable** releases. A server follows pre-releases only
when told to directly — `SIM_UPDATE_PRERELEASE=1` on that server makes every (re)connect count as a
doorbell regardless of what the lobby says, and switches its own check to the GitHub API (not the
quota-free CDN feed) so it actually sees `-ci.N` tags. Combine with the rehearsal tags below.

## Locally

```sh
scripts/launcher-e2e.ps1                                  # prove install → update → play on this machine
scripts/launcher-e2e.ps1 -Versions 0.0.13-ci.1, 0.0.13-ci.2, 0.0.13   # …with a release candidate's numbering
scripts/package-clients.ps1 -Version 0.0.13                # this OS's real package → build/releases/<channel>
scripts/package-clients.ps1 -Version 0.0.13 -FakeGame       # …with the stub game (seconds instead of minutes)
scripts/package-server.ps1 -Version 0.0.13                  # native sim-server package (any Docker host) → build/releases/server-linux-<arch>
scripts/server-update-e2e.ps1                                # prove a packaged server drains, applies a delta and restarts itself, in a real container
```

Host-OS only: macOS packages need `codesign`/`pkgbuild`, and the launcher is NativeAOT on Windows + macOS
(no cross-OS AOT). Before touching `launcher/`, the package script or the Velopack version, run the
**Package dry-run** workflow by hand — it runs the e2e on all three OSes, publishes nothing, and is the only
way Windows gets verified without a Windows machine. No pull request or release runs it for you.

The real game is packaged once, by the release itself. Nothing becomes public if that fails (see "If a release run
fails"), so there is no need to package it beforehand. To try a change to its packaging from a branch, push a
rehearsal tag.

**The model import is shared.** Godot's import compresses every texture and takes far longer than the rest
of packaging, so `package-clients.yml` runs it once on Linux and the three OS jobs unpack the result. A job
fails if Godot imports a model or texture again, because that would quietly bring the old build times back.

The result is kept for 90 days as the artifact `imported-assets-<hash>`. The hash covers the assets, their import
settings, the texture addon, `project.godot` and the Godot version, so a release that changes none of them reuses
the last import instead of making its own. If a run fails because Godot rejects a reused import, delete that
artifact (on the page of the run named in the **Import assets** job) and re-run **all** jobs, which imports afresh.

The two server scripts run on **any** Docker host, macOS included — the actual `dotnet publish` happens
inside the SDK image (`server/Dockerfile`'s `publish-output` stage), so the produced `.AppImage` always
matches the Docker *daemon's* architecture, not the host script's. Both need Docker plus `zstd` and
`mksquashfs` (`brew install zstd squashfs` / `apt-get install zstd squashfs-tools`); without a system
`zstd`, `vpk` silently falls back to deltas the updater rejects. The **server update dry-run** workflow
(`.github/workflows/server-update-dryrun.yml`) runs `server-update-e2e.ps1` on native
x64 and arm64 runners. It also runs only by hand.

## Rehearsing the pipeline

The dry-run never uploads to GitHub Releases, so it cannot prove the upload or a real update from GitHub.
After changing `release.yml` or the Velopack version, rehearse with throw-away **pre-release** tags. A tag runs the workflow file of the commit
it points at, so this works from a branch — nothing has to be merged first.

```sh
git tag v0.0.13-ci.1 && git push origin v0.0.13-ci.1   # export + package + upload + publish, no delta yet
# install it, set the launcher to Beta (pre-releases are hidden on Stable), play once, then:
git tag v0.0.13-ci.2 && git push origin v0.0.13-ci.2   # delta-base download, a real delta, a real update from GitHub
```

The server half of the same rehearsal — a container on the first rehearsal image must find the second one
by itself (`SIM_UPDATE_PRERELEASE=1`: GitHub API instead of the stable CDN feed), hold off while anyone is
connected, then swap and relaunch inside the same container:

```sh
docker run --rm -p 8090:8090 -e SIM_UPDATE_PRERELEASE=1 -e SIM_UPDATE_IDLE_SECONDS=10 \
  ghcr.io/wivuu/stellarallegiance-sim:0.0.13-ci.1
# first check 60 s after boot, then every SIM_UPDATE_INTERVAL_SECONDS. Expect, in order:
#   update-state Available version=0.0.13-ci.2 … Downloading … Applying … Boot version=0.0.13-ci.2 … Confirmed
# hold a player meanwhile and it must stop at "Deferred":
dotnet run --project tools/simbot -c Release -- --bots 1 --url ws://localhost:8090/game --seconds 600
```

A fresh container downloads the **full** package (no cached base); mount a volume on `/var/tmp/velopack`
and the next hop is a delta. Every check in this mode is one unauthenticated GitHub API call (60/hour/IP) —
keep `SIM_UPDATE_INTERVAL_SECONDS` at 120 or more when several test servers share an address.

Stable players never see any of it: old zip clients read `/releases/latest`, the launcher's Stable channel
filters pre-releases out, and the `:latest` image tag does not move. A machine left on a rehearsal build
updates to the real `0.0.13` by itself (`0.0.13-ci.2` < `0.0.13`) — that exact sequence is what
`scripts/launcher-e2e.ps1 -Versions 0.0.13-ci.1, 0.0.13-ci.2, 0.0.13` runs locally.

Clean up afterwards, so the first real release starts from an empty feed:

```sh
gh release delete v0.0.13-ci.1 --cleanup-tag -y
gh release delete v0.0.13-ci.2 --cleanup-tag -y
git tag -d v0.0.13-ci.1 v0.0.13-ci.2
```

(The run also pushes `stellarallegiance-sim:0.0.13-ci.N` images to GHCR; delete those package versions in
the GitHub UI if they bother you.)

## If a release run fails

If a package cannot be built, nobody has seen anything yet: the release is still a draft, and the server image is only
pushed once every package exists. When the fix needs a commit, drop the draft with its tag
(`gh release delete v0.0.13 --cleanup-tag -y; git tag -d v0.0.13`), merge the fix and tag the same version again.

If the runner or an upload failed, **re-run the failed jobs** — each `upload` job first deletes whatever assets a previous
attempt uploaded for its channel, one of five (`win`, `osx`, `linux`, `server-linux-x64`, `server-linux-arm64`). If a
bad release did get published: delete the release (players on it keep playing; the launcher just stops
offering it, and a server holds its current build — see `docs/adr/0005`'s restart-loop guard) and tag the
next patch version. Never re-tag a version that was published.

## Signing (optional)

Without the settings below, builds are ad-hoc signed (macOS) or unsigned (Windows): the **first** install needs the
quarantine (`xattr -dr com.apple.quarantine …`) or SmartScreen (*More info → Run anyway*) step. Updates after that are
silent, because files written by the updater are never quarantined.

### Windows: Azure Artifact Signing

`package-clients.yml` signs the Windows package once the repository has these Actions **variables** (none of them is a
secret: the job signs in to Azure with a short-lived GitHub token, so there is nothing to rotate):

| Variable | Value |
|---|---|
| `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` | The Entra app that signs, and where it lives |
| `AZURE_SIGNING_ACCOUNT` | The signing account. **This is the switch**: delete it and builds are unsigned again |
| `AZURE_SIGNING_PROFILE` | The Public Trust certificate profile |
| `AZURE_SIGNING_ENDPOINT` | The endpoint of the account's region, e.g. `https://cus.codesigning.azure.net` for Central US. The wrong region fails with a 403 |

- Azure only trusts jobs in the GitHub environment `release-signing`, which only `v*` tags may use. The Entra app has one
  federated credential for it (`repo:wivuu/stellarallegiance:environment:release-signing`) and one role, *Artifact
  Signing Certificate Profile Signer*.
- `vpk` signs everything that has no trusted signature yet, about 15 files per release. `package-clients.ps1` then fails
  the build unless the installer and every exe and dll in the package are signed **and timestamped**.
- The identity validation behind the certificate expires. Azure emails reminders from 60 days before, and renewing is
  done in the portal. Once it has expired, releases fail at signing.
- A signature replaces *Unknown publisher* with our name right away. The SmartScreen prompt itself only stops once the
  signed files have been downloaded often enough.
- The dry-run workflow and local builds stay unsigned. To sign by hand on Windows, set `AZURE_TRUSTED_SIGN_FILE` to a
  metadata JSON file (or `WIN_SIGN_PARAMS` to `signtool` parameters) before running the package script.

### macOS

Switched on by repository secrets:

| Secret | Effect |
|---|---|
| `MAC_APP_IDENTITY` | Developer ID Application identity → hardened-runtime signing of launcher **and** nested game (`launcher/macos/*.entitlements`). Default `-` = ad-hoc. |
| `MAC_INSTALL_IDENTITY`, `MAC_NOTARY_PROFILE` | Signed `.pkg` + notarization (needs a keychain/notarytool profile on the runner). |
