using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// =====================================================================
//  ShipModelLoader.cs — CLIENT SHIP MESH + HARDPOINT LOADER (Phase-1 M4)
//
//  Builds a ship's visual node from runtime def data instead of hard-coded floats:
//    - Build(): the existing procedural placeholder silhouette (Scout cone, Fighter
//      box, Bomber slab, pod sphere) PLUS a Marker3D child per HardpointDef, named
//      HP_<Kind>_<Index>, positioned/oriented at the def's local offset/forward.
//    - AttachEngineGlow(): the EngineGlow's nozzle positions and the TeamTrail's rear
//      anchor are read from the class's MainEngine/Booster/Thruster hardpoints — the
//      same offsets Defs.cs seeds, so the FX land exactly where the deleted
//      (0,0,-2.25)/(±1.1,0,-2.75)/... constants used to put them.
//
//  Everything spatial now flows from DefRegistry (the subscribed def tables), so an
//  operator's runtime Upsert* that moves a hull's engine or weapon hardpoint is
//  reflected on the next spawn with NO client rebuild. The placeholder geometry and
//  the glow's cosmetic scale (radius/length/range/trail width) stay keyed off the
//  ship class — they're stand-in art, not authored content, until real meshes land.
//
//  GLB CONVENTION (now wired, see docs/GLB-AND-HARDPOINT-FORMAT.md §4): when a hull authors
//  `model-name` (streamed on ShipClassDef) and `res://assets/ships/<ModelName>.glb` exists it is
//  loaded in place of BuildPlaceholderMesh,
//  uniform-scaled (via GlbLoader) to the class's placeholder length so the fixed def
//  hardpoints still land on the hull, keeping its own baked PBR materials (friend/foe is
//  read from the HUD, not a hull tint). Any HP_<Kind>_<Index> node the glb author placed
//  in-mesh OVERRIDES the equivalent def-seeded marker;
//  the re-used Allegiance hulls carry none today, so the markers stand. The data contract
//  — node name = HP_<Kind>_<Index>, local +Z = the hardpoint forward — is the same either
//  way, so AttachEngineGlow and the weapon/muzzle code keep working unchanged. Turret
//  hardpoints are carried as data + markers now; turret FIRING logic is out of scope.
// =====================================================================
public static class ShipModelLoader
{
    // --- Nav-light tuning (position lights on each Light hardpoint; palette lives on BaseModelLoader) ---
    // A Light counts as a "wing" light when its lateral |X| offset is at least this fraction of the
    // widest light's — nose/tail/centreline lights fall below it and stay white.
    private const float WingLightFrac = 0.45f;

    // Ship beacons are sized off the hull silhouette length (so a Scout's aren't as big as a
    // Bomber's) and kept well under the base-beacon defaults.
    private const float BeaconMoteFactor = 0.03375f; // mote diameter = silhouette length * this
    private const float BeaconRangeFactor = 0.225f; // OmniLight reach = silhouette length * this
    private const float BeaconIntensity = 0.4f;

    // Secondary Booster nozzles burn at this fraction of the main (MainEngine/Thruster) flame,
    // which itself is sized off the hull's silhouette length in BuildEngineGlow.
    private const float BoosterGlowScale = 0.6f;

    // Meta tag on the visual hull under the "ShipModel" container (the GLB or the placeholder),
    // telling it apart from the cosmetics parented beside it (glow, trail, beacons, barrels).
    public const string HullMeta = "ship_hull";

    // Meta on the "ShipModel" container: the bare hull's box in the ship's own frame, taken before the glow,
    // trail and beacons join it.
    public const string ModelBoxMeta = "ModelBox";

    // The visual hull under a "ShipModel" container, without the cosmetics beside it.
    public static Node3D? HullOf(Node3D shipModel)
    {
        foreach (var child in shipModel.GetChildren())
            if (child is Node3D hull && hull.HasMeta(HullMeta))
                return hull;
        return null;
    }

    // Team-trail ribbon width and its behind-the-exhaust anchor gap, as fractions of the hull's
    // silhouette length (replaces the old per-class hand-tuned constants; 0.09 ≈ the fighter's
    // former 0.5 at length 5.5). The gap clears the flame plume even at full afterburner
    // stretch (~0.17 × length, see BuildEngineGlow sizing + EngineGlow.ApplyVisual baseLen).
    private const float TrailWidthFactor = 0.09f;
    private const float TrailGapFactor = 0.2f;

    // Build the ship's model node: the authored `<class>.glb` hull if one is present (else the
    // procedural placeholder for `cls`) plus a HP_ marker for every hardpoint on the class's
    // def. `mat` is the team/pig material the caller resolved. A pod ignores `cls` for its
    // silhouette and resolves its hardpoints from the reserved pod def (DefRegistry.PodClassId),
    // matching the stats/weapon path.
    //
    // The returned node is a container in the ship's UNSCALED local frame: the visual hull is a
    // child that may be independently scaled (an arbitrary-scale art asset is normalized to the
    // class silhouette), while the HP_ markers stay on the container so they sit at the def's
    // true world-unit offsets — the same frame AttachEngineGlow and PredictionController read.
    public static Node3D Build(DefRegistry defs, ShipClass cls, bool isPod, Material mat)
    {
        long probe = FrameProbe.Now();
        var root = new Node3D { Name = "ShipModel" };

        Node3D hull = LoadHull(defs, cls, isPod) ?? BuildPlaceholderMesh(cls, isPod, mat);
        hull.SetMeta(HullMeta, true); // CloakFx's shimmer overlay goes on this subtree only
        root.AddChild(hull);

        FrameProbe.Mark("...hull", probe);

        // Stash the built hull's extents for the launch-cam framing (CameraRig reads these). Measure
        // `root` (identity transform), not `hull`: MeshAabb excludes the walk-root's OWN transform,
        // so measuring hull standalone would drop its GLB normalize-scale or the Scout placeholder's
        // root-level RotationDegrees. Ship-forward is local +Z ⇒ Z is length, X is width.
        Aabb box = GlbLoader.MeshLocalAabb(root);
        Vector3 size = box.Size;
        root.SetMeta(ModelBoxMeta, box); // the shield is fitted to it
        root.SetMeta("ModelLength", size.Z);
        root.SetMeta("ModelWidth", size.X);

        FrameProbe.Mark("...box", probe);
        // A GLB that carries its own HP_ node overrides the def-seeded marker (its author placed
        // it in-mesh); otherwise the def marker stands. Either way the contract is identical.
        List<HardpointDef>? hardpoints = defs.GetHardpoints(DefId(cls, isPod));
        if (hardpoints != null)
        {
            var inMesh = GlbLoader.NamesIn(hull);
            foreach (HardpointDef hp in hardpoints)
                if (!inMesh.Contains($"HP_{hp.Kind}_{hp.Index}"))
                    root.AddChild(MakeMarker(hp));
        }

        return root;
    }

    // Load the hull's authored mesh `res://assets/ships/<ModelName>.glb` (streamed on the def) and
    // ready it: scaled to the class's placeholder length, keeping the GLB's own baked PBR materials
    // (friend/foe reads from the HUD, not a hull tint). Null when the def authored no model-name or
    // the asset is absent, so Build falls back to the procedural placeholder.
    private static Node3D? LoadHull(DefRegistry defs, ShipClass cls, bool isPod)
    {
        if (!defs.TryGetShipDef(DefId(cls, isPod), out ShipClassDef def) || def.ModelName.Length == 0)
            return null;
        Node3D? hull = GlbLoader.Load($"res://assets/ships/{def.ModelName}.glb");
        if (hull == null)
            return null;
        foreach (var part in ModelPoses.Of(def.ModelPose))
            if (hull.FindChild(part.Node, recursive: true, owned: false) is Node3D node)
                node.Transform = new Transform3D(
                    new Basis(new Quaternion(part.Rot.X, part.Rot.Y, part.Rot.Z, part.Rot.W).Normalized()),
                    new Vector3(part.Pos.X, part.Pos.Y, part.Pos.Z)
                );
        GlbLoader.NormalizeLongestAxis(hull, TargetLength(defs, cls, isPod));
        ModelPaint.Apply(hull, ModelPaint.Ships, def.Paint);
        return hull;
    }

    // Cosmetic guard for a hull that authored no model-length (or whose def hasn't arrived): keeps
    // the GLB normalize / glow sizing from collapsing to zero. Not a gameplay fallback. Internal:
    // CameraRig's launch-cam fallback and LoadoutPreview's orbit-camera framing share this exact
    // value rather than each hardcoding their own 4.5f.
    internal const float DefaultModelLength = 4.5f;

    // Longest local axis (world units) a loaded hull is uniform-scaled to — authored per hull on the
    // def (ShipClassDef.ModelLength), so the fixed def muzzle (+Z≈3) and engine nozzles (−Z≈2.25-3.4)
    // keep landing on the hull's nose/tail whatever scale the art was authored at. Also sizes the
    // engine glow and the loadout preview camera (LoadoutPreview reads the same field).
    internal static float TargetLength(DefRegistry defs, ShipClass cls, bool isPod) =>
        defs.TryGetShipDef(DefId(cls, isPod), out ShipClassDef def) && def.ModelLength > 0f
            ? def.ModelLength
            : DefaultModelLength;

    private static Color EngineTint(byte team) =>
        team switch
        {
            0 => new Color(0.5f, 0.78f, 1f),
            1 => new Color(1f, 0.62f, 0.4f),
            _ => StellarAllegiance.Ui.DesignTokens.Faction(team).Lightened(0.25f),
        };

    private static bool IsEngine(HardpointDef hp) =>
        hp.Kind is HardpointKind.MainEngine or HardpointKind.Booster or HardpointKind.Thruster;

    // The glow for a hull of `length` units with these engine hardpoints.
    public static EngineGlow CreateEngineGlow(IReadOnlyList<HardpointDef> engines, float length, byte team)
    {
        // Size the flame off the hull's silhouette length so a Scout's exhaust isn't as big
        // as a Bomber's, and keep it deliberately small relative to the hull (2026-07-24:
        // factors cut to a quarter of the originals — at capital scale the old ones read
        // as a building on fire, not an engine). AFFINE in length, not proportional:
        // play-testing pure len×factor left the scout ~30% too small while the capital sat
        // about right, so a +1u floor lifts the small end (fades to nothing at capital
        // scale) and the ×1.05 nudges the whole curve up a touch.
        float glowLen = (length + 1f) * 1.05f;
        return new EngineGlow
        {
            Name = "EngineGlow",
            Nozzles = engines.Select(hp => new Vector3(hp.OffX, hp.OffY, hp.OffZ)).ToArray(),
            NozzleScales = engines.Select(hp => hp.Kind == HardpointKind.Booster ? BoosterGlowScale : 1f).ToArray(),
            NozzleRadius = glowLen * 0.025f, // flame mouth radius
            PlumeLength = glowLen * 0.1375f, // plume length (before the afterburner stretch)
            LightRange = glowLen * 0.65f, // engine-wash light reach
            CoreColor = EngineTint(team),
        };
    }

    // Attach the dynamic engine glow + team trail, reading the nozzle/anchor positions
    // from the class's engine hardpoints. The glow node is handed back to the ship node
    // (PredictionController/RemoteShip) so it can drive throttle each frame; for the LOCAL
    // ship that throttle is the commanded value (input.Thrust), so cutting throttle kills
    // the glow at once even while the hull still drifts under residual velocity/drag.
    public static void AttachEngineGlow(Node3D shipNode, DefRegistry defs, ShipClass cls, bool isPod, byte team)
    {
        // Render stress-test (hull-only): skip glow/trail/beacons entirely so only the identical,
        // MultiMesh-able hull remains — the floor an ideal instancing pass could reach. See StressRender.
        if (StressRender.Fx == StressRender.FxMode.NoFx)
            return;

        // Everything cosmetic parents under the "ShipModel" container Build() attached, NOT the
        // ship root: that container IS the hull's external appearance, so first person hides it
        // with a single Visible flip (PredictionController.ApplyViewMode) and a future cosmetic
        // node can't miss the hide seam by landing on the root as a sibling — exactly how the
        // nose nav beacon once ended up floating in front of the cockpit camera. The container
        // is unscaled (world-unit offsets stay valid, same frame as the HP_ markers) and carries
        // the miner's cosmetic mining roll, so hull-fixed lights/exhaust ride the roll; the
        // trail's rear anchor sits on the roll axis, so it is unaffected. Root fallback only for
        // an exotic caller that never ran Build().
        Node3D visuals = shipNode.GetNodeOrNull<Node3D>("ShipModel") ?? shipNode;

        // Hot exhaust tinted toward the team hue so friend/foe still reads in a dogfight.
        Color hot = EngineTint(team);
        List<HardpointDef>? hardpoints = defs.GetHardpoints(DefId(cls, isPod));

        List<Vector3> nozzleOffsets = BuildEngineGlow();
        BuildTeamTrail(nozzleOffsets);
        BuildNavBeacons();

        // Render stress-test (NoLights): keep the additive glow/mote meshes + particles but drop the
        // per-ship real-time OmniLights — the prime suspect in a 100-ship forward+ scene — so their
        // share of the frame can be attributed against the mesh/particle cost.
        if (StressRender.Fx == StressRender.FxMode.NoLights)
            StressRender.HideLightsUnder(shipNode);

        // Collect engine nozzle offsets from the engine-class hardpoints. Across the re-used
        // Allegiance art set every hull bakes ONE stern HP_Thruster_0 as its PRIMARY nozzle
        // with HP_Booster_* as smaller secondary engines (hulls.yaml can author more), so all
        // three engine kinds glow: MainEngine/Thruster at full size, Booster shrunk by
        // BoosterGlowScale (per-nozzle scale on the shared EngineGlow). Returns the nozzle
        // offsets so BuildTeamTrail can anchor off the same cluster.
        //
        // A pod is a powered-down lifeboat — no engine glow even though its def carries an
        // engine hardpoint. It still gets the team trail below so a drifting pod stays
        // trackable. (No nozzles at all ⇒ no glow either — defensive; a def with engine
        // hardpoints always arrives before its ship spawns, see DefRegistry.)
        List<Vector3> BuildEngineGlow()
        {
            var engines = hardpoints?.Where(IsEngine).ToList() ?? [];
            if (!isPod && engines.Count > 0)
            {
                EngineGlow glow = CreateEngineGlow(engines, TargetLength(defs, cls, isPod), team);
                if (defs.TryGetShipDef((byte)cls, out ShipClassDef hull))
                {
                    glow.Hull =
                        (hull.Roles & HullRoles.Fighter) != 0 ? EngineGlow.HullSound.Small : EngineGlow.HullSound.Capital;
                    glow.TurnRateDeg = Mathf.Max(hull.RateYawDeg, hull.RatePitchDeg);
                }
                visuals.AddChild(glow);
                switch (shipNode)
                {
                    case PredictionController pc:
                        pc.AttachEngine(glow);
                        break;
                    case RemoteShip rs:
                        rs.AttachEngine(glow);
                        break;
                }
            }
            return engines.ConvertAll(hp => new Vector3(hp.OffX, hp.OffY, hp.OffZ));
        }

        // Ghostly team-coloured ribbon tracing the ship's path. Anchored at the engine
        // cluster (the average nozzle Z) so the ribbon streams off the hull's BACK, then
        // pushed further back (forward is +Z) so it starts behind the exhaust rather than
        // clipping the hull. Both the ribbon width and that gap scale with the hull's
        // silhouette length (TrailWidthFactor/TrailGapFactor), so a capital's wake reads
        // as wide as its hull deserves and a scout's stays a thread.
        void BuildTeamTrail(List<Vector3> nozzles)
        {
            float len = TargetLength(defs, cls, isPod);
            float trailZ = (nozzles.Count > 0 ? AvgZ(nozzles) : 0f) - len * TrailGapFactor;
            visuals.AddChild(
                new TeamTrail
                {
                    Name = "TeamTrail",
                    Position = new Vector3(0f, 0f, trailZ),
                    TeamColor = hot,
                    Width = len * TrailWidthFactor,
                }
            );
        }

        // A team-tinted blinking nav beacon at every Light hardpoint (GLB-derived nav lights on
        // the fighter/scout/bomber/pod meshes). Runs unconditionally — a pod skips the engine
        // flame above but still carries its own Lights and gets beacons too — and is a no-op for
        // a def with zero Light hardpoints (pre-merge defs, placeholder hulls with no model).
        // Team tint matches BaseModelLoader.MakeBeacon's palette so ship and base nav lights read
        // the same friend/foe hue. Sized off the hull's own silhouette length so a Scout's lights
        // aren't as big as a Bomber's; each BaseBeacon self-phases (GD.Randf() in _Ready), so
        // instances never blink in lockstep even though they share one Color/size here.
        // Aircraft-style position lights: the outboard wing light on the starboard side glows
        // green, the port side red, all other lights (nose/tail/centreline) white. "Wing" = a
        // Light whose lateral offset is a large fraction of the widest light's — so nose/tail
        // lights near the centreline stay white. Starboard is −X (game-forward is +Z, up is +Y,
        // so right = forward × up = Z × Y = −X); a mirrored GLB export would flip this.
        void BuildNavBeacons()
        {
            if (hardpoints != null)
            {
                float maxAbsX = 0f;
                foreach (HardpointDef hp in hardpoints)
                    if (hp.Kind == HardpointKind.Light)
                        maxAbsX = Mathf.Max(maxAbsX, Mathf.Abs(hp.OffX));

                float wingThreshold = maxAbsX * WingLightFrac;

                float len = TargetLength(defs, cls, isPod);
                int beaconIndex = 0;
                foreach (HardpointDef hp in hardpoints)
                    if (hp.Kind == HardpointKind.Light)
                    {
                        Color color = BaseModelLoader.NavWhite;
                        if (maxAbsX > 0.1f && Mathf.Abs(hp.OffX) >= wingThreshold)
                            color = hp.OffX < 0f ? BaseModelLoader.NavGreen : BaseModelLoader.NavRed;
                        visuals.AddChild(
                            new BaseBeacon
                            {
                                Name = $"Beacon_{beaconIndex++}",
                                Position = new Vector3(hp.OffX, hp.OffY, hp.OffZ),
                                Color = color,
                                MoteSize = len * BeaconMoteFactor,
                                Range = len * BeaconRangeFactor,
                                Intensity = BeaconIntensity,
                            }
                        );
                    }
            }
        }
    }

    // The def-table id a class/pod resolves to (pods sit at the reserved PodClassId).
    private static byte DefId(ShipClass cls, bool isPod) => isPod ? DefRegistry.PodClassId : (byte)cls;

    // Distinct silhouettes per class (placeholder art), all built pointing local +Z to
    // match the flight model's forward axis: the Scout a sleek cone, the Fighter a chunkier
    // box, the Bomber a long heavy slab, a pod a small round lifeboat (class ignored).
    private static MeshInstance3D BuildPlaceholderMesh(ShipClass cls, bool isPod, Material mat)
    {
        if (isPod)
            return new MeshInstance3D
            {
                Mesh = new SphereMesh
                {
                    Radius = 1.4f,
                    Height = 2.8f,
                    RadialSegments = 12,
                    Rings = 8,
                },
                MaterialOverride = mat,
            };

        if (cls == ShipClass.Fighter)
            return new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(3.6f, 1.6f, 5.5f) },
                MaterialOverride = mat,
            };

        if (cls == ShipClass.Bomber)
            return new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(4.8f, 2.2f, 7.2f) },
                MaterialOverride = mat,
            };

        return new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = 0f,
                BottomRadius = 1.4f,
                Height = 4.5f,
                RadialSegments = 12,
            },
            MaterialOverride = mat,
            RotationDegrees = new Vector3(90f, 0f, 0f), // +Y cone tip -> +Z
        };
    }

    // A positioned, oriented marker for one hardpoint: local position from the def's
    // offset, local +Z aligned with the def's forward (the game's forward convention, the
    // same axis the weapon/muzzle code rotates the hardpoint direction by).
    private static Marker3D MakeMarker(HardpointDef hp)
    {
        var pos = new Vector3(hp.OffX, hp.OffY, hp.OffZ);
        Basis basis = ModelGeom.BasisFacingZ(new Vector3(hp.DirX, hp.DirY, hp.DirZ));
        return new Marker3D { Name = $"HP_{hp.Kind}_{hp.Index}", Transform = new Transform3D(basis, pos) };
    }

    private static float AvgZ(List<Vector3> v)
    {
        float sum = 0f;
        foreach (Vector3 p in v)
            sum += p.Z;
        return sum / v.Count;
    }
}
