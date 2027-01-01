#!/usr/bin/env pwsh
#Requires -Version 7.3
#
# package-clients.ps1 — build the HOST OS's Velopack package: Game Launcher + game in one installable,
# self-updating bundle. The single packaging entry point for CI (.github/workflows/release.yml,
# package-dryrun.yml) AND for local runs, so the two can never drift apart.
#
#   scripts/package-clients.ps1 -Version 0.0.13                      # real Godot export + launcher
#   scripts/package-clients.ps1 -Version 1.0.0 -FakeGame             # stub game (seconds, not minutes)
#   scripts/package-clients.ps1 -Version 1.0.1 -FakeGame -LauncherDir <dir>   # …and no launcher publish either
#   scripts/package-clients.ps1 -Version 0.0.13 -GameDir build/mac/"Stellar Allegiance.app"
#
# Host-OS only, by necessity: macOS packages need codesign/pkgbuild, and the launcher is NativeAOT on
# Windows + macOS, which cannot cross-compile between OSes. CI runs this once per runner.
#
# What one package looks like (the launcher is Velopack's main exe everywhere; the Godot export ships
# UNTOUCHED — see launcher/Core/Game/GameLocator.cs, which resolves exactly these paths):
#
#   Windows  <stage>\StellarLauncher.exe + native dlls        <stage>\game\stellarallegiance.exe …
#   Linux    <stage>/StellarLauncher (self-contained JIT)     <stage>/game/stellarallegiance.x86_64 …
#   macOS    <stage>/Stellar Allegiance.app                   = the launcher (com.stellarallegiance.launcher)
#              Contents/MacOS/StellarLauncher + dylibs        (universal: lipo of osx-arm64 + osx-x64)
#              Contents/Helpers/Stellar Allegiance.app        = the pristine Godot export, nested
#
# Output (-OutputDir, default build/releases/<channel>): <id>-<ver>-<ch>-full.nupkg, a -delta.nupkg when
# a previous full package is already in that folder (CI fetches it with `vpk download github` first),
# the installer (Setup.exe / .pkg / .AppImage), Portable.zip, releases.<ch>.json, assets.<ch>.json.
#
# Pointing a launcher at that folder is a complete local update test:
#   StellarLauncher --launcher-feed=<OutputDir>      (see scripts/launcher-e2e.ps1)
#
# Signing is optional and driven by env so it can be switched on without touching this script:
#   MAC_APP_IDENTITY (default "-" = ad-hoc), MAC_INSTALL_IDENTITY, MAC_NOTARY_PROFILE,
#   AZURE_TRUSTED_SIGN_FILE (path to Azure Artifact Signing's metadata JSON; CI writes it, docs/RELEASING.md) or
#   WIN_SIGN_PARAMS (signtool parameters). When either is set, every exe and dll must end up signed and timestamped.
param(
    [Parameter(Mandatory)] [string]$Version,
    [string]$OutputDir,
    [string]$ReleaseNotes,
    # A pre-exported game: a folder holding the exe on Windows/Linux, the .app on macOS. Skips the Godot export.
    [string]$GameDir,
    # Use tools/launcher-stubgame instead of a Godot export (CI dry-run, launcher e2e).
    [switch]$FakeGame,
    # Tests pack under a different id so their package cache / logs never mix with a real install.
    [string]$PackId = 'StellarAllegiance',
    [string]$PackTitle = 'Stellar Allegiance',
    # macOS only: build the launcher for the host architecture only (halves the AOT time for local e2e).
    [switch]$HostArchOnly,
    # -FakeGame only: a launcher published EARLIER — a copy of what a previous run left in
    # build/package/<channel>/launcher (on macOS: one folder per RID inside it). Skips the launcher publish,
    # which is nearly all of a -FakeGame run (NativeAOT on Windows + macOS). One publish can be packed under
    # several versions because the launcher takes its version from Velopack's sq.version, which vpk writes at
    # pack time, never from its own binary — the same reasoning as package-server.ps1 -PublishDir.
    # scripts/launcher-e2e.ps1 packs its second and third version this way. A real package always publishes:
    # it stamps the version into the launcher's file properties.
    [string]$LauncherDir,
    # CI mode: never answer vpk's "this version already exists — overwrite?" prompt with yes.
    [switch]$Ci
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$RepoRoot = Split-Path $PSScriptRoot -Parent
$Client = Join-Path $RepoRoot 'client'
$LauncherProj = Join-Path $RepoRoot 'launcher/App/StellarLauncher.csproj'
$StubProj = Join-Path $RepoRoot 'tools/launcher-stubgame/StubGame.csproj'
$MacGameBundle = 'Stellar Allegiance.app' # must match GameLocator.MacGameBundle
$GameAssembly = 'stellarallegiance' # client/project.godot dotnet/project/assembly_name: names the export's data_* folder + dll
$GameExeBase = 'stellarallegiance' # must match GameLocator.GameExeBase (= project.godot config/name)

$Channel = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot "build/releases/$Channel" }
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
$Work = Join-Path $RepoRoot "build/package/$Channel"
$Stage = Join-Path $Work 'stage'

function Step([string]$Message) { Write-Host "[package] $Message" }

function Fail([string]$Message) {
    [Console]::Error.WriteLine("[package] ERROR: $Message")
    exit 1
}

# Runs a program to completion with its output going STRAIGHT to the console, and returns its exit code.
# Used for Godot instead of PowerShell's own `& $exe …`, because:
#   - on the Windows CI runner, setup-godot exposes Godot as `…\bin\godot`: a HARD LINK with no extension
#     (there is no link target to follow). PowerShell only runs files whose extension is in PATHEXT as
#     programs; anything else is a "document" ("Cannot run a document in the middle of a pipeline").
#     CreateProcess has no such rule and runs it as the PE file it is — this was the first rehearsal's
#     Windows failure;
#   - inside a function whose result is captured, un-piped native stdout leaks into the return value;
#   - piping instead makes PowerShell read the child's stdout until EOF, and a build server that Godot's
#     own `dotnet publish` leaves behind inherits that pipe and can hold it open after Godot has exited;
#   - on Windows Godot is a GUI-subsystem exe, which PowerShell only waits for when its output is redirected.
# A plain Process with inherited handles has none of these problems (same idea as Start-Native in
# scripts/launcher-e2e.ps1). ArgumentList quotes correctly on every OS.
function Invoke-Program([string]$Exe, [string[]]$Arguments) {
    $info = [System.Diagnostics.ProcessStartInfo]::new($Exe)
    $info.UseShellExecute = $false
    foreach ($a in $Arguments) { $info.ArgumentList.Add($a) }
    $process = [System.Diagnostics.Process]::Start($info)
    $process.WaitForExit()
    return $process.ExitCode
}

# vpk strips these itself — but only AFTER the bundle has been copied, which on macOS is after we have
# sealed the nested game bundle, and removing a sealed file breaks its signature. So strip them first.
# (createdump + *.pdb really are inside a Godot .NET export's data_* folder.)
function Remove-DebugFiles([string]$Dir) {
    Get-ChildItem -LiteralPath $Dir -Recurse -Force -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like 'createdump*' -or $_.Extension -in '.pdb', '.dbg' } |
        Remove-Item -Force
    Get-ChildItem -LiteralPath $Dir -Recurse -Force -Directory -Filter '*.dSYM' -ErrorAction SilentlyContinue |
        Remove-Item -Recurse -Force
}

# True when a Windows PE image carries an icon: an RT_GROUP_ICON (14) entry at the root of its resource
# tree. Shortcuts, Explorer and a pinned taskbar entry all draw the TARGET exe's embedded icon; without
# one, Windows shows its generic executable icon.
function Test-PeHasIcon([byte[]]$Bytes) {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new([System.IO.MemoryStream]::new($Bytes))
    try {
        $offset = 0
        if (-not $pe.PEHeaders.TryGetDirectoryOffset($pe.PEHeaders.PEHeader.ResourceTableDirectory, [ref]$offset)) { return $false }
        # IMAGE_RESOURCE_DIRECTORY: named/id entry counts at +12/+14, then 8-byte entries, named ones first.
        $named = [BitConverter]::ToUInt16($Bytes, $offset + 12)
        $ids = [BitConverter]::ToUInt16($Bytes, $offset + 14)
        for ($i = $named; $i -lt $named + $ids; $i++) {
            if ([BitConverter]::ToUInt32($Bytes, $offset + 16 + 8 * $i) -eq 14) { return $true }
        }
        return $false
    }
    finally { $pe.Dispose() }
}

function Publish-Launcher([string]$Rid, [string]$OutDir) {
    Step "publishing launcher for $Rid ..."
    $publishArgs = @('publish', $LauncherProj, '-c', 'Release', '-r', $Rid, '-o', $OutDir, "-p:Version=$Version", '--nologo', '-v', 'q')
    if ($Rid -like 'linux-*') {
        # Linux = self-contained JIT, not NativeAOT: there are no Velopack hooks to exit fast for, and an
        # AOT binary built on a current runner would raise the glibc floor above the game's own.
        #
        # Deliberately NOT trimmed. ILLink (unlike the AOT compiler, which only looks at reachable code)
        # analyses whole assemblies: `TrimMode=partial` keeps Avalonia.DesignerSupport entirely, its
        # reflection-heavy previewer code raises IL2026/IL2072/IL2075, and this project promotes those to
        # errors. `TrimMode=full` passes cleanly and is smaller (measured: 28 MB vs 51 MB gzipped), but Linux is
        # the one platform whose real windowing backend no test here ever starts — so it ships "boring and
        # works". Revisit once someone has run a trimmed build on a Linux desktop.
        $publishArgs += @('-p:PublishAot=false', '--self-contained', 'true', '-p:PublishReadyToRun=true')
    }
    dotnet @publishArgs
    Remove-DebugFiles $OutDir
}

function Publish-StubGame([string]$Rid, [string]$OutDir) {
    Step "publishing stub game for $Rid ..."
    $publishArgs = @('publish', $StubProj, '-c', 'Release', '-r', $Rid, '-o', $OutDir, '--nologo', '-v', 'q')
    if ($Rid -like 'linux-*') { $publishArgs += @('--self-contained', 'true', '-p:PublishSingleFile=true') }
    else { $publishArgs += '-p:PublishAot=true' }
    dotnet @publishArgs
    Remove-DebugFiles $OutDir
}

# Runs the real Godot export for this OS and returns the exported path (a folder, or the .app on macOS).
# BuildInfo.cs (the in-game version string) and the macOS preset's bundle versions are stamped for the
# duration of the export and restored afterwards, so a local run never leaves the tree dirty.
function Export-Game {
    . (Join-Path $RepoRoot 'scripts/godot-bin.ps1')
    $godot = Resolve-Godot
    if (-not $godot) { Fail 'no Godot 4 .NET executable found (see scripts/godot-bin.ps1)' }

    # This function's OUTPUT is its return value (`$gameSource = Export-Game`), and whatever a native command
    # prints to stdout rides along in it — Godot's log lines would come back as extra "paths". So nothing
    # chatty in here may write to the pipeline: the import script goes to the host, Godot runs through
    # Invoke-Program.
    & (Join-Path $RepoRoot 'tools/godot-import.ps1') | Out-Host
    if (-not (Test-Path -LiteralPath (Join-Path $Client 'assets/bases/ic_garrison.glb.import'))) {
        Fail 'GLB import sidecars missing — an export now would ship placeholder meshes'
    }

    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'

    # Collision sidecars (<name>.glb.simmodel beside every base / ship / asteroid GLB): the built collision
    # model of each, which the presets' include_filter ships. A package holds NO raw .glb — Godot exports an
    # imported GLB as its imported scene only — so without these the client predicts spheres where the
    # server has hulls. Written fresh from the GLBs on every export (a current one is a no-op), so they can
    # never be stale; step 3b then proves the staged game can actually use them. Through Invoke-Program for
    # the same reason as Godot below: nothing in here may write to this function's output.
    Step 'writing the collision sidecars (tools/collision-sidecars) ...'
    $sidecarExit = Invoke-Program 'dotnet' @('run', '-c', 'Release', '--project', (Join-Path $RepoRoot 'tools/collision-sidecars'), '--', (Join-Path $Client 'assets'))
    if ($sidecarExit -ne 0) { Fail "tools/collision-sidecars failed (exit code $sidecarExit) — an export now would ship a client with no collision data" }

    $buildInfo = Join-Path $Client 'scripts/BuildInfo.cs'
    $presets = Join-Path $Client 'export_presets.cfg'
    $buildInfoOriginal = Get-Content -LiteralPath $buildInfo -Raw
    $presetsOriginal = Get-Content -LiteralPath $presets -Raw
    try {
        Set-Content -LiteralPath $buildInfo -NoNewline -Value ($buildInfoOriginal.Replace('0.0.0-dev', $Version))
        $stamped = $presetsOriginal -replace 'application/short_version="[^"]*"', "application/short_version=`"$Version`""
        $stamped = $stamped -replace 'application/version="[^"]*"', "application/version=`"$Version`""
        Set-Content -LiteralPath $presets -NoNewline -Value $stamped

        $preset, $target = if ($IsWindows) { 'Windows Desktop', (Join-Path $Work "export/$GameExeBase.exe") }
        elseif ($IsMacOS) { 'macOS', (Join-Path $Work "export/$MacGameBundle") }
        else { 'Linux', (Join-Path $Work "export/$GameExeBase.x86_64") }
        New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
        if (Test-Path -LiteralPath $target) { Remove-Item -Recurse -Force -LiteralPath $target }

        Step "exporting the game ('$preset') — this takes a few minutes ..."
        # Headless Godot .NET can segfault during SHUTDOWN after a successful export (exit 139, or an
        # access violation on Windows), so the exit code is only reported; the artifact check is the gate.
        Step "  $godot"
        $exportExit = Invoke-Program $godot @('--headless', '--path', $Client, '--export-release', $preset, $target)
        Step "  export exit code: $exportExit"
        if (-not (Test-Path -LiteralPath $target)) { Fail "export produced no output at $target (exit code $exportExit)" }
        # The target existing proves nothing about the C#: when Godot's `dotnet publish` fails ("Export
        # .NET Project: Failed to build project") it still writes the binary + .pck and exits 0, and the
        # game would ship with no scripts. Godot on macOS runs /usr/local/share/dotnet/dotnet whenever
        # that file exists, so a stale system install that lacks the global.json SDK does exactly this.
        # The real proof is the game assembly in every data_<assembly>_<platform>_<arch> folder.
        $dataRoot = if ($IsMacOS) { Join-Path $target 'Contents/Resources' } else { Split-Path $target -Parent }
        $dataDirs = @(Get-ChildItem -LiteralPath $dataRoot -Directory -Filter "data_${GameAssembly}_*" -ErrorAction SilentlyContinue)
        if ($dataDirs.Count -eq 0) { Fail "export has no .NET data folder (data_${GameAssembly}_*) under ${dataRoot}: Godot's dotnet publish failed, see 'Failed to build project' in the export output above" }
        foreach ($d in $dataDirs) {
            if (-not (Test-Path -LiteralPath (Join-Path $d.FullName "$GameAssembly.dll"))) { Fail "export folder $($d.Name) has no $GameAssembly.dll: Godot's dotnet publish failed" }
        }
        if ($IsMacOS) { return $target }
        return (Split-Path $target -Parent)
    }
    finally {
        Set-Content -LiteralPath $buildInfo -NoNewline -Value $buildInfoOriginal
        Set-Content -LiteralPath $presets -NoNewline -Value $presetsOriginal
    }
}

# ---------------------------------------------------------------------------------------------------
Set-Location $RepoRoot
if ($FakeGame -and $GameDir) { Fail '-FakeGame and -GameDir are mutually exclusive' }
if ($LauncherDir) {
    if (-not $FakeGame) { Fail '-LauncherDir is for -FakeGame test packages only: a real package stamps its version into the launcher' }
    if (-not (Test-Path -LiteralPath $LauncherDir -PathType Container)) { Fail "launcher directory not found: $LauncherDir" }
    $LauncherDir = (Resolve-Path -LiteralPath $LauncherDir).Path
    # $Work is wiped a few lines down — a launcher kept in there would be gone before it is used.
    $workFull = [System.IO.Path]::GetFullPath($Work) + [System.IO.Path]::DirectorySeparatorChar
    if (($LauncherDir + [System.IO.Path]::DirectorySeparatorChar).StartsWith($workFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        Fail "-LauncherDir must not be inside $Work (that folder is wiped at the start of every run) — copy it out first"
    }
}
if ($ReleaseNotes -and -not (Test-Path -LiteralPath $ReleaseNotes)) { Fail "release notes file not found: $ReleaseNotes" }

Step "version $Version · channel $Channel · packId $PackId"
dotnet tool restore | Out-Null
if (-not $IsWindows) {
    # Without a system zstd, vpk silently falls back to bsdiff deltas — which the 1.2.0 updater REJECTS
    # ("Unsupported patch format"). Every update would then quietly be a full download.
    if (-not (Get-Command zstd -ErrorAction SilentlyContinue)) { Fail 'zstd is required (brew install zstd / apt-get install zstd)' }
}

if (Test-Path -LiteralPath $Work) { Remove-Item -Recurse -Force -LiteralPath $Work }
New-Item -ItemType Directory -Force -Path $Stage, $OutputDir | Out-Null

# ---- 1. the game ------------------------------------------------------------------------------------
$hostRid = if ($IsWindows) { 'win-x64' }
elseif ($IsMacOS) { if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'osx-arm64' } else { 'osx-x64' } }
else { 'linux-x64' }

# The stub is the same bytes in every version, and with -LauncherDir so is the launcher: nothing in the
# package would change but the version text, and a delta would patch no binary at all. So the fake game
# also ships a few MiB of "game data" that is mostly identical between versions and partly this version's
# own — the shape of a real release — and every delta still has to carry, and the updater still has to
# apply, a real binary patch (the thing that silently degrades to a full download when it breaks).
# scripts/launcher-e2e.ps1 asserts that the delta it applies carries it.
function New-FakeGamePayload([string]$Path) {
    $bytes = [byte[]]::new(4MB)
    [System.Random]::new(20260920).NextBytes($bytes) # the part every version shares
    $seed = [System.BitConverter]::ToInt32([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($Version)), 0)
    $own = [byte[]]::new(256KB)
    [System.Random]::new($seed).NextBytes($own) # the part that is this version's
    [System.Array]::Copy($own, 0, $bytes, 1MB, $own.Length)
    [System.IO.File]::WriteAllBytes($Path, $bytes)
}

$gameSource = $null
if ($FakeGame) {
    $stubOut = Join-Path $Work 'stub'
    Publish-StubGame $hostRid $stubOut
    if ($IsMacOS) {
        # A minimal stand-in for the Godot .app, at the same nested path and with the game's bundle id.
        $gameSource = Join-Path $Work "fake/$MacGameBundle"
        New-Item -ItemType Directory -Force -Path (Join-Path $gameSource 'Contents/MacOS'), (Join-Path $gameSource 'Contents/Resources') | Out-Null
        Copy-Item -LiteralPath (Join-Path $stubOut $GameExeBase) -Destination (Join-Path $gameSource "Contents/MacOS/$GameExeBase")
        # Resources, not MacOS: Contents/MacOS may hold Mach-O files only (see the launcher bundle below).
        New-FakeGamePayload (Join-Path $gameSource 'Contents/Resources/e2e-payload.bin')
        @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Stellar Allegiance</string>
  <key>CFBundleIdentifier</key><string>com.stellarallegiance.game</string>
  <key>CFBundleExecutable</key><string>$GameExeBase</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$Version</string>
  <key>CFBundleVersion</key><string>$Version</string>
</dict></plist>
"@ | Set-Content -LiteralPath (Join-Path $gameSource 'Contents/Info.plist')
    }
    else {
        $gameSource = Join-Path $Work 'fake'
        New-Item -ItemType Directory -Force -Path $gameSource | Out-Null
        $stubName = if ($IsWindows) { "$GameExeBase.exe" } else { $GameExeBase }
        $gameName = if ($IsWindows) { "$GameExeBase.exe" } else { "$GameExeBase.x86_64" }
        Copy-Item -LiteralPath (Join-Path $stubOut $stubName) -Destination (Join-Path $gameSource $gameName)
        New-FakeGamePayload (Join-Path $gameSource 'e2e-payload.bin')
    }
}
elseif ($GameDir) {
    $gameSource = (Resolve-Path -LiteralPath $GameDir).Path
    Step "using the pre-exported game at $gameSource"
}
else {
    $gameSource = Export-Game
}
# Exactly one existing path. (A function that leaks output into its return value hands back an ARRAY,
# and every copy below would then fail on its first element — far from the cause.)
if ($gameSource -isnot [string] -or -not (Test-Path -LiteralPath $gameSource)) {
    Fail "the game did not resolve to one existing path (got $(@($gameSource).Count): $(@($gameSource) -join ' | '))"
}

# ---- 2. the launcher + 3. assemble ---------------------------------------------------------------------
# One folder per RID on macOS, one folder elsewhere: published now, or handed in with -LauncherDir.
$launcherRoot = if ($LauncherDir) { $LauncherDir } else { Join-Path $Work 'launcher' }
if ($LauncherDir) { Step "using the pre-published launcher at $launcherRoot" }

if ($IsMacOS) {
    $app = Join-Path $Stage "$PackTitle.app"
    $macosDir = Join-Path $app 'Contents/MacOS'
    $resources = Join-Path $app 'Contents/Resources'
    $helpers = Join-Path $app 'Contents/Helpers'
    New-Item -ItemType Directory -Force -Path $macosDir, $resources, $helpers | Out-Null

    # [string[]]: an `if` EXPRESSION unrolls a one-element array into a bare string, and `$rids[0]` would then be 'o'.
    [string[]]$rids = if ($HostArchOnly) { @($hostRid) } else { @('osx-arm64', 'osx-x64') }
    foreach ($rid in $rids) {
        if (-not $LauncherDir) { Publish-Launcher $rid (Join-Path $launcherRoot $rid) }
        if (-not (Test-Path -LiteralPath (Join-Path $launcherRoot "$rid/StellarLauncher"))) { Fail "no launcher for $rid at $launcherRoot" }
    }
    $first = Join-Path $launcherRoot $rids[0]
    # The Skia / HarfBuzz / AvaloniaNative dylibs from NuGet are already universal and identical in both
    # publishes, so only the launcher binary itself needs lipo. Everything else is copied from the first.
    # Contents/MacOS must end up holding ONLY Mach-O files: vpk's nupkg does not preserve the xattr-based
    # signatures that non-Mach-O files in that folder would need.
    Get-ChildItem -LiteralPath $first -File | Where-Object { $_.Name -ne 'StellarLauncher' } |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $macosDir }
    if ($rids.Count -gt 1) {
        lipo -create (Join-Path $launcherRoot 'osx-arm64/StellarLauncher') (Join-Path $launcherRoot 'osx-x64/StellarLauncher') -output (Join-Path $macosDir 'StellarLauncher')
    }
    else {
        Copy-Item -LiteralPath (Join-Path $first 'StellarLauncher') -Destination $macosDir
    }
    chmod +x (Join-Path $macosDir 'StellarLauncher')

    $plist = (Get-Content -LiteralPath (Join-Path $RepoRoot 'launcher/macos/Info.plist') -Raw).Replace('__VERSION__', $Version).Replace('__BUILD__', $Version)
    Set-Content -LiteralPath (Join-Path $app 'Contents/Info.plist') -NoNewline -Value $plist

    Step 'nesting the game bundle (Contents/Helpers) ...'
    $inner = Join-Path $helpers $MacGameBundle
    ditto $gameSource $inner # ditto, not Copy-Item: preserves symlinks, modes and resource forks
    chmod +x (Join-Path $inner "Contents/MacOS/$GameExeBase")
    # The launcher wears the game's icon: reuse the .icns Godot generated instead of a second art pipeline.
    $icns = Join-Path $inner 'Contents/Resources/icon.icns'
    if (Test-Path -LiteralPath $icns) { Copy-Item -LiteralPath $icns -Destination (Join-Path $resources 'icon.icns') }

    Remove-DebugFiles $app

    # Sign INSIDE-OUT. vpk is then told --signDisableDeep: it signs only what it adds (UpdateMac) and seals
    # the outer bundle. `codesign --deep` is not good enough on its own — it never re-signs Mach-O files
    # under Contents/Resources, which is exactly where Godot keeps the .NET runtime dylibs.
    $identity = if ($env:MAC_APP_IDENTITY) { $env:MAC_APP_IDENTITY } else { '-' }
    Step "signing inside-out (identity '$identity') ..."
    # Inner game bundle: today's known-good recipe from export-clients.ps1 — strip Godot's built-in
    # signature (it turns on the hardened runtime, which SIGKILLs an un-notarized .NET game) and re-sign
    # plain ad-hoc. A Developer ID build signs it with launcher/macos/game.entitlements instead.
    $PSNativeCommandUseErrorActionPreference = $false
    codesign --remove-signature $inner 2>$null
    $PSNativeCommandUseErrorActionPreference = $true
    if ($identity -eq '-') { codesign --force --deep --sign - $inner }
    else { codesign --force --deep --timestamp --options runtime --entitlements (Join-Path $RepoRoot 'launcher/macos/game.entitlements') --sign $identity $inner }
    # Outer dylibs: each nested Mach-O needs its own signature before the bundle can be sealed.
    Get-ChildItem -LiteralPath $macosDir -File -Filter '*.dylib' | ForEach-Object {
        if ($identity -eq '-') { codesign --force --sign - $_.FullName }
        else { codesign --force --timestamp --options runtime --sign $identity $_.FullName }
    }
    $packDir = $app
    $mainExe = 'StellarLauncher'
}
else {
    if (-not $LauncherDir) { Publish-Launcher $hostRid $launcherRoot }
    $mainExe = if ($IsWindows) { 'StellarLauncher.exe' } else { 'StellarLauncher' }
    if (-not (Test-Path -LiteralPath (Join-Path $launcherRoot $mainExe))) { Fail "no launcher ($mainExe) at $launcherRoot" }
    Copy-Item -Path (Join-Path $launcherRoot '*') -Destination $Stage -Recurse
    $gameStage = Join-Path $Stage 'game'
    New-Item -ItemType Directory -Force -Path $gameStage | Out-Null
    Copy-Item -Path (Join-Path $gameSource '*') -Destination $gameStage -Recurse
    Remove-DebugFiles $Stage
    if (-not $IsWindows) {
        chmod +x (Join-Path $Stage 'StellarLauncher')
        chmod +x (Join-Path $gameStage "$GameExeBase.x86_64")
    }
    $packDir = $Stage
}

# ---- 3b. the gate: can the STAGED game render and collide with every model? --------------------------------
# Runs the exact bits about to be packed (re-signed on macOS, so they start) with --verify-assets. A stub
# game has no models to ask about. See scripts/verify-game-assets.ps1 for why this runs the artifact.
if (-not $FakeGame) {
    . (Join-Path $RepoRoot 'scripts/verify-game-assets.ps1')
    $stagedGameExe = if ($IsMacOS) { Join-Path $inner "Contents/MacOS/$GameExeBase" }
    elseif ($IsWindows) { Join-Path $gameStage "$GameExeBase.exe" }
    else { Join-Path $gameStage "$GameExeBase.x86_64" }
    Step 'verifying the staged game (--verify-assets): every model must render AND collide ...'
    $verdict = Test-GameAssets -GameExe $stagedGameExe -WorkDir (Join-Path $Work 'verify')
    foreach ($line in $verdict.Lines) { Step "  $line" }
    if (-not $verdict.Ok) {
        Fail ("the staged game FAILED its asset check (exit code $($verdict.ExitCode)) - not packaging it. " +
            'A client in this state predicts spheres where the server has hulls and rubber-bands near every station.')
    }
}

# ---- 4. vpk pack ------------------------------------------------------------------------------------------
$hadPrevious = [bool](Get-ChildItem -LiteralPath $OutputDir -Filter '*-full.nupkg' -ErrorAction SilentlyContinue)
$pack = @('vpk', 'pack', '-x', '--packId', $PackId, '--packVersion', $Version, '--packDir', $packDir, '--mainExe', $mainExe,
    '--packTitle', $PackTitle, '--packAuthors', 'Wivuu', '--channel', $Channel, '--outputDir', $OutputDir)
if (-not $Ci) { $pack += '-y' }
if ($ReleaseNotes) { $pack += @('--releaseNotes', (Resolve-Path -LiteralPath $ReleaseNotes).Path) }

if ($IsMacOS) {
    # NEVER omit --signAppIdentity: vpk injects UpdateMac + sq.version into the bundle, and without a
    # re-seal a quarantined download shows "damaged" instead of "unidentified developer".
    $pack += @('--signAppIdentity', $identity, '--signEntitlements', (Join-Path $RepoRoot 'launcher/macos/launcher.entitlements'), '--signDisableDeep')
    if ($env:MAC_INSTALL_IDENTITY) { $pack += @('--signInstallIdentity', $env:MAC_INSTALL_IDENTITY) }
    if ($env:MAC_NOTARY_PROFILE) { $pack += @('--notaryProfile', $env:MAC_NOTARY_PROFILE) }
}
elseif ($IsWindows) {
    $ico = Join-Path $RepoRoot 'launcher/App/Assets/app.ico'
    if (Test-Path -LiteralPath $ico) { $pack += @('--icon', $ico) }
    # No --signExclude: vpk skips files that already have a trusted signature, which covers the ~200 .NET runtime dlls
    # in the game's data_* folder. The ~10 others there are our own code and NuGet libraries, and Smart App Control
    # can block an unsigned dll just like an unsigned exe.
    if ($env:AZURE_TRUSTED_SIGN_FILE) { $pack += @('--azureTrustedSignFile', $env:AZURE_TRUSTED_SIGN_FILE) }
    elseif ($env:WIN_SIGN_PARAMS) { $pack += @('--signParams', $env:WIN_SIGN_PARAMS) }
}
else {
    $png = Join-Path $RepoRoot 'launcher/App/Assets/icon-256.png'
    if (Test-Path -LiteralPath $png) { $pack += @('--icon', $png) }
    $pack += @('--categories', 'Game')
}

Step 'vpk pack ...'
dotnet @pack

# ---- 5. post-checks ---------------------------------------------------------------------------------------
Add-Type -AssemblyName System.IO.Compression.FileSystem
$full = Get-ChildItem -LiteralPath $OutputDir -Filter "$PackId-$Version-*full.nupkg" | Select-Object -First 1
if (-not $full) { $full = Get-ChildItem -LiteralPath $OutputDir -Filter "$PackId-$Version-full.nupkg" | Select-Object -First 1 }
if (-not $full) { Fail "vpk produced no full package for $Version in $OutputDir" }
foreach ($required in "releases.$Channel.json", "assets.$Channel.json") {
    if (-not (Test-Path -LiteralPath (Join-Path $OutputDir $required))) { Fail "missing $required" }
}

$delta = Get-ChildItem -LiteralPath $OutputDir -Filter "$PackId-$Version-*delta.nupkg" | Select-Object -First 1
if ($hadPrevious -and -not $delta) { Fail 'a previous full package was present but no delta was produced' }
if ($delta) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($delta.FullName)
    try {
        $names = $zip.Entries.FullName
        if ($names | Where-Object { $_ -like '*.bsdiff' }) { Fail 'delta contains bsdiff patches — the updater cannot apply them (is zstd installed?)' }
        $zs = @($names | Where-Object { $_ -like '*.zsdiff' }).Count
        Step "delta ok: $([math]::Round($delta.Length / 1MB, 2)) MiB, $zs zstd patch(es)"
    }
    finally { $zip.Dispose() }
}

if ($IsWindows) {
    # Every exe a player sees must carry the game icon. The launcher's comes from <ApplicationIcon>, the
    # execution stub copies the launcher's resources at pack time, the game's comes from its export preset.
    # Since Velopack 1.2.158 the stub is named after --packTitle, not --mainExe (velopack#985); install and
    # update extract it to the install root as "<PackTitle>.exe", a launcher-name-independent Update.exe shim.
    $exes = @("lib/app/$mainExe", "lib/app/$($PackTitle)_ExecutionStub.exe")
    if (-not $FakeGame) { $exes += "lib/app/game/$GameExeBase.exe" }
    $zip = [System.IO.Compression.ZipFile]::OpenRead($full.FullName)
    try {
        foreach ($name in $exes) {
            $entry = $zip.GetEntry($name)
            if (-not $entry) { Fail "$name is missing from $($full.Name)" }
            $buffer = [System.IO.MemoryStream]::new()
            $stream = $entry.Open()
            try { $stream.CopyTo($buffer) } finally { $stream.Dispose() }
            if (-not (Test-PeHasIcon $buffer.ToArray())) { Fail "$name has no embedded icon - Windows would show the generic exe icon for it" }
        }
    }
    finally { $zip.Dispose() }
    Step "icons ok: $($exes -join ', ')"

    # Signing can fail without an error (signtool says nothing when its Azure plug-in does not load), and Azure's
    # certificates last about 3 days, so a signature without a timestamp is worthless within a week. Check what was
    # really packed: the installer and every exe and dll in the package.
    if ($env:AZURE_TRUSTED_SIGN_FILE -or $env:WIN_SIGN_PARAMS) {
        $signedDir = Join-Path $Work 'verify-signatures'
        if (Test-Path -LiteralPath $signedDir) { Remove-Item -LiteralPath $signedDir -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $signedDir | Out-Null
        $toCheck = [ordered]@{ "$PackId-$Channel-Setup.exe" = Join-Path $OutputDir "$PackId-$Channel-Setup.exe" }
        $zip = [System.IO.Compression.ZipFile]::OpenRead($full.FullName)
        try {
            foreach ($entry in $zip.Entries | Where-Object { $_.Name -match '\.(exe|dll)$' }) {
                $file = Join-Path $signedDir "$($toCheck.Count)-$($entry.Name)" # numbered: names repeat across folders
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $file)
                $toCheck[$entry.FullName] = $file
            }
        }
        finally { $zip.Dispose() }
        $publishers = @{}
        $bad = foreach ($name in $toCheck.Keys) {
            $signature = Get-AuthenticodeSignature -LiteralPath $toCheck[$name]
            if ($signature.Status -ne 'Valid') { "$name ($($signature.Status))" }
            elseif (-not $signature.TimeStamperCertificate) { "$name (no timestamp)" }
            else { $publishers[$signature.SignerCertificate.Subject]++ }
        }
        if ($bad) { Fail "signing is on, but these files are not properly signed:`n  $($bad -join "`n  ")" }
        Remove-Item -LiteralPath $signedDir -Recurse -Force
        Step "signatures ok: $($toCheck.Count) files"
        foreach ($subject in $publishers.Keys) { Step "  $($publishers[$subject]) by $subject" }
    }
}

if ($IsMacOS) {
    # Verify the ARTIFACT, not the stage: unpack the portable zip the way a player would.
    $verify = Join-Path $Work 'verify'
    New-Item -ItemType Directory -Force -Path $verify | Out-Null
    ditto -x -k (Join-Path $OutputDir "$PackId-$Channel-Portable.zip") $verify
    $packed = Join-Path $verify "$PackTitle.app"
    codesign --verify --deep --strict $packed
    Step 'codesign --verify --deep --strict: ok'
    if (-not $HostArchOnly) {
        # (vpk adds a `sq.version` symlink to Contents/MacOS — not a Mach-O, so lipo is allowed to refuse it.)
        $PSNativeCommandUseErrorActionPreference = $false
        Get-ChildItem -LiteralPath (Join-Path $packed 'Contents/MacOS') -File | Where-Object { -not $_.LinkType } | ForEach-Object {
            $archs = (lipo -archs $_.FullName 2>$null) -join ' '
            if ($LASTEXITCODE -eq 0 -and ($archs -notmatch 'x86_64' -or $archs -notmatch 'arm64')) { Fail "$($_.Name) is not universal ($archs)" }
        }
        $PSNativeCommandUseErrorActionPreference = $true
        Step 'every Mach-O in Contents/MacOS is universal'
    }
}

Step 'done:'
Get-ChildItem -LiteralPath $OutputDir -File | Sort-Object Name | ForEach-Object {
    Write-Host ("  {0,10:N1} MiB  {1}" -f ($_.Length / 1MB), $_.Name)
}
Write-Host ''
Write-Host "[package] test an update against this folder:  StellarLauncher --launcher-feed=`"$OutputDir`""
