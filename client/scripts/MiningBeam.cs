using Godot;
using StellarAllegiance.Net;

// Client-only mining VFX: a thin additive emissive laser stretched from a mining ship to the
// surface of the rock it's harvesting, plus the chips and dust it cuts loose there (RockSpray).
//
// Purely cosmetic. One MiningBeam is attached as a child of each actively-mining ship and removed
// when the ship stops mining (MiningBeamRenderer).
//
// The beam cylinder and the debris emitter are both positioned via GLOBAL transforms each frame,
// so the rolling/moving parent ship never skews them. The debris system is proximity-gated: it is
// not even created until the local camera first comes within DebrisRange of the impact point, and
// then only Emitting while in range — so a miner grinding away across the map costs nothing.
public partial class MiningBeam : Node3D
{
    private const float BeamThickness = 0.15f; // beam diameter (world units)
    private const float DebrisRange = 500f; // only spawn/emit debris within this camera distance
    private const float PulseHz = 6f; // emission-energy sine pulse rate
    private const float BaseEnergy = 3.0f; // HDR emission floor (blooms past the glow threshold)
    private const float PulseAmp = 1.2f; // emission-energy pulse amplitude

    // Warm mining-laser tint, in the same self-lit HDR family as the projectile tracers
    // (BoltModels) but pushed oranger so it reads as a cutting beam, not a bolt.
    private static readonly Color BeamColor = new(1f, 0.55f, 0.18f);

    // Spatial mining loop: attenuates with distance so only nearby listeners hear the cutter. Lives on
    // this beam node (a child of the mining ship), so it follows the ship and starts/stops with the
    // beam's own create/teardown on the ShipFlagMining edges (WorldRenderer.UpdateMiningBeams).
    private const float MiningUnitSize = 55f; // matches the engine-loop distance scale (world units are large)
    private const float MiningMaxDistance = 1600f;

    private MeshInstance3D _beam = null!;
    private StandardMaterial3D _mat = null!;
    private AudioStreamPlayer3D? _sfx;

    // Lazily created the first time the camera comes within DebrisRange of the impact point, so
    // distant miners never allocate a particle system. Null until then.
    private RockSpray? _spray;

    public override void _Ready()
    {
        _mat = new StandardMaterial3D
        {
            AlbedoColor = BeamColor,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            EmissionEnabled = true,
            Emission = BeamColor,
            EmissionEnergyMultiplier = BaseEnergy,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add, // additive so overlapping beams/scenery brighten
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled, // thin cylinder visible from any angle
        };
        // Unit cylinder (radius 1, height 1) with its long axis on +Y — UpdateBeam scales/orients it
        // between the muzzle and the rock surface each frame.
        _beam = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = 1f,
                BottomRadius = 1f,
                Height = 1f,
                RadialSegments = 6,
                Rings = 1,
            },
            MaterialOverride = _mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(_beam);

        // Looping spatial cutter sound, positional at the mining ship. Following the client's
        // no-fallback discipline: if the stream failed to load we simply skip it (no player, no sound).
        if (SfxManager.Instance?.GetStream(SfxManager.SfxId.MiningLoop) is { } miningStream)
        {
            _sfx = new AudioStreamPlayer3D
            {
                Stream = miningStream,
                Bus = "SFX",
                UnitSize = MiningUnitSize,
                MaxDistance = MiningMaxDistance,
                AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
            };
            AddChild(_sfx);
            _sfx.Play();
        }
    }

    // Point the beam from the miner (`from`) at the rock. The beam runs all the way to the rock's
    // CENTER (letting the cylinder clip into the mesh) so the laser visibly bites into the rock rather
    // than stopping short of it; the debris/chips, however, spray from the rock SURFACE where the cut
    // physically happens. When the camera is close enough to actually see the chips, the surface point
    // is found by ray-casting the beam against the rock's ACTUAL visible mesh (`rockMesh`) — an
    // irregular asteroid rarely matches its bounding sphere, so the old `center - dir*radius` sphere
    // point left the debris hanging in empty space off the silhouette. Falls back to that sphere point
    // when out of debris range (no cast) or on a mesh miss. Called every frame by WorldRenderer while
    // the ship's ShipFlagMining is set. `cameraPos` gates the proximity-only debris + mesh cast.
    public void UpdateBeam(Vector3 from, Asteroid rock, Vector3 rockCenter, MeshInstance3D? rockMesh, Vector3 cameraPos)
    {
        float rockRadius = rock.CurrentRadius;
        Vector3 toRock = rockCenter - from;
        float dist = toRock.Length();
        if (dist < 0.01f)
        {
            _beam.Visible = false;
            _spray?.Pause();
            return;
        }
        Vector3 dir = toRock / dist;
        Vector3 beamEnd = rockCenter; // run into the center; the mesh clips the cylinder
        Vector3 surface = rockCenter - dir * rockRadius; // sphere-approx cut point (refined below)
        Vector3 surfaceNormal = -dir; // outward face normal (rock → miner); refined by the mesh cast

        // Orient + scale the unit +Y cylinder to span [from, beamEnd] in world space.
        Vector3 seg = beamEnd - from;
        float len = seg.Length();
        if (len < 0.01f)
        {
            _beam.Visible = false;
        }
        else
        {
            _beam.Visible = true;
            // Build the cylinder basis from explicit scaled COLUMNS (local-axis scaling): +Y runs the
            // full beam length along the segment, X/Z carry the thin radius. (Basis.Scaled would scale
            // in the parent frame and skew the rotated cylinder, so it's avoided here.)
            Vector3 yAxis = seg / len;
            Vector3 xAxis = yAxis.Cross(Vector3.Right);
            if (xAxis.LengthSquared() < 1e-5f)
                xAxis = yAxis.Cross(Vector3.Forward);
            xAxis = xAxis.Normalized();
            Vector3 zAxis = xAxis.Cross(yAxis).Normalized();
            var basis = new Basis(xAxis * BeamThickness, yAxis * len, zAxis * BeamThickness);
            _beam.GlobalTransform = new Transform3D(basis, (from + beamEnd) * 0.5f);
        }

        // Emission pulse (a gentle sine throb on the HDR energy) so the beam reads as an active cutter.
        float pulse = BaseEnergy + PulseAmp * Mathf.Sin(Time.GetTicksMsec() / 1000f * Mathf.Tau * PulseHz);
        _mat.EmissionEnergyMultiplier = pulse;

        // Proximity-gated debris at the SURFACE cut point. Lazily built on first entry into range.
        bool inRange = cameraPos.DistanceSquaredTo(surface) <= DebrisRange * DebrisRange;
        if (inRange)
        {
            // Only worth the per-frame mesh cast when the chips are actually on screen. Ray the beam
            // against the rock's real triangles (segment extended a little past center so a near-side
            // face is always caught) and pin the emitter to the true hit + face normal; a miss keeps
            // the sphere fallback. Ensure the normal faces back toward the miner (rock → miner).
            if (
                rockMesh != null
                && MeshRaycaster.IntersectMeshInstance(
                    rockMesh,
                    from,
                    rockCenter + dir * rockRadius,
                    out Vector3 hit,
                    out Vector3 nrm
                )
            )
            {
                surface = hit;
                surfaceNormal = nrm.Dot(-dir) >= 0f ? nrm : -nrm;
                RockWaves.Strike(rockMesh, GetInstanceId(), surface, surfaceNormal, cameraPos);
            }
            if (_spray == null)
                AddChild(_spray = new RockSpray(RockSpray.Cutting));
            _spray.Aim(rock, rockMesh, surface, surfaceNormal);
        }
        else
            _spray?.Pause();
    }

    // The cut is over: remove the beam, but let the chips already in flight finish their way.
    public void End()
    {
        // On a sector change the ship is hidden, and its chips must not show up in the new sector.
        if (_spray != null && IsVisibleInTree())
        {
            _spray.Reparent(GetParent().GetParent());
            _spray.Stop();
        }
        QueueFree();
    }
}
