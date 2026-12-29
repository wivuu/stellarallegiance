using System.Collections.Generic;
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
//  cosmetic — it just reads as a live sensor buoy rather than a static prop. A tower drone does not
//  spin: it turns to face what it shoots at (Fire) and stays that way.
// =====================================================================
public partial class ProbeView : Node3D
{
    // Guard fallback for the longest-axis normalization when a def carries no authored ModelSize
    // (0). NOT a tuning default — the authored value (expendables.yaml model-size) is the real size.
    private const float FallbackSize = 1.2f;

    // Slow cosmetic yaw spin (deg/s) so a stationary probe still reads as "alive".
    private const float SpinRateDeg = 12f;

    // How fast a tower comes round to a new target: it closes this share of the angle per second (exponential).
    private const float TurnRate = 14f;

    private bool _tower;
    private Quaternion _facing = Quaternion.Identity;
    private readonly List<Node3D> _muzzles = new();
    private int _nextMuzzle;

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
        float size = def is { ModelSize: > 0f } ? def.ModelSize : FallbackSize;
        HitRadius = def is { HitRadius: > 0f } ? def.HitRadius : size;
        RipcordMult = def?.ProbeRipcordMult ?? 0f;
        RipcordEnergy = def?.ProbeRipcordEnergy ?? 0f;
        Node3D hull = LoadHull(def?.ModelName, team, size);
        AddChild(hull);
        TakeChargeGlow(hull);
        _tower = def?.IsArmedProbe() ?? false;
        if (_tower)
            foreach (Node node in hull.FindChildren("HP_Weapon_*", "Node3D", owned: false))
                _muzzles.Add((Node3D)node);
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

    // The tower fired along `aim`: turn to it. Returns the muzzle this shot leaves, or `from` if the model has none.
    public Vector3 Fire(Vector3 aim, Vector3 from)
    {
        _facing = ModelGeom.BasisFacingZ(aim).GetRotationQuaternion();
        return _muzzles.Count == 0 ? from : _muzzles[_nextMuzzle++ % _muzzles.Count].GlobalPosition;
    }

    public override void _Process(double delta)
    {
        if (_tower)
        {
            Quaternion = Quaternion.Slerp(_facing, 1f - Mathf.Exp(-TurnRate * (float)delta)).Normalized();
            return;
        }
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
