using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Base construction (v37): one BuildSphere per rock a constructor is actively raising a base on, driven by
// the MsgConstructorBuilds stream (NetUpdateConstructorBuilds). Keyed by rock id; created when the build
// appears, grown by phase/progress, freed when the build drops out (base completes). Owns its BuildSphere /
// RockSpray nodes under the injected `_effects` container. Reaches the rocks (IAsteroidQuery-style,
// via AsteroidRenderer), the drones (IShipQuery), the collision world, the sector view, and the def
// registry through injected seams. Implements IBuildQuery (CollisionSystem's build-contact gate +
// TargetMarkers' rock-lock suppression) and IBuildRockSink (AsteroidRenderer.NetRemoveRock stashes a
// consumed rock's last radius here so the sphere keeps growing after the rock node is gone).
public sealed class ConstructionRenderer : IBuildQuery, IBuildRockSink
{
    private readonly Node3D _effects;
    private readonly AsteroidRenderer _rocks;
    private readonly CollisionWorld _collisionWorld;
    private readonly DefRegistry _defs;
    private readonly IShipQuery _ships;
    private readonly SectorView _sectors;

    public ConstructionRenderer(
        Node3D effects,
        AsteroidRenderer rocks,
        CollisionWorld collisionWorld,
        DefRegistry defs,
        IShipQuery ships,
        SectorView sectors
    )
    {
        _effects = effects;
        _rocks = rocks;
        _collisionWorld = collisionWorld;
        _defs = defs;
        _ships = ships;
        _sectors = sectors;
    }

    // Base construction (v37): one BuildSphere per rock a constructor is actively raising a base on, driven
    // by the MsgConstructorBuilds stream. Keyed by rock id; created when the build appears, grown by
    // phase/progress, freed when the build drops out (base completes).
    public struct ConstructorBuild
    {
        public ulong ShipId,
            RockId;
        public byte Phase;
        public float Progress;
    }

    private List<ConstructorBuild> _constructorBuilds = new();
    private readonly Dictionary<ulong, BuildSphere> _buildSpheres = new();
    private readonly List<ulong> _buildSpherePrune = new(); // scratch

    // Chips and dust per active build, only while the drone SINKS into the rock (phase 1).
    private readonly Dictionary<ulong, RockSpray> _grinding = new();
    private readonly List<ulong> _grindingPrune = new(); // scratch

    // Last-known radius per active build's rock, so the sphere keeps growing after the rock despawns
    // mid-build (a finished base consumes its asteroid — the rock node is gone but the sphere lives on).
    private readonly Dictionary<ulong, float> _buildRockRadius = new();

    // IBuildRockSink — AsteroidRenderer.NetRemoveRock stashes a consumed rock's last radius here (only when
    // a sphere exists to feed) so the sphere keeps growing after the rock node is gone.
    public bool HasBuildSphere(ulong id) => _buildSpheres.ContainsKey(id);

    public void StashRockRadius(ulong id, float radius) => _buildRockRadius[id] = radius;

    // Whether this ship has a row in the live build stream (MsgConstructorBuilds) — i.e. it is a constructor
    // in its Aligning/Approaching/Sinking/Building window at its target rock. The list is at most a few
    // drones, so a linear scan per visible ship is trivial.
    public bool HasBuildRow(ulong shipId) // IBuildQuery (CollisionSystem's build-contact gate)
    {
        foreach (var b in _constructorBuilds)
            if (b.ShipId == shipId)
                return true;
        return false;
    }

    // Whether a constructor has claimed this rock for a base (it has a row in the live build stream, any
    // phase from Aligning through Building). Such a rock is about to become a base, so it drops out of
    // Tab/lock targeting (TargetMarkers) — you can't nav-lock a rock that's being consumed.
    public bool IsRockUnderConstruction(ulong rockId)
    {
        foreach (var b in _constructorBuilds)
            if (b.RockId == rockId)
                return true;
        return false;
    }

    // MsgConstructorBuilds: replace the active-build list wholesale. Tick reconciles the BuildSphere nodes
    // against it each frame (a build that completed/cancelled drops out → its sphere FADES out and
    // self-frees; the finished base arrives via the normal reveal path). The server sends a brief 0-count
    // keepalive after builds end so this drop is reliably seen despite lossy delivery.
    public void NetUpdateConstructorBuilds(List<ConstructorBuild> builds) => _constructorBuilds = builds;

    // A world rebuild frees the BuildSphere/RockSpray nodes via the coordinator's _effects sweep;
    // clear the id-keyed tracking so nothing dangles into the fresh world.
    public void Reset()
    {
        _buildSpheres.Clear();
        _buildSpherePrune.Clear();
        _grinding.Clear();
        _grindingPrune.Clear();
        _buildRockRadius.Clear();
        _constructorBuilds.Clear();
    }

    // Grow/place a glowing sphere enveloping each rock a constructor is building on; free spheres whose
    // build dropped out. Envelop fraction ramps through the phases (align → sink → build) so the sphere
    // gradually swallows the asteroid, peaking just past the rock surface as the base completes.
    public void Tick()
    {
        var live = new HashSet<ulong>();
        foreach (var b in _constructorBuilds)
        {
            // No sphere during ALIGNING (phase 0) — it only appears once the drone starts sinking into the
            // rock (phase 1), when the meshes begin to intersect.
            if (b.Phase < 1)
                continue;
            // Resolve the rock's live position/radius. Once it despawns (a finished base consumes it, or it
            // goes fogged), fall back to the last-known radius + the sphere's held position so the sphere
            // keeps growing rather than blinking out. A build we never had a rock for is skipped.
            Node3D? node = _rocks.Nodes.TryGetValue(b.RockId, out var n) ? n : null;
            Asteroid? rock = node is not null ? _rocks.GetAsteroid(b.RockId) : null;
            if (rock is null && !_buildSpheres.ContainsKey(b.RockId))
                continue; // never saw the rock and have no sphere to anchor — nothing to draw
            live.Add(b.RockId);

            var (sphere, worldR) = UpdateBuildSphereGeometry(b, node, rock);
            RegisterBuildSphereCollision(b, rock, worldR);
            Cover(sphere, b.Phase >= 2, b.Progress);
            UpdateGrinding(b, rock, node);
            LatchDroneHideForBuild(b);
            DissolveBuildRock(b, node);
        }
        // A build that completed/cancelled drops out of the stream. Don't free its sphere instantly — FADE
        // it (the finished base has appeared underneath via the reveal path); it self-frees.
        _buildSpherePrune.Clear();
        foreach (var kv in _buildSpheres)
            if (!live.Contains(kv.Key))
                _buildSpherePrune.Add(kv.Key);
        foreach (var id in _buildSpherePrune)
        {
            _buildSpheres[id].BeginFade();
            _buildSpheres.Remove(id);
            _collisionWorld.RemoveBuildSphere(id); // build ended — stop predicting a bounce off its shell
            _buildRockRadius.Remove(id); // build's done — drop its cached rock radius
            // If the rock still exists, the build CANCELLED (a completion would have consumed it via
            // MsgRockGone) — un-dim the rock we were fading so it returns to its normal opaque look.
            if (_rocks.Nodes.TryGetValue(id, out var rockNode))
                NodeFx.DimNode(rockNode, 0f);
        }
        // A build that dropped out while still sinking (cancelled) leaves an orphaned debris spray — stop it.
        _grindingPrune.Clear();
        foreach (var kv in _grinding)
            if (!live.Contains(kv.Key))
                _grindingPrune.Add(kv.Key);
        foreach (var id in _grindingPrune)
        {
            _grinding[id].Stop();
            _grinding.Remove(id);
        }
    }

    // Grow/position the glowing sphere enveloping the rock a constructor is building on, creating it on
    // first sight. Envelop fraction ramps through the phases (sink → build) so the sphere gradually swallows
    // the asteroid, peaking just past the rock surface as the base completes.
    private (BuildSphere sphere, float worldR) UpdateBuildSphereGeometry(ConstructorBuild b, Node3D? node, Asteroid? rock)
    {
        if (!_buildSpheres.TryGetValue(b.RockId, out var sphere))
        {
            sphere = new BuildSphere();
            _effects.AddChild(sphere);
            _buildSpheres[b.RockId] = sphere;
        }
        if (rock is not null)
        {
            sphere.GlobalPosition = node!.GlobalPosition;
            _sectors.SetNodeSector(sphere, rock.SectorId);
            _buildRockRadius[b.RockId] = MathF.Max(2f, rock.CurrentRadius);
        }
        // Envelop radius (world units). Phase 1 (sink) BEGINS at surface contact and its progress is the
        // drone's physical embed-depth fraction (v38), so the sphere emerges from the rock CENTER and grows
        // with the hull's actual descent out to the rock surface. Phase 2 (build, the station's
        // build-time-seconds) grows it from the surface out to finalR — the eventual base's footprint, so
        // the finished base is revealed from INSIDE a fully-enveloping shell rather than poking out of a
        // sphere that only reached the rock radius. NOT bigger, or the sphere dwarfs the base: the base GLB
        // is scaled so its LONGEST axis spans baseR·2 (BaseModelLoader.LoadHull → NormalizeLongestAxis), so
        // baseR IS the base's furthest tip — the sphere ends snug there. rockR·1.05 is a floor for the rare
        // rock wider than the base (still covered as it grows).
        float rockR = _buildRockRadius.TryGetValue(b.RockId, out var rr) ? rr : 2f;
        float baseR = _defs.GetBaseDef(BaseRenderer.DefaultBaseTypeId)?.Radius ?? BaseModelLoader.FallbackRadius;
        float worldR = SphereRadius(b.Phase >= 2, b.Progress, rockR, baseR);
        sphere.SetEnvelop(worldR);
        return (sphere, worldR);
    }

    // FxShowcase plays a build with these two as well.
    internal static float SphereRadius(bool building, float progress, float rockR, float baseR) =>
        building ? Mathf.Lerp(rockR * 0.55f, MathF.Max(rockR * 1.05f, baseR), progress) : rockR * (0.05f + 0.50f * progress);

    // Solid barrier for local prediction: only in BUILDING (phase 2), when the shell grows PAST the (still-
    // solid) rock — matches the server's ResolveBuildSphereCollisions so the local ship bounces off the
    // shell instead of sinking into it and snapping back. Registered in SIM/sector coordinates (the rock's
    // raw row position), where the ship prediction runs — not the sphere node's render-space GlobalPosition.
    // Dropped when the rock is unavailable (fogged/gone: a predict-miss the server reconciles) or the build
    // leaves phase 2.
    private void RegisterBuildSphereCollision(ConstructorBuild b, Asteroid? rock, float worldR)
    {
        if (b.Phase >= 2 && rock is not null)
            _collisionWorld.SetBuildSphere(rock.SectorId, b.RockId, new Vec3(rock.PosX, rock.PosY, rock.PosZ), worldR);
        else
            _collisionWorld.RemoveBuildSphere(b.RockId);
    }

    // Core opacity: stay mostly TRANSLUCENT while the drone SINKS (so you watch the mesh slide down into the
    // rock), then ramp to opaque through the first half of BUILDING as the sphere swallows it. Continuous
    // across the phase seam (sink ends ≈0.35, build starts at 0.35).
    internal static void Cover(BuildSphere sphere, bool building, float progress)
    {
        sphere.SetCover(building ? Mathf.Clamp(0.35f + progress * 1.4f, 0f, 1f) : progress * 0.35f);
        sphere.SetSeam(building && progress > 0.2f ? 0f : 1f); // gone before the rock starts to vanish at 0.35
    }

    // While the drone grinds into the surface (phase 1), chips and dust fly from where it goes in. That stops
    // the instant it has embedded (phase 2); what is still in flight finishes its way, then frees itself.
    private void UpdateGrinding(ConstructorBuild b, Asteroid? rock, Node3D? node)
    {
        if (b.Phase == 1 && rock is not null && node is not null)
        {
            if (!_ships.Nodes.TryGetValue(b.ShipId, out var drone) || !drone.Visible)
            {
                if (_grinding.TryGetValue(b.RockId, out var idle))
                    idle.Pause();
                return;
            }
            if (!_grinding.TryGetValue(b.RockId, out var spray))
            {
                spray = new RockSpray(RockSpray.Grinding);
                _effects.AddChild(spray);
                _grinding[b.RockId] = spray;
            }
            _sectors.SetNodeSector(spray, rock.SectorId);
            // The drone's own position sinks below the surface: come back out along its way in.
            Vector3 center = node.GlobalPosition;
            Vector3 outward = (drone.GlobalPosition - center).Normalized();
            if (outward == Vector3.Zero)
                return;
            var mesh = node as MeshInstance3D;
            if (
                mesh == null
                || !MeshRaycaster.IntersectMeshInstance(
                    mesh,
                    center + outward * rock.CurrentRadius * 2f,
                    center,
                    out Vector3 surface,
                    out _
                )
            )
                surface = center + outward * rock.CurrentRadius;
            spray.Aim(rock, mesh, surface, outward);
        }
        else if (_grinding.Remove(b.RockId, out var spray))
            spray.Stop();
    }

    // Keep the mesh VISIBLE only while it SINKS (phase 1) so you watch it slide into the rock; the instant
    // BUILDING begins (phase 2) hard-hide it. By then it's fully embedded — the still-solid rock (its fade
    // doesn't start until build ~35%) plus the growing opaque core cover the spot, so it eases away rather
    // than popping — and the build sphere must completely occlude it, never leaving the drone floating
    // visibly inside. Latching HideForBuild stops the per-snapshot SetNodeSector re-showing it (else it
    // blinks); Building is terminal, so it stays hidden to despawn.
    private void LatchDroneHideForBuild(ConstructorBuild b)
    {
        if (b.Phase >= 2 && _ships.Nodes.TryGetValue(b.ShipId, out var shipNode) && shipNode is RemoteShip drone)
        {
            drone.HideForBuild = true;
            drone.Visible = false;
        }
    }

    // Dissolve the actual ROCK as the base rises so it's gone by the time the finished base is revealed —
    // the opaque core hides the drone, this fades the rock itself. Stays fully SOLID through the sink and
    // the first third of BUILDING (so the drone-hide above is covered), then dissolves gradually across the
    // back two-thirds, fully gone by ~build-95% (the server then sends MsgRockGone and the already-
    // transparent node slips away under the sphere). Only its own node, only while a build row is live;
    // a cancelled build makes it opaque again.
    private void DissolveBuildRock(ConstructorBuild b, Node3D? node)
    {
        if (node is not null)
            NodeFx.DimNode(node, b.Phase >= 2 ? Mathf.Clamp((b.Progress - 0.35f) / 0.60f, 0f, 1f) : 0f);
    }
}
