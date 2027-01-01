using StellarAllegiance.Shared;

namespace SimServer.Sim;

// How far a ship, station or probe sees on radar, as in Allegiance (shipIGC.h, InScannerRange): its scanner range
// times the target's signature, plus both radii. A ship sees that far anywhere in front of it or beside it, and only
// a quarter as far straight behind. Stations and probes look no particular way, so they see equally far all round.
public static class Scanner
{
    // A target behind a ship counts as this much further back than it is.
    private const float RearStretch = 4f;

    // The facing of a viewer that sees equally far all round.
    public static readonly Vec3 AllRound = default;

    // The reach ahead against one target; 0 = blind. `sharpness` is what dust and the eyeball tier do to the range.
    public static float Reach(float range, float signature, float radii, float sharpness = 1f)
    {
        float reach = range * signature * sharpness;
        return reach > 0f ? reach + radii : 0f;
    }

    // Whether a target at `offset` from the viewer is within `reach`.
    public static bool Covers(Vec3 offset, Vec3 forward, float reach)
    {
        if (reach <= 0f)
            return false;
        float d2 = offset.LengthSquared();
        float ahead = offset.X * forward.X + offset.Y * forward.Y + offset.Z * forward.Z;
        if (ahead < 0f)
            d2 += (RearStretch * RearStretch - 1f) * ahead * ahead;
        return d2 <= reach * reach;
    }
}
