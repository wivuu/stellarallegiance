namespace StellarAllegiance.Shared;

// Wire-level constants shared verbatim by the server protocol writer and the Godot client
// reader. Single source of truth: server/Net/Protocol.cs and client GameNetClient alias these
// consts instead of duplicating the values.
public static class Wire
{
    // Wire-format version. Bump whenever a frame layout changes. The client checks this in the
    // Welcome handshake and refuses to play against a skewed server instead of misreading frames.
    //
    // The layouts themselves are the attributed types in Messages.cs / Records.cs (+ the content
    // defs in ../Defs.cs); tools/wire-gen generates the codecs and tests/WireTest pins the goldens.
    // The per-version change log that used to live here is in git history (`git log -p -- shared/Net/Wire.cs`).
    // One bump per PR to master (a release), never per commit: master ships 45; this branch's step is
    // 46 — SunEnvWire.Bloom and Specular (per-sector glow and highlight strength), the Paint layer on ShipClassDef and BaseDef,
    // HardpointDef.TurretSize and ShipClassDef.TurretModel, NebulaEnvWire Style/Dir/Size/Stars,
    // DustEnvWire Density/Brightness, SectorEnvWire.Aleph; and the
    // sim rate went 20 -> 30 Hz (no layout change, but a 20 Hz client would mispredict every tick).
    public const byte ProtocolVersion = 46;

    // Sentinel team byte for a pilot who hasn't picked a side ("NOAT" — not on a team). It
    // travels on the wire anywhere a team byte does and never indexes a real team array.
    public const byte NoTeam = 0xFF;

    // Max length of a team name (MsgSetTeamName). Enforced on the client's editor + send path and
    // re-clamped server-side; kept here so both agree on where a rename gets truncated.
    public const int TeamNameMaxLength = 20;
}
