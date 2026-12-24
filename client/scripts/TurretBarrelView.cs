using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// The visible gun at a MANNED crew-served turret station (v42 crews slice 2): the hull's turret mesh
// (ShipClassDef.TurretModel, a common GLB in assets/parts), parked at the station's hardpoint offset
// and swung to wherever its gunner is aiming. It is the only outside cue that a hull is crewed — an
// UNMANNED station shows nothing at all, so a bristling capital reads as "these guns have people in
// them", and the barrel tracking a target is the warning a pilot gets before the bolts arrive.
//
// The turret GLB's contract: origin = the pivot, +Y = the station's zenith, +Z = barrels forward,
// pivot → muzzle = 1.0, and three nodes with their origins at the pivot: "base" (fixed to the hull)
// > "house" (turns about +Y) > "barrels" (tilts about X). The material named "team" takes the faction
// colour; the others keep their baked look.
//
// Parented to the ship's "ShipModel" container, NOT to the mesh's own HP_Turret_{i} node: the
// container is the UNSCALED world-unit frame the hardpoint offsets are authored in (an art asset is
// normalized by an arbitrary scale underneath it), and the marker's own basis points into the hull.
// Cosmetic only; it never feeds targeting or collision.
public partial class TurretBarrelView : Node3D
{
    // Barrel length as a fraction of the hull's "size unit" (model length over the baseline fighter
    // length) — a Devastator's stations read at capital scale, a bomber's stay small.
    private const float LengthPerUnit = 0.35f;
    private const string TeamMaterial = "team";

    private Vec3 _zenith;
    private Node3D? _house;
    private Node3D? _barrels;

    // Pivot-to-muzzle distance of the barrel a hull of this silhouette length gets, times the
    // station's authored size (HardpointDef.TurretSize). Shared with the
    // bolt spawns (BoltRenderer.SpawnTurretBolt, TurretController.PredictShot): a turret's tracer
    // starts at the END of the barrel it is drawn leaving, not at the pivot inside the mount.
    public static float LengthFor(float modelLength, float size) =>
        LengthPerUnit * Mathf.Max(1f, modelLength / ShipModelLoader.DefaultModelLength) * size;

    // Build the gun for one station: `model` is the hull's turret GLB, `off`/`zenith` the hardpoint's
    // ship-local offset and outward normal, `modelLength` the hull's silhouette length, `size` the
    // station's authored size multiplier, `team` its faction. A missing GLB draws no gun (GlbLoader
    // warns once); the station still fires.
    public static TurretBarrelView Create(
        string model,
        Vector3 off,
        Vector3 zenith,
        float modelLength,
        float size,
        byte team
    )
    {
        var up = new Vec3(zenith.X, zenith.Y, zenith.Z);
        var (x, y, z) = TurretAim.Frame(up);
        var view = new TurretBarrelView
        {
            Name = "TurretBarrel",
            Position = off,
            Basis = new Basis(ShipMath.ToGodot(x), ShipMath.ToGodot(y), ShipMath.ToGodot(z)),
            _zenith = up,
        };
        if (GlbLoader.Load($"res://assets/parts/{model}.glb") is { } gun)
        {
            // The mesh is one unit from pivot to muzzle, so this scale puts the tip where bolts start.
            gun.Scale = Vector3.One * LengthFor(modelLength, size);
            view.AddChild(gun);
            view._house = gun.FindChild("house", owned: false) as Node3D;
            view._barrels = gun.FindChild("barrels", owned: false) as Node3D;
            TintTeam(gun, DesignTokens.Faction(team));
        }
        view.SetAim(ShipMath.ToGodot(TurretAim.Rest(up)));
        return view;
    }

    // Swing the gun onto a SHIP-LOCAL aim (the same vector the wire carries / the local gimbal
    // produces): the house takes the turn about the zenith, the barrels the tilt off the horizon.
    public void SetAim(Vector3 shipLocalAim)
    {
        if (_house is null || _barrels is null || shipLocalAim.LengthSquared() < 1e-8f)
            return;
        var aim = new Vec3(shipLocalAim.X, shipLocalAim.Y, shipLocalAim.Z);
        var (azimuth, elevation) = TurretAim.ToGimbal(_zenith, aim);
        // Straight up the zenith there is no turn to read: keep the one the house has.
        if (elevation < TurretAim.MaxElevationRad - 1e-3f)
            _house.Rotation = new Vector3(0f, azimuth, 0f);
        _barrels.Rotation = new Vector3(-elevation, 0f, 0f); // +X tips +Z DOWN, elevation is up
    }

    // Team identity, not chrome: the faction colours are the readability-critical pair (DESIGN.md
    // keeps them out of the cyan structural accent). A little emission so the gun still reads against
    // an unlit hull face. The GLB's own material is shared by every turret, so tint a copy.
    private static void TintTeam(Node node, Color tint)
    {
        if (node is MeshInstance3D { Mesh: { } mesh } mi)
            for (int i = 0; i < mesh.GetSurfaceCount(); i++)
                if (mesh.SurfaceGetMaterial(i) is BaseMaterial3D { ResourceName: TeamMaterial } source)
                {
                    var mat = (BaseMaterial3D)source.Duplicate();
                    mat.AlbedoColor = tint.Darkened(0.45f);
                    mat.EmissionEnabled = true;
                    mat.Emission = tint;
                    mat.EmissionEnergyMultiplier = 0.35f;
                    mi.SetSurfaceOverrideMaterial(i, mat);
                }
        foreach (Node child in node.GetChildren())
            TintTeam(child, tint);
    }
}
