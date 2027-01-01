namespace SimServer.Sim;

// The composable radar-signature pipeline — the ONE place a ship's effective per-tick signature is
// computed from its contributors (fog plan, dynamic-signature WP). Pure static with no
// Simulation/World references so it unit-tests standalone (tests/FogTest):
//
//   sum    = base + bias + mounted + firing guns + booster × abPower
//   effSig = clamp( sum × fireMult × boostMult × shieldMult × dustMult × ripcordMult,
//                   sum × MinMult, sum × MaxMult ) × (1 − cloaking)
//
// The sum is Allegiance's (ChangeSignature in shieldIGC.h, magazineigc.h, weaponIGC.h and afterburnerIGC.h). The
// multipliers are ours and neutral at 1.0. The cloak is
// applied AFTER the clamp on purpose (equipment PR): a cloaked ship may drop below MinMult — the
// rails bound the loudness terms, not the cloak — and firing does not break it (Allegiance,
// shipIGC.h:270: signature = hull signature × (1 − cloaking)); it only multiplies what's left.
// Consumed at CaptureVisionInput time on the sim thread (the vision worker only ever reads the
// value-copied TargetSnap.Sig), so every input here is a plain value read from the live ShipSim.

// The world knobs, cached once from Content.World (Simulation.InitVision). FireBoost/FireWindowTicks
// are the pre-existing fire-signature knobs (window converted to ticks); the rest are the
// WorldConfig *SignatureMult knobs + clamp rails.
public readonly record struct SignatureKnobs(
    float FireBoost,
    float FireWindowTicks,
    float BoostMult,
    float ShieldMult,
    float DustMult,
    float MinMult,
    float MaxMult,
    float RipcordMult = 1f // world.yaml ripcord.arrival-signature-mult
);

// One ship's per-tick contributor values. BaseSig comes from the class def, Bias from the ship (the hull's own
// bias, and the seam for abilities); the rest are live sim state at capture time.
public readonly record struct SignatureInputs(
    float BaseSig, // ShipClassDef.RadarSignature (authored ≤ 0 resolves to 1, the projection rule)
    float Bias, // ShipSim.SigBias — additive hull/ability bias
    uint Tick, // current sim tick
    uint LastFireTick, // last gun shot (0 = never)
    uint LastMissileTick, // last missile launch (0 = never)
    float AbPower, // afterburner ramp 0..1 (FlightModel)
    bool HasShield, // a shield part is EQUIPPED (capacity > 0), regardless of the current pool
    float DustCoverage, // 0..1 dust density at the ship's position (0 = clear space)
    float Cloaking = 0f, // 0..1 fraction the cloak hides (ShipResources.CloakFraction of the live level)
    bool JustRipcorded = false, // it jumped in since the last vision sweep
    float Mounted = 0f, // the mounted shield, cloak, racks and dispensers
    float Guns = 0f, // the guns (pilot's and turrets') firing now
    float Booster = 0f // the afterburner's at full burn
);

public static class SignatureModel
{
    public static float Compute(in SignatureInputs i, in SignatureKnobs k)
    {
        float abPower = Math.Clamp(i.AbPower, 0f, 1f);

        // The sum of signatures. The projection resolves an authored 0 signature to 1.0 before it
        // ever gets here (and ContentValidator rejects a non-positive base+bias), so the >0 guard
        // is belt-and-braces for hand-built test defs.
        float baseSig = (i.BaseSig > 0f ? i.BaseSig : 1f) + i.Bias + i.Mounted + i.Guns + i.Booster * abPower;
        if (baseSig <= 0f)
            baseSig = 0.01f; // a ship must never become fully undetectable via a bad bias

        // A shot (gun or missile) multiplies the signature by FireBoost, decaying linearly back to 1x over
        // the window.
        float fireMult = 1f;
        uint lastFire = Math.Max(i.LastFireTick, i.LastMissileTick); // 0 = never fired
        if (lastFire != 0 && i.Tick >= lastFire)
        {
            float age = i.Tick - lastFire;
            if (age < k.FireWindowTicks)
                fireMult = 1f + (k.FireBoost - 1f) * (1f - age / k.FireWindowTicks);
        }

        // Afterburner: ramped by AbPower so loudness follows the actual burn, not the input edge.
        float boostMult = 1f + (k.BoostMult - 1f) * abPower;

        // An equipped shield part radiates: per ship (an emptied slot flies quieter), static for the
        // sortie, expressed as a pipeline term for tuning.
        float shieldMult = i.HasShield ? k.ShieldMult : 1f;

        // Dust cover: scaled by local density (<1 knob = hiding in a cloud makes you quieter).
        float dustMult = 1f + (k.DustMult - 1f) * Math.Clamp(i.DustCoverage, 0f, 1f);

        // A ripcord arrival is a flash on radar. No decay: one sweep sees it, always at full strength.
        float ripcordMult = i.JustRipcorded ? k.RipcordMult : 1f;

        float sig = baseSig * fireMult * boostMult * shieldMult * dustMult * ripcordMult;
        float clamped = Math.Clamp(sig, baseSig * k.MinMult, baseSig * k.MaxMult);

        // The cloak hides a fraction of whatever the rails let through (content keeps MaxCloaking
        // below 1, so a cloaked ship stays detectable at SOME range).
        return clamped * (1f - Math.Clamp(i.Cloaking, 0f, 1f));
    }
}
