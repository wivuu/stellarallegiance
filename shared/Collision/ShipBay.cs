using System;

namespace StellarAllegiance.Shared;

// A carrier's flight bay (HullRoles.Carrier): what other ships meet and cross while it is open. Built by server and
// client from the same GLB at the same scale, so a pilot's prediction flies through the bay exactly as the server
// does. All of it is in the carrier's own frame, already in world units.
//
//   Parts  the mesh's collision parts, which leave the bay open. A carrier with its shield up is the one hull that
//          spans the bay instead (Collide.ShipShipContact), so a raised shield closes it.
//   Doors  the landing doors. Unlike a station's, a ship flies on through: crossing one is what refits it.
public sealed record ShipBay(ConvexHull[] Parts, DockFace[] Doors)
{
    // null = this hull has no bay: it is no carrier, or its mesh has no parts or no door.
    public static ShipBay? Build(ShipClassDef def, SimModel model, float worldScale, Action<string>? warn = null)
    {
        if ((def.Roles & HullRoles.Carrier) == 0)
            return null;
        var doors = DockFaceParser.Build(model.Hardpoints, worldScale, warn);
        if (model.Hulls.Count < 2 || doors.Length == 0)
        {
            warn?.Invoke(
                $"[ShipBay] {def.Name} is a carrier, but {def.ModelName} has no collision parts or no docking door"
            );
            return null;
        }
        var parts = new ConvexHull[model.Hulls.Count];
        for (int i = 0; i < parts.Length; i++)
            parts[i] = model.Hulls[i].Scaled(worldScale);
        return new ShipBay(parts, doors);
    }

    // Is a ship at `pos`, flying at `vel`, crossing a landing door of a carrier at this pose? Same window and same
    // approach cone as a station's door, measured in the moving carrier's frame.
    public bool Crosses(Vec3 pos, Vec3 vel, Vec3 carrierPos, Quat carrierRot, Vec3 carrierVel)
    {
        Quat toLocal = carrierRot.Conjugate();
        return Collide.IntersectsDockFace(
            toLocal.Rotate(pos - carrierPos),
            toLocal.Rotate(vel - carrierVel),
            Doors,
            CollisionConfig.DockFaceDepth,
            CollisionConfig.ShipRadius,
            -1
        );
    }
}
