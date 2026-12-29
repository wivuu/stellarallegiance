using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// HUD weapons readout: the bottom-right "◀ WEAPONS" panel from the "Stellar Allegiance" Game-HUD
// design — the symmetric counterpart to the bottom-left Minimap (same bracket frame, same margin).
// It lists the local ship's actual armament and its live state:
//
//   • PRIMARY  — the hull's bolt gun (Space / LMB). Shown in the highlighted accent slot with a
//                fire-cadence bar that charges from just-fired back to READY. The cadence is read
//                from the predictor's own fire gate (ClientTick - LastFireTick vs FireInterval), so
//                the bar reads the same tick space the sim actually fires on.
//   • ORDNANCE — the missile / torpedo launcher (F / RMB), if the hull mounts one. Shown as a
//                secondary row: magazine as diamond pips + the authoritative lock state
//                (READY / LOCK nn% / LOCKED / EMPTY) decoded from the local ship's snapshot.
//   • any further gun mounts fall out as extra secondary rows (rare — most hulls carry one gun).
//
// A crew GUNNER gets the panel too (v42 crews slice 2c), cut down to the one thing they actually
// hold: a single PRIMARY row for the SEAT's gun, its cadence bar driven by this client's own turret
// fire gate (TurretController.PredTick/LastFireTick — the same prediction-tick space the pilot's
// predictor uses). No ordnance, dispenser or hold rows: a gunner carries none of it, and the
// captain's rack is not theirs to read out.
//
// Pure overlay, exactly like the Minimap/SystemRing siblings: it reads the HUD subject's
// authoritative-derived state (weapon mounts from the def registry, ammo/lock from GameNetClient,
// fire cadence from the predictor) and draws. It never touches authoritative state. Mouse-transparent
// so it never eats a click meant for the game. Created and wired up by the Hud.
public partial class WeaponsPanel : Control
{
    private const float Margin = 16f; // inset from the viewport's bottom-right corner (matches Minimap)
    private const float PanelW = 244f;
    private const float PadX = 12f;
    private const float PadTop = 10f;
    private const float PadBottom = 12f;
    private const float HeaderH = 18f;
    private const float GapAfterHeader = 8f;
    private const float PrimaryH = 42f; // highlighted primary slot
    private const float SecRowH = 26f; // each secondary weapon row
    private const float RowGap = 4f;

    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;
    private DefRegistry _defs = null!;
    private int _localHoldCount; // slots in use this draw, for the first HOLD row's n/cap label

    // Whoever the HUD is about this frame (pilot or crew gunner), sampled in _Process so the
    // visibility gate and the draw can never disagree about whose armament they list.
    private HudSubject? _subject;

    // Pulse phase for the LOCKED cues (mirrors the design's saPulse), advanced by real time.
    private double _t;

    // Distinct weapon mounts for the subject, rebuilt each frame (a cheap cached lookup on the
    // registry). Deduped by WeaponId in hardpoint order so a twin-barrel gun is one row, not two.
    private readonly List<WeaponDef> _weapons = new();

    public void Init(WorldRenderer world, GameNetClient net, DefRegistry defs)
    {
        _world = world;
        _net = net;
        _defs = defs;
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore; // never eat clicks meant for the game
        UiFonts.EnsureLoaded(); // custom-draw node reads fonts directly, not via a Theme
    }

    public override void _Process(double delta)
    {
        _t += delta;
        _subject = HudSubject.Resolve(_world, _defs);
        // Only armed hulls in flight get the readout — a pod (no weapon hardpoint) shows nothing.
        BuildWeapons(_subject);
        Visible = _subject is { IsPod: false } && _weapons.Count > 0 && !SectorOverview.Active;
        if (Visible)
            QueueRedraw();
    }

    // Distinct weapons the subject ACTUALLY fires: for a pilot every mount of their effective
    // loadout (not the class default — an emptied/swapped slot shows what really launched), in
    // hardpoint order and deduped by WeaponId; for a gunner the one gun their station holds.
    private void BuildWeapons(HudSubject? subject)
    {
        _weapons.Clear();
        if (subject is not { IsPod: false } s)
            return;
        if (s.IsGunner)
        {
            if (s.Gun is { } seatGun)
                _weapons.Add(seatGun);
            return;
        }
        foreach (var (_, weapon) in _defs.SlotsForShip(s.ClassId, s.LoadoutIds))
        {
            if (weapon is null)
                continue; // empty slot — nothing to read out
            bool seen = false;
            foreach (var w in _weapons)
                if (w.WeaponId == weapon.WeaponId)
                {
                    seen = true;
                    break;
                }
            if (!seen)
                _weapons.Add(weapon);
        }
    }

    public override void _Draw()
    {
        if (_subject is not { } local || _weapons.Count == 0)
            return;

        // Primary = the first bolt gun (the Space/LMB weapon); everything else is a secondary row.
        int primaryIdx = _weapons.FindIndex(w => w.Kind.IsGun());
        if (primaryIdx < 0)
            primaryIdx = 0; // pathological all-missile hull: still show something as primary
        WeaponDef primary = _weapons[primaryIdx];

        // Dispenser rows (chaff / mine / probe) — NOT hardpoint-mounted, so absent from _weapons;
        // resolved from the class's default hold OR live ammo (the spawned hold can differ from the
        // default). Own-hull state, so a gunner (who fires exactly one gun and carries nothing) gets
        // none of these rows and none of the hold rows either.
        byte cls = local.ClassId;
        PredictionController? pilot = local.Pilot;
        // Each kind comes in several lines sharing one bay, so the loadout row names the one aboard.
        (uint probeCargo, uint mineCargo, uint chaffCargo) = pilot is null ? default : _world.Ships.BaysOf(pilot.ShipId);
        WeaponDef? chaffDisp = pilot is null
            ? null
            : _defs.DispenserForCargo(chaffCargo) ?? DispenserFor(cls, WeaponKind.Chaff, _net.LocalChaffAmmo);
        WeaponDef? mineDisp = pilot is null
            ? null
            : _defs.DispenserForCargo(mineCargo) ?? DispenserFor(cls, WeaponKind.Mine, _net.LocalMineAmmo);
        WeaponDef? probeDisp = pilot is null
            ? null
            : _defs.DispenserForCargo(probeCargo) ?? DispenserFor(cls, WeaponKind.Probe, _net.LocalProbeAmmo);

        // The cargo hold (v40): one HOLD row per inert salvaged item, and nothing at all when the
        // hold is empty — the common case, which must cost the panel no height.
        IReadOnlyList<(byte Kind, uint ItemId, byte Count)> hold = pilot?.Hold
            ?? System.Array.Empty<(byte Kind, uint ItemId, byte Count)>();
        _localHoldCount = hold.Count;

        int secCount =
            _weapons.Count
            - 1
            + (local.ShowAmmo ? 1 : 0)
            + (chaffDisp != null ? 1 : 0)
            + (mineDisp != null ? 1 : 0)
            + (probeDisp != null ? 1 : 0)
            + hold.Count;
        float panelH =
            PadTop + HeaderH + GapAfterHeader + PrimaryH + (secCount > 0 ? RowGap + secCount * SecRowH : 0f) + PadBottom;

        Vector2 view = GetViewportRect().Size;
        Vector2 panelPos = new(view.X - PanelW - Margin, view.Y - panelH - Margin);
        var panel = new Rect2(panelPos, new Vector2(PanelW, panelH));
        UiDraw.Hairline(this, panel, DesignTokens.PanelFill, DesignTokens.BorderLo);
        UiDraw.CornerBrackets(this, panel, DesignTokens.BracketLength, DesignTokens.TeamAccent);

        Font mono = UiFonts.Mono;
        float left = panelPos.X + PadX;
        float right = panelPos.X + PanelW - PadX;
        float y = panelPos.Y + PadTop;

        // ---- Header: "◀ WEAPONS" (chrome) + a right-aligned ordnance/guns status cue ----
        DrawString(mono, new Vector2(left, y + 12f), "◀ WEAPONS", HorizontalAlignment.Left, -1, 11, DesignTokens.Data);
        DrawHeaderStatus(new Vector2(right, y + 12f), mono);
        y += HeaderH + GapAfterHeader;

        // ---- Primary slot (highlighted accent box + inset left bar) ----
        var primRect = new Rect2(left, y, right - left, PrimaryH);
        DrawRect(primRect, new Color(DesignTokens.TeamAccent, 0.10f));
        DrawRect(primRect, new Color(DesignTokens.TeamAccent, 0.45f), false, 1f);
        DrawRect(new Rect2(primRect.Position, new Vector2(2f, primRect.Size.Y)), DesignTokens.TeamAccent); // inset accent bar

        float readyFrac = BoltReadyFrac(local, primary);
        bool ready = readyFrac >= 1f;
        GateBlock primBlock = local.GateBlockFor(primary);
        (string primState, Color primStateColor) = GateStateText(primBlock, ready);
        float primStateW = MonoWidth(mono, primState, 10);
        DrawString(mono, new Vector2(left + 8f, y + 14f), "[1]", HorizontalAlignment.Left, -1, 10, DesignTokens.TeamAccent);
        DrawString(
            UiFonts.SairaBold,
            new Vector2(left + 30f, y + 15f),
            primary.Name.ToUpperInvariant(),
            HorizontalAlignment.Left,
            right - 6f - primStateW - 8f - (left + 30f),
            14,
            DesignTokens.TextHi
        );
        DrawStringRight(mono, new Vector2(right - 6f, y + 14f), primState, 10, primStateColor);

        // Cadence bar: charges from just-fired (empty) back to full = READY. Green when ready and
        // affordable, cyan while charging, the gate's own tone while resource-blocked (a dry gun is
        // dry whether or not its cooldown has finished). The pool it draws on rides the same line,
        // right-aligned — ammo if it costs ammo, else energy if it costs energy (an ER Nanite-style
        // gun); neither for a free-firing weapon.
        DrawString(mono, new Vector2(left + 8f, y + 33f), "CYCLE", HorizontalAlignment.Left, -1, 9, DesignTokens.TextDim);
        var pbar = new Rect2(left + 44f, y + 27f, primRect.Size.X - 44f - 10f, 5f);
        DrawBar(
            pbar,
            readyFrac,
            primBlock != GateBlock.None ? primStateColor
                : ready ? DesignTokens.Ok
                : DesignTokens.TeamAccent
        );
        if (primary.AmmoPerShot > 0)
            DrawStringRight(mono, new Vector2(right - 6f, y + 33f), $"{local.Ammo}", 9, DesignTokens.Data);
        else if (primary.EnergyPerShot > 0f)
            DrawStringRight(mono, new Vector2(right - 6f, y + 33f), $"{local.Energy:0}", 9, DesignTokens.Data);
        y += PrimaryH + RowGap;

        // ---- Secondary rows (launcher + any extra guns) ----
        int slot = 2;
        for (int i = 0; i < _weapons.Count; i++)
        {
            if (i == primaryIdx)
                continue;
            DrawSecondaryRow(_weapons[i], slot++, left, right, y, mono, local);
            y += SecRowH;
        }

        // ---- Ammo row: the shared magazine, only when something aboard actually spends it ----
        if (local.ShowAmmo)
        {
            DrawAmmoRow(local, left, right, y, mono);
            y += SecRowH;
        }

        // ---- Dispenser rows (chaff [C] / mine [B] / probe [G]), keyed to their hotkeys ----
        if (chaffDisp != null)
        {
            DrawDispenserRow("C", chaffDisp, _net.LocalChaffAmmo, _net.LocalChaffLoadTick, left, right, y, mono);
            y += SecRowH;
        }
        if (mineDisp != null)
        {
            DrawDispenserRow("B", mineDisp, _net.LocalMineAmmo, _net.LocalMineLoadTick, left, right, y, mono);
            y += SecRowH;
        }
        if (probeDisp != null)
        {
            DrawDispenserRow("G", probeDisp, _net.LocalProbeAmmo, _net.LocalProbeLoadTick, left, right, y, mono);
            y += SecRowH;
        }

        // ---- Hold rows: salvage this hull carries but can't use (inert dead weight) ----
        int holdCap = _defs.TryGetShipDef(cls, out var shipDef) ? shipDef.CargoCapacity : 0;
        for (int i = 0; i < hold.Count; i++)
        {
            var (kind, itemId, count) = hold[i];
            DrawHoldRow(kind, itemId, count, i == 0 ? holdCap : -1, left, right, y, mono);
            y += SecRowH;
        }
    }

    // One AMMO row: the ship's shared magazine — every ammo-costing gun (pilot barrels AND this
    // hull's turret stations) draws on it, so it earns its own row rather than repeating on each gun
    // row. Modelled on DrawDispenserRow: pool count, pack pips (packs still holding a charge, all
    // shown filled — a pack ridden dry no longer counts), LOADING with the load line while a charge
    // is inbound, EMPTY when the mag and every pack are dry. Own-hull PREDICTED state (AmmoLoading is
    // pilot-only on HudSubject — a gunner's row always reads NO AMMO instead of LOADING mid-load; see
    // HudSubject.GateBlockFor).
    private void DrawAmmoRow(in HudSubject local, float left, float right, float y, Font mono)
    {
        float mid = y + SecRowH * 0.5f;
        DrawString(mono, new Vector2(left, mid + 4f), "[A]", HorizontalAlignment.Left, -1, 10, DesignTokens.TextDim);

        bool loading = local.AmmoLoading;
        bool empty = !loading && local.Ammo <= 0 && local.AmmoPacks <= 0;
        (string txt, Color col) =
            empty ? ("EMPTY", DesignTokens.TextDim)
            : loading ? ("LOADING", DesignTokens.Warn)
            : local.Ammo <= 0 ? ("NO AMMO", DesignTokens.Danger)
            : ("READY", DesignTokens.Ok);
        DrawStringRight(mono, new Vector2(right, mid + 4f), txt, 10, col);
        if (loading)
            DrawLoadLine(left, right, y, local.AmmoLoadFrac);

        string countTxt = local.Ammo.ToString();
        float countRight = right - MonoWidth(mono, txt, 10) - 10f;
        DrawStringRight(
            mono,
            new Vector2(countRight, mid + 4f),
            countTxt,
            10,
            local.Ammo <= 0 ? DesignTokens.TextDim : DesignTokens.Data
        );

        float pipsRight = countRight - MonoWidth(mono, countTxt, 10) - 10f;
        float clusterLeft = DrawPips(pipsRight, mid, local.AmmoPacks, System.Math.Max(local.AmmoPacks, 1));

        float nameX = left + 26f;
        DrawString(
            UiFonts.Saira,
            new Vector2(nameX, mid + 4f),
            "AMMO",
            HorizontalAlignment.Left,
            Mathf.Max(24f, clusterLeft - 8f - nameX),
            12,
            DesignTokens.Text2
        );
    }

    // One HOLD row: "HOLD  NAME ×N  INERT" (the first row's label also carries "n/cap"). Whatever
    // the hull salvaged but couldn't equip rides along as cargo — a gun with no free mount, rounds
    // for a rack it doesn't fly, a pack it had no room for. It re-drops on death, but no key fires
    // it, so the row carries no hotkey hint, no pips and no cadence bar. Dim throughout (TextDim/
    // Text2): it is inventory the pilot should notice, never a weapon they might reach for.
    private void DrawHoldRow(
        byte kind,
        uint itemId,
        byte count,
        int capForLabel,
        float left,
        float right,
        float y,
        Font mono
    )
    {
        float mid = y + SecRowH * 0.5f;
        string label = capForLabel > 0 ? $"HOLD {Mathf.Min(_localHoldCount, capForLabel)}/{capForLabel}" : "HOLD";
        DrawString(mono, new Vector2(left, mid + 4f), label, HorizontalAlignment.Left, -1, 9, DesignTokens.TextDim);

        const string state = "INERT";
        DrawStringRight(mono, new Vector2(right, mid + 4f), state, 10, DesignTokens.TextDim);

        // The def names the item: the gun / the rack the rounds belong to / the cargo line. A def
        // that hasn't streamed (or one retired from the catalog) still gets a readable row.
        string name = kind switch
        {
            1 => _defs.GetCargoItem(itemId)?.Name is { Length: > 0 } cn ? cn : "Cargo",
            2 => _defs.GetWeapon(itemId)?.Name is { Length: > 0 } rn ? rn : "Missiles",
            _ => _defs.GetWeapon(itemId)?.Name is { Length: > 0 } wn ? wn : "Part",
        };
        string text = kind == 0 ? name : $"{name} ×{count}";
        float nameX = left + (capForLabel > 0 ? MonoWidth(mono, label, 9) + 8f : 26f);
        float clusterLeft = right - MonoWidth(mono, state, 10) - 10f;
        DrawString(
            UiFonts.Saira,
            new Vector2(nameX, mid + 4f),
            text.ToUpperInvariant(),
            HorizontalAlignment.Left,
            Mathf.Max(24f, clusterLeft - 8f - nameX),
            12,
            DesignTokens.Text2
        );
    }

    // The chaff/mine dispenser WeaponDef the local ship carries, or null if it carries none of that
    // kind. Dispensers aren't hardpoint-mounted (not in WeaponSlots): the class's default hold names
    // one (shown EMPTY once spent), but live ammo alone also earns the row — the spawned hold can
    // differ from the default (e.g. decoys added to a scout in the hangar), and the authoritative
    // per-kind count is all the wire carries.
    private WeaponDef? DispenserFor(byte classId, WeaponKind kind, int liveAmmo)
    {
        if (_defs.TryGetShipDef(classId, out var def) && def.DefaultCargo is not null)
            foreach (var load in def.DefaultCargo)
                if (_defs.DispenserForCargo(load.CargoId) is WeaponDef w && w.Kind == kind)
                    return w;
        if (liveAmmo > 0)
            foreach (var w in _defs.AllWeapons())
                if (w.Kind == kind)
                    return w;
        return null;
    }

    // The researched tier's display name for a dispenser row. Cargo stays one tier-neutral item per
    // line (the def found by CargoId is always tier 1) while research upgrades what actually fires —
    // Simulation.SeedDispenserAmmo applies the same shared rule server-side — so the row names the
    // LIVE tier. The pack/ammo math stays on the tier-1 def (it owns the CargoId). The hangar's cargo
    // hold names its rows the same way (ShipLoadout.Hangar), both via DefRegistry.MigrateWeaponTier.
    private string MigratedDispenserName(WeaponDef disp) => MigratedDispenser(disp).Name;

    // The tier that actually fires — the def whose cadence/load-time the server gates on.
    private WeaponDef MigratedDispenser(WeaponDef disp) =>
        _defs.GetWeapon(_defs.MigrateWeaponTier(disp.WeaponId, _net.MyTeam, _world)) ?? disp;

    // Load-from-hold progress for a cargo-fed launcher/dispenser: 0 just after a charge was spent,
    // 1 once the slot is usable again. `spentTick` is the SERVER tick of the spend, derived by
    // GameNetClient from the ammo-byte edge (0 = nothing spent this sortie), and the window is the
    // very rule the sim gates on — FireCadence.LoadIntervalTicks — so the bar can't promise a shot
    // the server will refuse.
    private float LoadFrac(WeaponDef live, uint spentTick)
    {
        uint window = FireCadence.LoadIntervalTicks(live.FireIntervalTicks, live.ReloadTicks);
        if (spentTick == 0 || window == 0)
            return 1f;
        uint now = _world.ServerTick;
        return now <= spentTick ? 0f : Mathf.Clamp((now - spentTick) / (float)window, 0f, 1f);
    }

    // Is the wait dominated by pulling the next charge out of the hold, or by the launcher's own
    // cadence? Only the former earns the RELOADING label (an author who leaves load-time at 0 keeps
    // the old CYCLING readout verbatim).
    private static string WaitLabel(WeaponDef live) => live.ReloadTicks > live.FireIntervalTicks ? "RELOADING" : "CYCLING";

    // Thin progress line along the row's bottom edge — the reload readout for the compact secondary/
    // dispenser rows, which have no room for the primary slot's full CYCLE bar.
    private void DrawLoadLine(float left, float right, float y, float frac) =>
        DrawBar(new Rect2(left, y + SecRowH - 3f, right - left, 2f), frac, DesignTokens.Warn);

    // One dispenser row: "[key]  NAME  <pack-pips>  NN  READY/EMPTY". `ammo` is the local ship's
    // authoritative TOTAL charge count (LocalChaffAmmo / LocalMineAmmo); dispensers are loaded in
    // packs of `ChargesPerPack`, so the pips show PACKS still holding a charge (bounded, readable)
    // and the NN number carries the exact remaining charges.
    private void DrawDispenserRow(
        string keyHint,
        WeaponDef disp,
        int ammo,
        uint spentTick,
        float left,
        float right,
        float y,
        Font mono
    )
    {
        float mid = y + SecRowH * 0.5f;
        DrawString(
            mono,
            new Vector2(left, mid + 4f),
            $"[{keyHint}]",
            HorizontalAlignment.Left,
            -1,
            10,
            DesignTokens.TextDim
        );

        int packSize = _defs.GetCargoItem(disp.CargoId)?.ChargesPerPack ?? 1;
        if (packSize < 1)
            packSize = 1;
        int packs = (ammo + packSize - 1) / packSize; // ceil — packs still holding at least one charge

        // A spent charge takes the live tier's load time to come out of the hold — until then the
        // dispenser is gated server-side, so the row says so (and shows how far along it is).
        WeaponDef live = MigratedDispenser(disp);
        float loadFrac = LoadFrac(live, spentTick);
        (string txt, Color col) =
            ammo == 0 ? ("EMPTY", DesignTokens.TextDim)
            : loadFrac < 1f ? (WaitLabel(live), DesignTokens.Warn)
            : ("READY", DesignTokens.Ok);
        DrawStringRight(mono, new Vector2(right, mid + 4f), txt, 10, col);
        if (ammo > 0 && loadFrac < 1f)
            DrawLoadLine(left, right, y, loadFrac);

        // Exact remaining charges, just left of the state tag.
        float countRight = right - MonoWidth(mono, txt, 10) - 10f;
        string countTxt = ammo.ToString();
        DrawStringRight(
            mono,
            new Vector2(countRight, mid + 4f),
            countTxt,
            10,
            ammo == 0 ? DesignTokens.TextDim : DesignTokens.Data
        );

        float pipsRight = countRight - MonoWidth(mono, countTxt, 10) - 10f;
        float clusterLeft = DrawPips(pipsRight, mid, packs, System.Math.Max(packs, 1));

        float nameX = left + 26f;
        DrawString(
            UiFonts.Saira,
            new Vector2(nameX, mid + 4f),
            MigratedDispenserName(disp).ToUpperInvariant(),
            HorizontalAlignment.Left,
            Mathf.Max(24f, clusterLeft - 8f - nameX),
            12,
            DesignTokens.Text2
        );
    }

    // One secondary weapon row: "[n]  NAME  <pips|bar>  STATE".
    private void DrawSecondaryRow(WeaponDef w, int slot, float left, float right, float y, Font mono, in HudSubject local)
    {
        float mid = y + SecRowH * 0.5f;
        DrawString(mono, new Vector2(left, mid + 4f), $"[{slot}]", HorizontalAlignment.Left, -1, 10, DesignTokens.TextDim);

        // Draw the right-hand cluster first (state tag + pips/bar) so the name can be clipped to
        // end just before whatever the cluster's leftmost element is — no overlap at any mag size.
        float clusterLeft;
        if (w.Kind == WeaponKind.Missile)
        {
            // Ammo (pips) + authoritative lock state, from the local ship's snapshot.
            (bool locked, int prog) = DecodeLockState(_net.LocalLockState);
            int ammo = _net.LocalMissileAmmo;
            byte full = _defs.TryGetShipDef(local.ClassId, out ShipClassDef hull) ? hull.MagazineOf(w) : w.MagazineSize;
            int mag = System.Math.Max(full, (byte)ammo);

            (string txt, Color col, bool pulse) = LauncherStatus(ammo, locked, prog);
            // Loading the next round out of the rack outranks the lock readout: the tube is empty,
            // so a completed lock still can't launch until the charge is in.
            float loadFrac = LoadFrac(w, _net.LocalMissileLoadTick);
            if (ammo > 0 && loadFrac < 1f)
            {
                (txt, col, pulse) = (WaitLabel(w), DesignTokens.Warn, false);
                DrawLoadLine(left, right, y, loadFrac);
            }
            DrawStringRight(mono, new Vector2(right, mid + 4f), txt, 10, pulse ? Pulsed(col) : col);

            float pipsRight = right - MonoWidth(mono, txt, 10) - 10f;
            clusterLeft = DrawPips(pipsRight, mid, ammo, mag);
        }
        else
        {
            // Extra gun mount: its own cadence bar (rare — most hulls carry a single gun), gated by
            // the same resource check as the primary slot.
            float frac = BoltReadyFrac(local, w);
            bool ready = frac >= 1f;
            GateBlock block = local.GateBlockFor(w);
            (string txt, Color col) = GateStateText(block, ready);
            DrawStringRight(mono, new Vector2(right, mid + 4f), txt, 10, col);
            float barLeft = right - MonoWidth(mono, txt, 10) - 8f - 56f;
            DrawBar(
                new Rect2(barLeft, mid - 2f, 56f, 4f),
                frac,
                block != GateBlock.None ? col
                    : ready ? DesignTokens.Ok
                    : DesignTokens.TeamAccent
            );
            clusterLeft = barLeft;
        }

        float nameX = left + 26f;
        DrawString(
            UiFonts.Saira,
            new Vector2(nameX, mid + 4f),
            w.Name.ToUpperInvariant(),
            HorizontalAlignment.Left,
            Mathf.Max(24f, clusterLeft - 8f - nameX),
            12,
            DesignTokens.Text2
        );
    }

    // Right-aligned header cue: the launcher's state if the hull carries one, else a guns-armed tag.
    private void DrawHeaderStatus(Vector2 rightAnchor, Font mono)
    {
        WeaponDef? launcher = _weapons.Find(w => w.Kind == WeaponKind.Missile);
        string txt;
        Color col;
        bool pulse = false;
        if (launcher != null)
        {
            (bool locked, int prog) = DecodeLockState(_net.LocalLockState);
            int ammo = _net.LocalMissileAmmo;
            var (s, c, p) = LauncherStatus(ammo, locked, prog, "ARMED");
            txt = "● " + s;
            col = c;
            pulse = p;
        }
        else
        {
            txt = "● GUNS";
            col = DesignTokens.Ok;
        }
        DrawStringRight(mono, rightAnchor, txt, 10, pulse ? Pulsed(col) : col);
    }

    // Decode the local ship's authoritative missile lock byte (bit7 = locked, bits0-6 = progress
    // 0..100). Public so TargetMarkers' lock-progress arc (a third consumer of the same wire byte)
    // shares this exact bit math instead of re-deriving it.
    public static (bool locked, int progressPct) DecodeLockState(byte ls) => ((ls & 0x80) != 0, ls & 0x7F);

    // The launcher's EMPTY / LOCKED / LOCK n% / <ready> status tuple, shared by the secondary-row
    // and header readouts. `readyText` differs between them (plain "READY" for the row, "ARMED"
    // for the header's more general armed-and-ready cue) — text/color/pulse are otherwise identical.
    private static (string text, Color color, bool pulse) LauncherStatus(
        int ammo,
        bool locked,
        int prog,
        string readyText = "READY"
    ) =>
        ammo == 0 ? ("EMPTY", DesignTokens.TextDim, false)
        : locked ? ("LOCKED", DesignTokens.Danger, true)
        : prog > 0 ? ($"LOCK {prog}%", DesignTokens.Warn, false)
        : (readyText, DesignTokens.Ok, false);

    // A bolt gun's state tag + colour: the resource gate outranks cadence — a dry or loading gun says
    // so even mid-cycle — and cadence supplies READY/CYCLING once the gate is clear. Shared by the
    // primary slot and every secondary bolt-gun row so the two can never disagree about a mount.
    private static (string Text, Color Color) GateStateText(GateBlock block, bool cadenceReady) =>
        block switch
        {
            GateBlock.NoEnergy => ("NO ENRG", DesignTokens.Danger),
            GateBlock.NoAmmo => ("NO AMMO", DesignTokens.Danger),
            GateBlock.Loading => ("LOADING", DesignTokens.Warn),
            _ => cadenceReady ? ("READY", DesignTokens.Ok) : ("CYCLING", DesignTokens.Warn),
        };

    // Fire-cadence readiness for a bolt gun, 0..1 (1 = READY). Mirrors the fire gate the SIM will
    // apply, in the seat's own prediction-tick space: the pilot's per-mount gate (mixed loadouts cool
    // down independently, so read THIS weapon's latest fire tick), or the gunner's single station
    // cadence. Before any def loads (FireIntervalTicks 0) or before the first shot, it reads ready.
    private static float BoltReadyFrac(in HudSubject local, WeaponDef gun)
    {
        if (gun.FireIntervalTicks == 0)
            return 1f;
        (uint now, uint last) = local.Pilot is { } pilot
            ? (pilot.ClientTick, pilot.LastFireTickFor(gun.WeaponId))
            : (TurretController.PredTick, TurretController.LastFireTick);
        uint elapsed = now >= last ? now - last : 0u;
        return Mathf.Clamp((float)elapsed / gun.FireIntervalTicks, 0f, 1f);
    }

    // Magazine as a row of diamond pips: filled up to `ammo`, hollow to `mag`, capped at MaxPips so a
    // large torpedo magazine (or a big missile rack) never overruns the row — the state text carries
    // the exact count. Pips are laid out right-to-left ending at `rightX`.
    private const int MaxPips = 6;

    private float DrawPips(float rightX, float midY, int ammo, int mag)
    {
        int shown = System.Math.Min(mag, MaxPips);
        if (shown <= 0)
            return rightX;
        const float pip = 6f,
            gap = 4f;
        float x = rightX - shown * (pip + gap) + gap;
        for (int i = 0; i < shown; i++)
        {
            var c = new Vector2(x + i * (pip + gap) + pip * 0.5f, midY);
            if (i < ammo)
                UiDraw.Diamond(this, c, pip * 0.5f, DesignTokens.Danger);
            else
                DrawPipOutline(c, pip, DesignTokens.TextDim);
        }
        return x; // leftmost pip edge, so the name clips before it
    }

    // Hollow diamond outline (spent round), drawn as a 4-point polyline.
    private void DrawPipOutline(Vector2 c, float size, Color color)
    {
        float r = size * 0.5f;
        var pts = new Vector2[]
        {
            c + new Vector2(0f, -r),
            c + new Vector2(r, 0f),
            c + new Vector2(0f, r),
            c + new Vector2(-r, 0f),
            c + new Vector2(0f, -r),
        };
        DrawPolyline(pts, color, 1f, true);
    }

    private void DrawBar(Rect2 r, float frac, Color fill)
    {
        DrawRect(r, DesignTokens.BorderLo);
        if (frac > 0f)
            DrawRect(new Rect2(r.Position, new Vector2(r.Size.X * frac, r.Size.Y)), fill);
    }

    // DrawString that ends AT `rightAnchor.X` (right-aligned), used for state tags along the panel edge.
    private void DrawStringRight(Font font, Vector2 rightAnchor, string text, int size, Color color)
    {
        float w = font.GetStringSize(text, HorizontalAlignment.Left, -1, size).X;
        DrawString(font, new Vector2(rightAnchor.X - w, rightAnchor.Y), text, HorizontalAlignment.Left, -1, size, color);
    }

    private static float MonoWidth(Font font, string text, int size) =>
        font.GetStringSize(text, HorizontalAlignment.Left, -1, size).X;

    // The design's saPulse: dip alpha on a ~0.7s cycle for LOCKED cues.
    private Color Pulsed(Color c)
    {
        float a = 0.55f + 0.45f * (0.5f + 0.5f * Mathf.Sin((float)_t * 8f));
        return new Color(c, a);
    }
}
