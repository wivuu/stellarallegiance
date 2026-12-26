using Godot;
using StellarAllegiance.Shared;

// =====================================================================
//  ProbeView.cs — CLIENT DEPLOYED RECON-PROBE VISUAL
//
//  One node per live server probe (WorldRenderer._probes). Clones the MissileView loading recipe
//  (assets/probes/<ModelName>.glb, e.g. ews-probe, via the launching probe-dispenser WeaponDef) but the
//  probe itself never moves once deployed — the server never sends a new position for it, so unlike
//  MissileView there's no dead-reckoning/easing here. A soft additive billboard puff (ChaffFx's
//  team-tinted fallback) covers the rare case the GLB fails to load. A slow self-rotation is purely
//  cosmetic — it just reads as a live sensor buoy rather than a static prop.
// =====================================================================
public partial class ProbeView : Node3D
{
    // Guard fallback for the longest-axis normalization when a def carries no authored ProbeModelSize
    // (0). NOT a tuning default — the authored value (expendables.yaml model-size) is the real size.
    private const float FallbackSize = 1.2f;

    // Slow cosmetic yaw spin (deg/s) so a stationary probe still reads as "alive".
    private const float SpinRateDeg = 12f;

    public byte Team { get; private set; }

    // Server hit-sphere radius (from the def), so the client's cosmetic bolt sparks land where the
    // server would resolve a hit. Falls back to the visual size when unauthored.
    public float HitRadius { get; private set; }

    // > 0 = ships can ripcord to this probe (WeaponDef.ProbeRipcordMult).
    public float RipcordMult { get; private set; }

    // Its ripcord energy, 0..100 % of RipcordEnergy (0 = it needs none). The server re-sends it as it refills.
    public byte RipcordCharge
    {
        get => _ripcordCharge;
        set
        {
            _ripcordCharge = value;
            if (_chargeGlow != null)
                _chargeGlow.EmissionEnergyMultiplier = _fullGlow * Mathf.Lerp(MinGlow, 1f, value / 100f);
        }
    }

    private byte _ripcordCharge = 100;

    // This probe's own copy of the model's "Charge" material (the ripcord probe's lens), dimmed as it drains.
    private const float MinGlow = 0.05f;
    private StandardMaterial3D? _chargeGlow;
    private float _fullGlow;

    public float RipcordEnergy { get; private set; }

    // Whether it can take a hull of this ripcord-cost now.
    public bool RipcordReady(float cost) => RipcordEnergy <= 0f || RipcordCharge * 0.01f * RipcordEnergy >= cost;

    // Build the visual from the launching probe-kind WeaponDef (model only — probes have no trail).
    // A null def (shouldn't happen; defs precede any ship) falls back to the team-tinted puff.
    public void Initialize(Vector3 pos, byte team, WeaponDef? def)
    {
        Team = team;
        Position = pos;
        float size = def is { ProbeModelSize: > 0f } ? def.ProbeModelSize : FallbackSize;
        HitRadius = def is { ProbeHitRadius: > 0f } ? def.ProbeHitRadius : size;
        RipcordMult = def?.ProbeRipcordMult ?? 0f;
        RipcordEnergy = def?.ProbeRipcordEnergy ?? 0f;
        Node3D hull = LoadHull(def?.ModelName, team, size);
        AddChild(hull);
        TakeChargeGlow(hull);
    }

    private void TakeChargeGlow(Node node)
    {
        if (node is MeshInstance3D { Mesh: { } mesh } part)
            for (int i = 0; i < mesh.GetSurfaceCount(); i++)
                if (mesh.SurfaceGetMaterial(i) is StandardMaterial3D { ResourceName: "Charge" } glow)
                {
                    _chargeGlow = (StandardMaterial3D)glow.Duplicate();
                    _fullGlow = glow.EmissionEnergyMultiplier;
                    part.SetSurfaceOverrideMaterial(i, _chargeGlow);
                    return;
                }
        foreach (Node child in node.GetChildren())
            TakeChargeGlow(child);
    }

    public override void _Process(double delta)
    {
        RotateY(Mathf.DegToRad(SpinRateDeg) * (float)delta);
    }

    // Load `assets/probes/<name>.glb` normalized to `size`, or the ChaffFx team-tinted puff when
    // it's absent. Mirrors MissileView.LoadHull / ChaffFx.LoadModel.
    private static Node3D LoadHull(string? modelName, byte team, float size)
    {
        if (!string.IsNullOrEmpty(modelName) && GlbLoader.Load($"res://assets/probes/{modelName}.glb") is { } hull)
        {
            GlbLoader.NormalizeLongestAxis(hull, size);
            return hull;
        }
        var puff = ChaffFx.FallbackPuff(team);
        puff.Scale = Vector3.One * (size / FallbackSize);
        return puff;
    }
}
