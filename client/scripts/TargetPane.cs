using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// The target display at the bottom center: a zoomed 3D render of the focused target between two arcs, with its name on
// top and what there is to know about it in a column on each side. The model is seen along the line of sight from YOUR
// HULL with your screen's up, so it shows the target as it sits on screen, but yawing or pitching your own ship leaves
// it still; it turns when the target does, as you move round it, or as you roll.
//   • SHIP     — pilot and class; armor and shield; speed, range, closing speed; missile lock, or that it is in range.
//   • BASE     — station and owner; armor and shield; whether YOUR hull may dock there, or can capture it, or the
//                siege lock; range and time to arrive.
//   • ASTEROID — resource; the He3 left in it (else the stations your team could raise on it); miners working it;
//                range and time to arrive.
//
// Opens while anything is Tab-focused (TargetMarkers.FocusedId); no focus or the F3 overview leaves it
// hidden. Pure overlay: reads the world's nodes/rows and the HUD subject each frame, never touches
// authoritative state. Created and wired up by the Hud.
//
// The model is a see-through hologram (Hologram) in its team's color, or a rock's in the color of its resource.
//
// The render is a private SubViewport WORLD (the LoadoutPreview idiom): only the target's model lives
// there, so nothing from the sector leaks in, and it renders only while the pane is open.
public partial class TargetPane : Control
{
    private const float ArcRadius = 130f;
    private const float ArcHalfDeg = 25f; // each arc's reach above and below the middle
    private const float ColumnGap = 10f; // from the display to the text beside it
    private const float NameMaxW = 340f;

    // The text rows' baselines and the 3D view, inside the display at its full size (HudLayout.TargetSize).
    private const float NameY = 24f,
        StatusY = 80f, // room for the lock's bar under it
        FirstY = 112f,
        SecondY = 136f,
        ThirdY = 160f,
        ZoomY = 204f;
    private static readonly Rect2 ModelView = new(30f, 46f, 220f, 150f);
    private const float SubFov = 30f; // deg — narrow, so the target reads flat and large
    private const float FillFrac = 0.92f; // share of the view the model's longest extent spans

    private WorldRenderer _world = null!;
    private Camera3D _mainCam = null!;
    private GameNetClient _net = null!;
    private DefRegistry _defs = null!;
    private MarkerDraw _mk = null!; // the rock-class glyphs, shared with the world markers

    private TextureRect _box = null!;
    private SubViewport _vp = null!;
    private Camera3D _cam = null!;
    private Node3D _pivot = null!; // carries the relative orientation; the model sits under it
    private Node3D? _model;
    private MeshInstance3D? _rockMesh; // an asteroid preview's mesh — its scale follows the mining shrink
    private (TargetKind Kind, ulong Id, int Variant, bool HasDef, byte Team)? _modelKey;
    private float _camDist = 10f;
    private Aabb _aabb; // the built model's local mesh box (centre + extents)
    private const float FitEase = 6f; // 1/s — how quickly the auto-fit zoom follows a change of aspect
    private bool _open;

    private Basis _sightFrame = Basis.Identity; // last good SightFrame, held through its degenerate cases

    private enum TargetKind
    {
        Ship,
        Base,
        Rock,
    }

    // The focused target as this frame sees it. Node is the entity's world node (its pose drives the
    // preview's orientation); Id is the raw base/rock id (0 for a ship). Ship/Rock carry their live
    // objects; TypeId/HealthFrac are a base's.
    private readonly record struct Focus(
        TargetKind Kind,
        Node3D Node,
        ulong Id,
        byte Team,
        RemoteShip? Ship = null,
        byte TypeId = 0,
        float HealthFrac = 1f,
        float ShieldFrac = 1f,
        bool ShieldDown = false,
        Asteroid? Rock = null
    );

    private Focus? _focus;
    private HudSubject? _subject;

    // Scratch for the asteroid SITE row's station names (read immediately, never retained).
    private readonly List<string> _siteNames = new();

    public void Init(WorldRenderer world, Camera3D mainCam, GameNetClient net, DefRegistry defs)
    {
        _world = world;
        _mainCam = mainCam;
        _net = net;
        _defs = defs;
        _mk = new MarkerDraw(this);
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore; // never eat clicks meant for the game
        UiFonts.EnsureLoaded(); // custom-draw node reads fonts directly, not via a Theme
        Visible = false;

        _vp = new SubViewport
        {
            OwnWorld3D = true,
            World3D = new World3D(),
            TransparentBg = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
            Msaa3D = GetTree().Root.Msaa3D, // another setting would compile every pipeline again
            GuiDisableInput = true,
        };
        AddChild(_vp);
        // Not a SubViewportContainer: that renders at UI size, so a UI scale above 100% would blur the picture.
        _box = new TextureRect
        {
            Texture = _vp.GetTexture(),
            Material = Hologram.OverScene,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_box);

        _cam = new Camera3D { Fov = SubFov };
        _vp.AddChild(_cam);

        _pivot = new Node3D { Name = "Pivot" };
        _vp.AddChild(_pivot);
    }

    // Where the display is right now, for the shading behind it; null while it is closed.
    public Rect2? ShownRect => _open ? PanelRect() : null;

    public override void _Process(double delta)
    {
        _subject = HudSubject.Resolve(_world, _defs);
        _focus = _subject is null ? null : ResolveFocus();
        bool show = _focus != null && !SectorOverview.Active;
        Visible = show;
        if (show != _open)
        {
            _open = show;
            _vp.RenderTargetUpdateMode = show ? SubViewport.UpdateMode.Always : SubViewport.UpdateMode.Disabled;
        }
        if (_focus is not { } f || _subject is not { } me)
            return;

        Rect2 at = PanelRect();
        _box.Position = at.Position + ModelView.Position * Scaled(at);
        _box.Size = ModelView.Size * Scaled(at);
        var pixels = (Vector2I)(_box.Size * UserPrefs.AppliedUiScale * Hologram.Oversample).Ceil();
        if (_vp.Size != pixels)
            _vp.Size = pixels;

        // The sub camera sits at +Z looking down −Z with an identity basis, so turning the model by
        // (sight⁻¹ · target) shows it as it faces us down the line of sight. Orthonormalized strips a rock
        // node's scale — the preview mesh carries that itself.
        Basis sight = SightFrame(me.Origin, f.Node.GlobalPosition);
        _pivot.Basis = (sight.Transposed() * f.Node.GlobalBasis).Orthonormalized();
        EnsureModel(f);
        SyncRockScale(f);
        _camDist = Mathf.Lerp(_camDist, FitDistance(), 1f - Mathf.Exp(-FitEase * (float)delta));
        _cam.Position = new Vector3(0f, 0f, _camDist);
        _cam.Near = Mathf.Max(0.05f, _camDist * 0.05f);
        _cam.Far = _camDist * 4f;

        QueueRedraw();
    }

    // The world frame the preview camera sees the target in: looking down the line of sight from our
    // HULL CENTRE to it, with the main camera's up — the target as it sits on screen. Not the main
    // camera's whole attitude: turning it by that spun the model through every yaw and pitch of our own
    // ship (and the chase cam swings round the hull as we turn), when on screen a turn only slides the
    // target across the view. Screen up is the only part of our attitude that matters, so rolling does
    // roll the preview — exactly as it rolls the target on screen. (Not world up: space has none, and a
    // ship flying inverted to the sector's axes saw its target upside down and end-for-end.)
    private Basis SightFrame(Vector3 eye, Vector3 target)
    {
        Vector3 los = target - eye;
        if (los.LengthSquared() < 1e-6f)
            return _sightFrame;
        Vector3 back = -los.Normalized(); // the camera's +Z points back at us
        Vector3 camUp = _mainCam.GlobalBasis.Y;
        Vector3 up = camUp - back * camUp.Dot(back);
        if (up.LengthSquared() < 1e-4f) // target straight above/below the view: keep last frame's up
            up = _sightFrame.Y - back * _sightFrame.Y.Dot(back);
        if (up.LengthSquared() < 1e-8f)
            return _sightFrame;
        up = up.Normalized();
        _sightFrame = new Basis(up.Cross(back), up, back);
        return _sightFrame;
    }

    // The focused target decoded from its FocusedId encoding (raw ship / BaseLockId / AsteroidFocusId),
    // or null when nothing is focused or its node isn't live.
    private Focus? ResolveFocus()
    {
        ulong id = TargetMarkers.FocusedId;
        if (id == 0)
            return null;
        if (GameContent.IsBaseLock(id))
        {
            ulong baseId = GameContent.BaseIdOf(id);
            return _world.Bases.Info(baseId) is { } b
                ? new Focus(
                    TargetKind.Base,
                    b.Node,
                    baseId,
                    b.Team,
                    TypeId: b.TypeId,
                    HealthFrac: b.HealthFrac,
                    ShieldFrac: b.ShieldFrac,
                    ShieldDown: b.ShieldDown
                )
                : null;
        }
        if (GameContent.IsAsteroidFocus(id))
        {
            ulong rockId = GameContent.AsteroidIdOf(id);
            return _world.Asteroids.Nodes.TryGetValue(rockId, out var rn) && _world.Asteroids.GetAsteroid(rockId) is { } row
                ? new Focus(TargetKind.Rock, rn, rockId, 0, Rock: row)
                : null;
        }
        return _world.Ships.Nodes.TryGetValue(id, out var n) && n is RemoteShip rs
            ? new Focus(TargetKind.Ship, rs, 0, rs.Team, Ship: rs)
            : null;
    }

    // (Re)build the previewed model when the target's kind/class/team changes, or when its def streams
    // in after we built a placeholder — the same loaders the world uses, so this IS the ship / station.
    // Ships and bases key on class/type (not id), so stepping between two of a kind skips the rebuild;
    // each rock carries its own mesh variant + tint, so rocks key on id.
    private void EnsureModel(in Focus f)
    {
        var key = f.Kind switch
        {
            TargetKind.Ship => (
                f.Kind,
                0UL,
                (int)f.Ship!.Class * 2 + (f.Ship.IsPod ? 1 : 0),
                _defs.TryGetShipDef((byte)f.Ship.Class, out _),
                f.Team
            ),
            TargetKind.Base => (f.Kind, 0UL, f.TypeId, _defs.GetBaseDef(f.TypeId) != null, f.Team),
            _ => (f.Kind, f.Id, 0, true, (byte)0),
        };
        if (_modelKey == key)
            return;
        _modelKey = key;
        _model?.QueueFree();
        _rockMesh = null;

        var mat = new StandardMaterial3D(); // for a hull without a model; the hologram covers it
        _model = f.Kind switch
        {
            TargetKind.Base => BaseModelLoader.Build(_defs, f.TypeId, f.Team, mat, out _),
            TargetKind.Rock => BuildRock(f.Node),
            _ => ShipModelLoader.Build(_defs, f.Ship!.Class, f.Ship.IsPod, mat),
        };
        foreach (Node child in _model.GetChildren())
            if (child is BaseBeacon) // no blinking lights on a hologram
                child.Free();
        Hologram.Apply(_model, IdentityColor(f));
        _pivot.AddChild(_model);
        Recentre();
        _camDist = FitDistance(); // snap on a new model; eased per frame after
    }

    // A rock's preview shares the world node's mesh + material overrides (its class variant and the
    // regolith tint), under a container so the AABB walk sees the mesh's scale.
    private Node3D BuildRock(Node3D worldNode)
    {
        var root = new Node3D { Name = "RockModel" };
        if (worldNode is MeshInstance3D src)
        {
            _rockMesh = new MeshInstance3D
            {
                Mesh = src.Mesh,
                MaterialOverride = src.MaterialOverride,
                Scale = src.Scale,
            };
            for (int i = 0; i < src.GetSurfaceOverrideMaterialCount(); i++)
                _rockMesh.SetSurfaceOverrideMaterial(i, src.GetSurfaceOverrideMaterial(i));
            root.AddChild(_rockMesh);
        }
        return root;
    }

    // A mined rock eases its world scale down (AsteroidRenderer.Tick); follow it so the preview's size
    // caption and magnification stay true to the live rock.
    private void SyncRockScale(in Focus f)
    {
        if (_rockMesh is null || f.Node is not MeshInstance3D src || _rockMesh.Scale == src.Scale)
            return;
        _rockMesh.Scale = src.Scale;
        Recentre();
    }

    // Rotate about the model's VISUAL centre (the mesh box), not its pivot, so the auto-fit keeps it
    // centred in the view at every attitude.
    private void Recentre()
    {
        _aabb = GlbLoader.MeshLocalAabb(_model!);
        if (_aabb.Size == Vector3.Zero)
            _aabb = new Aabb(
                Vector3.One * -ShipModelLoader.DefaultModelLength * 0.5f,
                Vector3.One * ShipModelLoader.DefaultModelLength
            );
        _model!.Position = -_aabb.GetCenter();
    }

    // Camera distance that fits the model's box, AS CURRENTLY TURNED, into FillFrac of the view — so a
    // nose-on hull zooms in as far as a broadside one ("zoomed in" at every aspect).
    private float FitDistance()
    {
        Basis b = _pivot.Basis;
        Vector3 half = _aabb.Size * 0.5f;
        float maxX = 0f,
            maxY = 0f,
            maxZ = 0f;
        for (int i = 0; i < 8; i++)
        {
            Vector3 corner = new(
                (i & 1) == 0 ? -half.X : half.X,
                (i & 2) == 0 ? -half.Y : half.Y,
                (i & 4) == 0 ? -half.Z : half.Z
            );
            Vector3 p = b * corner;
            maxX = Mathf.Max(maxX, Mathf.Abs(p.X));
            maxY = Mathf.Max(maxY, Mathf.Abs(p.Y));
            maxZ = Mathf.Max(maxZ, p.Z);
        }
        float aspect = _box.Size.Y > 0f ? _box.Size.X / _box.Size.Y : 1f;
        float tanHalf = Mathf.Tan(Mathf.DegToRad(SubFov) * 0.5f); // Camera3D keeps HEIGHT: SubFov is vertical
        float need = Mathf.Max(maxY, maxX / aspect);
        return need / (tanHalf * FillFrac) + maxZ;
    }

    private Rect2 PanelRect()
    {
        Vector2 view = GetViewportRect().Size;
        return ZoomView.Active ? HudLayout.TargetAside(view) : HudLayout.Target(view);
    }

    // The hologram's color: the team's for a ship or base, the resource's for a rock that has one.
    private static Color IdentityColor(in Focus f) =>
        f.Kind != TargetKind.Rock ? DesignTokens.FactionText(f.Team)
        : TargetMarkers.IsSpecialRock(f.Rock!.RockClass) ? MarkerDraw.RockGlyphColor(f.Rock.RockClass)
        : DesignTokens.HudDim;

    public override void _Draw()
    {
        if (_focus is not { } f || _subject is not { } me)
            return;
        Rect2 at = PanelRect();
        bool enemy = f.Kind != TargetKind.Rock && f.Team != ShipRenderer.ShipTeamOf(me.Node);
        switch (f.Kind)
        {
            case TargetKind.Ship:
                DrawShip(at, f.Ship!, me, enemy);
                break;
            case TargetKind.Base:
                DrawBase(at, f, me, enemy);
                break;
            default:
                DrawRock(at, f, me);
                break;
        }
        DrawZoom(at, f);
    }

    private void DrawShip(Rect2 at, RemoteShip t, in HudSubject me, bool enemy)
    {
        DrawName(at, NameOf(t, _defs), HullOf(t, _defs), DesignTokens.FactionText(t.Team));
        // The maxima stream with the class: nothing to show before that.
        if (t.MaxHealth > 0f)
            DrawCondition(at, t.Health / t.MaxHealth, t.MaxShield > 0f ? t.Shield / t.MaxShield : null);
        else
            Left(at, FirstY, "Waiting for ship data", DesignTokens.HudDim);

        Vector3 toMe = me.Origin - t.GlobalPosition;
        if (toMe.LengthSquared() > 1e-6f)
        {
            // Between its nose and the line to us: 0° is pointed straight at us.
            float deg = Mathf.RadToDeg(t.GlobalBasis.Z.Normalized().AngleTo(toMe.Normalized()));
            string side =
                deg <= 45f ? "Nose on"
                : deg >= 135f ? "Tail on"
                : "Side on";
            Right(at, StatusY, $"{side} {deg:0}°", DesignTokens.HudDim);
        }
        LeftReading(at, SecondY, $"{t.Velocity.Length():0} u/s", "Speed", DesignTokens.HudDim);
        float? range = DrawRange(at, t.GlobalPosition, t.Velocity, me, surface: null);

        // A gunner has no launcher, and the server takes no lock on a friend (TargetMarkers.WireLockId).
        if (enemy && !(me.Pilot is not null && DrawLock(at)))
        {
            if (me.Gun is not null && range <= me.AimRange)
                Left(at, StatusY, "In range", DesignTokens.HudOk);
        }
        else if (!enemy && t.HasCloak && t.CloakLevel > 0f)
            Left(at, StatusY, $"Cloaked {HudDraw.Percent(t.CloakLevel)}", DesignTokens.HudText);
    }

    private void DrawBase(Rect2 at, in Focus f, in HudSubject me, bool enemy)
    {
        BaseDef? def = _defs.GetBaseDef(f.TypeId);
        string owner = _net.TeamNameOf(f.Team);
        if (def?.Headquarters == true)
            owner = owner.Length > 0 ? $"{owner} HQ" : "HQ";
        DrawName(at, def is { Name.Length: > 0 } ? def.Name : "Station", owner, DesignTokens.FactionText(f.Team));
        if (def is null)
        {
            Left(at, FirstY, "Waiting for station data", DesignTokens.HudDim);
            DrawRange(at, f.Node.GlobalPosition, Vector3.Zero, me, surface: 0f);
            return;
        }
        DrawCondition(at, f.HealthFrac, def.MaxShield > 0f ? f.ShieldFrac : null);
        DrawSize(at, def.Radius);
        DrawRange(at, f.Node.GlobalPosition, Vector3.Zero, me, def.Radius);

        // A friendly base: may the hull we're in dock there? An enemy one: can this hull fly in and capture it now?
        // Else the siege lock, from a hull with ordnance that hurts bases.
        if (!enemy)
        {
            bool cleared = _defs.HullMayLaunchFrom(me.ClassId, f.TypeId);
            Left(
                at,
                StatusY,
                cleared ? "You can dock here" : $"Docks only at: {_defs.LaunchMaskNames(me.ClassId).ToLowerInvariant()}",
                cleared ? DesignTokens.HudOk : DesignTokens.HudAttention
            );
        }
        else if (def.Capturable && _defs.HullCaptures(me.ClassId))
            Left(
                at,
                StatusY,
                f.ShieldDown ? "Shield down: fly in to capture" : "Shield up: can't be captured yet",
                f.ShieldDown ? DesignTokens.HudOk : DesignTokens.HudAttention
            );
        else if (me.Pilot is { } pilot && TargetMarkers.HasSiegeCapability(_defs, pilot))
            DrawLock(at);
    }

    private void DrawRock(Rect2 at, in Focus f, in HudSubject me)
    {
        Asteroid rock = f.Rock!;
        Color tint = MarkerDraw.RockGlyphColor(rock.RockClass);
        float half = DrawName(at, TargetMarkers.RockClassName(rock.RockClass), "asteroid", DesignTokens.HudText) * 0.5f;
        if (TargetMarkers.IsSpecialRock(rock.RockClass)) // the same mark as in its label out there
            _mk.RockGlyph(new Vector2(at.GetCenter().X - half - 12f, RowY(at, NameY) - 5f), rock.RockClass, 5f, tint);

        // He3 is the one to harvest. On any other class a constructor may have business.
        if (rock.RockClass == (byte)RockClass.Helium3 && rock.OreCapacity > 0f)
        {
            float ore = Mathf.Clamp(rock.OrePct / 100f, 0f, 1f);
            LeftArc(at, ore, tint);
            LeftReading(at, FirstY, HudDraw.Percent(ore), "Ore", tint);
            string left = $"{Mathf.RoundToInt(ore * rock.OreCapacity)} of {Mathf.RoundToInt(rock.OreCapacity)}";
            Left(at, SecondY, rock.OrePct <= 0 ? "Mined out" : left, DesignTokens.HudDim);
        }
        else if (SiteLabel(rock.RockClass, (byte)ShipRenderer.ShipTeamOf(me.Node)) is { Length: > 0 } sites)
        {
            Left(at, FirstY, "Building site for", DesignTokens.HudDim);
            Left(at, SecondY, sites, DesignTokens.HudText);
        }
        int miners = _world.Mining.MinersOn(f.Id);
        if (miners > 0)
            Left(at, StatusY, miners == 1 ? "1 miner at work" : $"{miners} miners at work", DesignTokens.HudText);

        float radius = rock.CurrentRadius > 0f ? rock.CurrentRadius : rock.Radius; // mining wears it down
        DrawSize(at, radius);
        DrawRange(at, f.Node.GlobalPosition, Vector3.Zero, me, radius);
    }

    // The name in its side's pale color and what it is, on one centered line. Returns the line's width.
    private float DrawName(Rect2 at, string name, string kind, Color color)
    {
        const int size = HudDraw.NameSize;
        const float gap = 7f;
        name = Fit(UiFonts.HudSemi, name, size, NameMaxW - 125f);
        float nameW = HudDraw.Width(name, size, UiFonts.HudSemi);
        float width = nameW + (kind.Length > 0 ? gap + HudDraw.Width(kind) : 0f);
        var pen = new Vector2(at.GetCenter().X - width * 0.5f, RowY(at, NameY));
        HudDraw.Text(this, pen, name, color, size, font: UiFonts.HudSemi);
        HudDraw.Text(this, pen + new Vector2(nameW + gap, 0f), kind, DesignTokens.HudText);
        return width;
    }

    private void LeftArc(Rect2 at, float value, Color color) =>
        HudDraw.ArcBlocks(
            this,
            at.GetCenter(),
            ArcRadius * Scaled(at),
            180f - ArcHalfDeg,
            180f + ArcHalfDeg,
            value,
            color,
            width: 6f
        );

    // Armor on the left, shield on the right, as in our own ring. No arc for a target without a shield.
    private void DrawCondition(Rect2 at, float armor, float? shield)
    {
        armor = Mathf.Clamp(armor, 0f, 1f);
        Color color = HudDraw.Armor(armor);
        LeftArc(at, armor, color);
        LeftReading(at, FirstY, HudDraw.Percent(armor), "Armor", color);
        if (shield is not { } s)
            return;
        HudDraw.Arc(this, at.GetCenter(), ArcRadius * Scaled(at), ArcHalfDeg, -ArcHalfDeg, s, DesignTokens.GaugeShield);
        RightReading(at, FirstY, HudDraw.Percent(s), "Shield", DesignTokens.GaugeShield);
    }

    private void DrawSize(Rect2 at, float radius)
    {
        if (radius > 0f)
            Right(at, StatusY, $"{FormatRange(radius * 2f)} u across", DesignTokens.HudDim);
    }

    // How far, and how fast that shrinks; for a target that doesn't move, the time to its SURFACE at that rate instead.
    // Null in another sector: each is its own frame, so the distance would mean nothing.
    private float? DrawRange(Rect2 at, Vector3 targetPos, Vector3 targetVel, in HudSubject me, float? surface)
    {
        if (_world.LocalSector != _world.ViewSector)
            return null;
        Vector3 rel = targetPos - me.Origin;
        float range = rel.Length();
        float closing = range > 0.001f ? -(targetVel - me.Velocity).Dot(rel / range) : 0f;
        RightReading(at, SecondY, $"{FormatRange(range)} u", "Range", DesignTokens.HudDim);
        if (surface is { } radius && closing > 0.5f)
            RightReading(at, ThirdY, FormatEta(Mathf.Max(0f, range - radius) / closing), "To arrive", DesignTokens.HudDim);
        else
            RightReading(
                at,
                ThirdY,
                $"{Mathf.Abs(closing):0} u/s",
                closing < -0.5f ? "Moving away" : "Closing",
                DesignTokens.HudDim
            );
        return range;
    }

    // Our missile lock on it while one is building or complete (the server's lock, on a ship or a base).
    private bool DrawLock(Rect2 at)
    {
        (bool locked, int progress) = WeaponsPanel.DecodeLockState(_net.LocalLockState);
        if (!locked && progress == 0)
            return false;
        const float width = 54f;
        Left(at, StatusY, locked ? "Locked" : $"Locking {progress}%", DesignTokens.HudAttention);
        var bar = new Rect2(at.Position.X - ColumnGap - width, RowY(at, StatusY) + 6f, width, 2f);
        HudDraw.Bar(this, bar, locked ? 1f : progress / 100f, DesignTokens.HudAttention);
        return true;
    }

    // How much larger the target is here than in the main view: (range / our camera distance), scaled by the two FOVs
    // and the ratio of the two views' heights.
    private void DrawZoom(Rect2 at, in Focus f)
    {
        float range = (f.Node.GlobalPosition - _mainCam.GlobalPosition).Length();
        float viewH = GetViewportRect().Size.Y;
        if (_camDist <= 0f || viewH <= 0f)
            return;
        float zoom =
            range
            / _camDist
            * Mathf.Tan(Mathf.DegToRad(_mainCam.Fov) * 0.5f)
            / Mathf.Tan(Mathf.DegToRad(SubFov) * 0.5f)
            * (_box.Size.Y / viewH);
        HudDraw.Text(
            this,
            new Vector2(at.GetCenter().X, RowY(at, ZoomY)),
            $"{zoom:0.0}×",
            DesignTokens.HudDim,
            HudDraw.SmallSize,
            HorizontalAlignment.Center
        );
    }

    // The display shrinks on a small canvas (HudLayout.Fit), its rows moving closer together.
    private static float Scaled(Rect2 at) => at.Size.X / HudLayout.TargetSize.X;

    private static float RowY(Rect2 at, float y) => at.Position.Y + y * Scaled(at);

    // The two text columns, aligned toward the display.
    private static Vector2 LeftEnd(Rect2 at, float y) => new(at.Position.X - ColumnGap, RowY(at, y));

    private static Vector2 RightEnd(Rect2 at, float y) => new(at.End.X + ColumnGap, RowY(at, y));

    private void Left(Rect2 at, float y, string text, Color color) =>
        HudDraw.Text(this, LeftEnd(at, y), text, color, align: HorizontalAlignment.Right);

    private void Right(Rect2 at, float y, string text, Color color) => HudDraw.Text(this, RightEnd(at, y), text, color);

    private void LeftReading(Rect2 at, float y, string number, string name, Color color) =>
        HudDraw.Reading(this, LeftEnd(at, y), number, name, color, rightAlign: true);

    private void RightReading(Rect2 at, float y, string number, string name, Color color) =>
        HudDraw.Reading(this, RightEnd(at, y), number, name, color, rightAlign: false);

    // A player's name; what a drone or pod is (they carry no roster name).
    internal static string NameOf(RemoteShip t, DefRegistry defs)
    {
        if (t.PilotName.Length > 0)
            return t.PilotName;
        return t.Kind switch
        {
            ShipKind.Miner => "Miner",
            ShipKind.Constructor => defs.IsDroneHull((byte)t.Class) ? "Drone" : "Constructor",
            ShipKind.Carrier => "Carrier drone",
            ShipKind.Pod => "Escape pod",
            _ => t.IsPig ? "AI pilot" : "Unknown pilot",
        };
    }

    // The hull's name, unless the name above already says what it is (a miner's class byte means nothing).
    private static string HullOf(RemoteShip t, DefRegistry defs) =>
        t.Kind is ShipKind.Miner or ShipKind.Pod || (t.Kind == ShipKind.Constructor && !defs.IsDroneHull((byte)t.Class)) ? ""
        : defs.TryGetShipDef((byte)t.Class, out ShipClassDef def) ? def.Name
        : "";

    // The stations `team` could raise on a rock of this class right now — the Build tab's own
    // constructible + availability tests. Unresearched ones are left out, never listed as locked (the
    // hidden-not-greyed rule). "" when there are none.
    private string SiteLabel(byte rockClass, byte team)
    {
        _siteNames.Clear();
        foreach (StationCatalogDef s in _defs.AllStationCatalog())
            if (
                s.BuildRockClass == rockClass
                && BuildTab.IsConstructible(s)
                && BuildTab.IsAvailable(_world.TeamState, team, s)
                && !_siteNames.Contains(s.Name)
            )
                _siteNames.Add(s.Name);
        return string.Join(", ", _siteNames);
    }

    // Trim to fit `maxW` px, ending in an ellipsis.
    internal static string Fit(Font font, string s, int size, float maxW)
    {
        if (font.GetStringSize(s, HorizontalAlignment.Left, -1, size).X <= maxW)
            return s;
        while (s.Length > 1 && font.GetStringSize(s + "…", HorizontalAlignment.Left, -1, size).X > maxW)
            s = s[..^1];
        return s + "…";
    }

    private static string FormatRange(float r) => r >= 10000f ? $"{r / 1000f:0.0}k" : r.ToString("N0");

    // "42s" under a minute, "3:07" under an hour; anything longer isn't an arrival worth timing.
    private static string FormatEta(float seconds)
    {
        int s = Mathf.RoundToInt(seconds);
        return s < 60 ? $"{s}s"
            : s < 3600 ? $"{s / 60}:{s % 60:00}"
            : "—";
    }
}
