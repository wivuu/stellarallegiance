using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// How a missile flies, as in Allegiance (missileigc.cpp: Update, solve, NewtonA, NewtonB; Orientation::TurnTo). Its
// nose and its momentum are separate: it turns the nose, and the engine pushes that way for as long as it lives. So it
// keeps the sideways speed its ship gave it until it has burned that off, drifts through hard turns, and can fly past.
// tests/MissileTest holds it to flights recorded from the original's own code.
public static class MissileGuidance
{
    // The first guess at when it gets there, for the solver to start from. Both are the target's less the missile's.
    public static float FirstImpact(Vec3 dP, Vec3 dV, float acceleration, float readyTime) =>
        readyTime + MathF.Sqrt(2f / acceleration * (dP + dV * readyTime).Length());

    // One step of powered flight. `toTarget` is null with nothing to chase: the nose stays put and the engine burns on.
    // `lead` is the lock it was fired with, 0..1: how much of the target's speed it allows for. At 1 it aims where the
    // target will be, at 0 where it is now. Either way it aims off to cancel its own sideways drift.
    public static void Fly(
        ref Vec3 nose,
        ref Vec3 vel,
        ref float tImpact,
        Vec3? toTarget,
        Vec3 targetVel,
        float lead,
        float acceleration,
        float turnRate,
        float dt
    )
    {
        if (toTarget is Vec3 dP)
        {
            Vec3 dV = targetVel * lead - vel;
            float t = Solve(dP, dV, acceleration, tImpact);
            tImpact = float.IsFinite(t) ? t : 0f;
            nose = TurnTo(nose, dP + dV * tImpact, turnRate * dt);
        }
        vel += nose * (acceleration * dt);
        tImpact -= dt;
    }

    // The nose turned toward `target`, by no more than `maxTurn` radians.
    private static Vec3 TurnTo(Vec3 nose, Vec3 target, float maxTurn)
    {
        float length = target.Length();
        if (!(length > 1e-4f) || !float.IsFinite(length))
            return nose;
        Vec3 want = target * (1f / length);
        float cos = Math.Clamp(Dot(nose, want), -1f, 1f);
        if (MathF.Acos(cos) <= maxTurn)
            return want;
        Vec3 side = want - nose * cos;
        // Straight behind: any way round will do.
        if (side.LengthSquared() < 1e-8f)
            side = Cross(nose, MathF.Abs(nose.Y) < 0.9f ? new Vec3(0f, 1f, 0f) : new Vec3(1f, 0f, 0f));
        side = side * (1f / side.Length());
        Vec3 turned = nose * MathF.Cos(maxTurn) + side * MathF.Sin(maxTurn);
        return turned * (1f / turned.Length());
    }

    // When its engine could have closed the gap: the t at which |dP + t dV| = 1/2 acceleration t^2. Squared that is
    // F(t) = a + b t + c t^2 - d t^4 = 0.
    private static float Solve(Vec3 dP, Vec3 dV, float acceleration, float tOld)
    {
        double a = Dot(dP, dP);
        double c = Dot(dV, dV);
        double d = (double)acceleration * acceleration / 4.0;
        if (c == 0.0)
            return (float)Math.Pow(a / d, 0.25); // nothing moves
        double b = 2.0 * Dot(dP, dV);

        // F'' is 0 at ti only. If F falls even there it falls everywhere, and Newton's method can't go wrong.
        const double Falling = -0.001;
        double ti = Math.Sqrt(c / (6.0 * d));
        if (b + 4.0 / 3.0 * c * ti <= Falling)
            return (float)Newton(a, b, c, d, tOld);

        if (b < 0.0)
        {
            // F dips before ti: there may be an early solution, on the way down.
            double early = tOld;
            if (early < ti && Slope(b, c, d, early) > Falling)
                early = 0.0;
            early = NewtonBefore(a, b, c, d, early, ti);
            if (early >= 0.0)
                return (float)early;
        }

        // The late one: start where F falls for good.
        double t = tOld < ti ? ti + 1.0 : tOld;
        while (Slope(b, c, d, t) > Falling)
            t += 1.0;
        return (float)Newton(a, b, c, d, t);
    }

    private static double Slope(double b, double c, double d, double t) => b + 2.0 * c * t - 4.0 * d * t * t * t;

    private static double Value(double a, double b, double c, double d, double t) =>
        a + b * t + c * t * t - d * t * t * t * t;

    private const int MaxCycles = 20;

    private static double Newton(double a, double b, double c, double d, double t)
    {
        double last = t;
        for (int i = 0; i < MaxCycles; i++)
        {
            last = t;
            double f = Value(a, b, c, d, t);
            if (Math.Abs(f) < 0.1)
                break;
            t -= f / Slope(b, c, d, t);
        }
        return last;
    }

    // The same, giving up (-1) once F no longer falls or the search passes ti: then there is no early solution.
    private static double NewtonBefore(double a, double b, double c, double d, double t, double ti)
    {
        double last = t;
        for (int i = 0; i < MaxCycles; i++)
        {
            last = t;
            double f = Value(a, b, c, d, t);
            if (Math.Abs(f) < 0.1)
                break;
            double slope = Slope(b, c, d, t);
            if (slope >= 0.0)
                return -1.0;
            t -= f / slope;
            if (t > ti)
                return -1.0;
        }
        return last;
    }
}
