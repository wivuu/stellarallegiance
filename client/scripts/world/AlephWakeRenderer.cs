using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;

// Which ships shed motes into the AlephWake, and how many: every ship on screen that is closing on a gate. Ships
// further out cost one distance check per gate.
public sealed class AlephWakeRenderer
{
    private const float ViewRange = 1500f; // units from the camera; beyond it motes are too faint to see

    // A cloak gives itself away with neither smoke (HullDamage) nor motes.
    private const float CloakedAbove = 0.05f;

    private readonly AlephWake _wake = new();
    private readonly AlephRenderer _alephs;
    private readonly IShipQuery _ships;
    private readonly CollisionWorld _collision;
    private readonly DefRegistry _defs;
    private readonly Dictionary<byte, AlephWake.Body> _bodies = new(); // by hull

    public AlephWakeRenderer(
        Node3D parent,
        AlephRenderer alephs,
        IShipQuery ships,
        CollisionWorld collision,
        DefRegistry defs
    )
    {
        parent.AddChild(_wake);
        _alephs = alephs;
        _ships = ships;
        _collision = collision;
        _defs = defs;
    }

    // The view is going to another sector, or the world is being rebuilt.
    public void Clear() => _wake.Clear();

    public void Tick(float dt)
    {
        bool cockpit = (CameraRig.FirstPersonActive || CameraRig.TurretFirstPerson) && !SectorOverview.Active;
        _wake.Advance(dt, cockpit);

        var gates = _alephs.Visible();
        if (gates.Count == 0 || _wake.GetViewport().GetCamera3D() is not { } camera)
            return;
        Vector3 eye = camera.GlobalPosition;
        foreach (var node in _ships.Nodes.Values)
        {
            Vector3 velocity = ShipRenderer.ShipVelocityOf(node);
            if (velocity.LengthSquared() < 1f || !node.Visible)
                continue;
            Vector3 at = node.GlobalPosition;
            float rate = 0f;
            foreach (var gate in gates)
            {
                Vector3 to = gate.Pos - at;
                float distance = to.Length();
                if (distance < AlephWake.StartDistance && distance > 0.1f)
                    rate = Mathf.Max(rate, AlephWake.Rate(distance, velocity.Dot(to) / distance));
            }
            if (rate > 0f && at.DistanceSquaredTo(eye) < ViewRange * ViewRange && BodyOf(node) is { } body)
                _wake.Shed(node.GlobalTransform, body, velocity, rate, dt, cockpit && node is PredictionController);
        }
    }

    // Null when cloaked, or without a model.
    private AlephWake.Body? BodyOf(Node3D ship)
    {
        var (hull, isPod, cloak) = ship switch
        {
            PredictionController pc => ((byte)pc.Class, pc.IsPod, pc.CloakLevel),
            RemoteShip rs => ((byte)rs.Class, rs.IsPod, rs.CloakLevel),
            _ => ((byte)0, false, 1f),
        };
        if (cloak > CloakedAbove)
            return null;
        byte key = isPod ? GameContent.PodClassId : hull;
        if (_bodies.TryGetValue(key, out var body))
            return body;
        return _collision.ShipHull(_defs, hull, isPod) is { } solid ? _bodies[key] = new AlephWake.Body(solid.Hull) : null;
    }
}
