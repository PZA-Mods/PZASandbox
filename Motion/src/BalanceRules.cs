// PZA's Motion for Meitou: balance on two feet, on ground or a board that moves (2026-12-27; author PZA, GPLv3 or later). No Meitou types.
//
// x: the centre of mass from the middle of the feet, level; v its speed; h its height; w = sqrt(g / h). The feet press at p, at most `edge` from
// their middle; the back and the arms together are a flywheel (inertia J, angle q) that can turn:
//   x'' = w^2 (x - p) - (J / (m h)) q'',   balance error b = x + v / w,   b' = w (b - p) - (J / (m h w)) q''.
// - |b| < edge: the feet hold it alone (p past b, and b comes home).
// - beyond that the feet are at their edge and b runs away, e times as far every 1 / w, unless the back and arms swing WITH the fall (q'' of b's sign).
//   A swing has to be stopped again: it brings b back by R (1 - e^(-w T))^2 at most (EdgeRules.HipCatch, 5 cm). More than that is a step or a fall.
// So how far, how hard and how long a body answers follows from b: there is no clock in here. docs: the Active Ragdoll repo's tools/ride/README.md.
using System.Numerics;

namespace PZA.Motion.Meitou;

/// <summary>One body's balance: metres and seconds, level world directions (Y 0). <see cref="Swing"/>: how far the back has swung, radians toward its direction.</summary>
public struct BalanceState
{
    public Vector3 X, V, Swing, Rate;
    /// <summary>The balance error, m.</summary>
    public readonly Vector3 Error => X + V * (1f / BalanceRules.Omega);
    public readonly bool Still => X.LengthSquared() + V.LengthSquared() * .1f < 1e-5f && Swing.LengthSquared() < 1e-4f && Rate.LengthSquared() < 1e-2f;
}

public static class BalanceRules
{
    /// <summary>The body: centre of mass 1 m up, feet that reach 13 cm, back and arms J / (m h) = 0.17 m; the hardest swing (rad/s2) shifts the pressure by 17 cm.</summary>
    public const float Height = 1f, Edge = .13f, Wheel = .17f, Hardest = .17f * 9.81f / Wheel;
    public const float Omega = 3.132092f;
    /// <summary>The most the back swings, rad; the share of the feet's reach at which back and arms start to help, and at which they give all they have.</summary>
    public const float MostSwing = .55f, Helps = .35f, All = 1.3f;
    /// <summary>The largest error that is still caught: what the feet hold and a swing brings back.</summary>
    public const float Caught = Edge + .045f;
    /// <summary>The feet press this much further out than the error, and the back comes upright again at this rate, 1/s.</summary>
    const float Feet = 1.6f, Upright = 2.8f;

    /// <summary>How much of what they have the back and arms give (0 to 1) for an error in parts of the feet's reach (1: at their edge).</summary>
    public static float Effort(float error)
    {
        if (!float.IsFinite(error)) return 0f;
        float k = Math.Clamp((MathF.Abs(error) - Helps) / (All - Helps), 0f, 1f);
        return k * k * (3f - 2f * k);
    }

    /// <summary>The ground or the board goes <paramref name="dv"/> m/s the other way under him (or he is pushed that way). Kept to what can be caught.</summary>
    public static void Push(ref BalanceState s, Vector3 dv)
    {
        dv.Y = 0f;
        if (!float.IsFinite(dv.X + dv.Z)) return;
        s.V += dv;
        Keep(ref s);
    }

    public static void Step(ref BalanceState s, float dt)
    {
        dt = float.IsFinite(dt) ? Math.Clamp(dt, 0f, .1f) : 0f;
        int parts = (int)MathF.Ceiling(dt * 240f - 1e-3f);
        if (parts <= 0) return;
        float h = dt / parts;
        for (int i = 0; i < parts; i++)
        {
            Vector3 b = s.Error, p = b * Feet;
            float reach = p.Length();
            if (reach > Edge) p *= Edge / reach;
            float effort = Effort(b.Length() / Edge), left = MathF.Max(0f, 1f - s.Swing.Length() / MostSwing);
            // the swing with the fall, then upright again as fast as the feet can bear
            var turn = b.LengthSquared() > 1e-10f ? Vector3.Normalize(b) * (Hardest * effort * MathF.Min(1f, 3f * left)) : default;
            turn -= (s.Swing * (Upright * Upright) + s.Rate * (2f * Upright)) * (1f - effort);
            s.V += (Omega * Omega * (s.X - p) - Wheel / Height * turn) * h;
            s.X += s.V * h;
            s.Rate += turn * h;
            s.Swing += s.Rate * h;
            float far = s.Swing.Length();
            if (far > MostSwing)
            {
                var way = s.Swing / far;
                s.Swing = way * MostSwing;
                s.Rate -= way * MathF.Max(0f, Vector3.Dot(s.Rate, way));
            }
            Keep(ref s);
        }
    }

    /// <summary>An error past <see cref="Caught"/> would be a step or a fall, which is somebody else's to decide: the speed is cut to what is caught.</summary>
    static void Keep(ref BalanceState s)
    {
        var b = s.Error;
        float l = b.Length();
        if (l > Caught) s.V -= b * ((1f - Caught / l) * Omega);
    }
}
