// PZA's Motion for Meitou: the shared procedural-animation maths (author: PZA, GPLv3 or later). Compiled into each mod that uses it
// (Active Ragdoll, WASD & Controller Support), like PZA's Meitou UI: no Meitou types, so the checks and the fuzzer drive it as it is.
//
// Landings by impact speed (framework step 1, 2026-12-12; maths docs/maths.md). Units are Meitou's: world units (10 to the metre), seconds, gravity 98.1 units/s^2.
//
// A landing is graded on two demands, each turned into a severity on the same scale (0 none, 1 absorb, 2 stumble, 3 brace, 4 knockdown):
// - vertical: the deceleration the legs would need to stop the fall using the whole knee travel D. A critically damped knee (the pelvis as a
//   mass on a spring that neither bounces nor creeps) stopping a body at speed v reaches its deepest point v / (e w) at t = 1 / w, with its
//   largest deceleration 2 w v at touch-down. Spending all of D: w = v / (e D), so the peak is 2 v^2 / (e D);
// - horizontal: the steps needed to catch the body, by the capture point (linear inverted pendulum): the centre of mass at height H moving at
//   u needs a foot u * sqrt(H / g) ahead of it; divided by a step length L, that is the step count.
// The two are combined by a 4-norm (close to the larger, a little more when both are high) and floored to the tier.
using System.Numerics;

namespace PZA.Motion.Meitou;

/// <summary>What a landing does to the body, from gentlest to hardest.</summary>
public enum LandingTier { None = 0, Absorb = 1, Stumble = 2, Brace = 3, Knockdown = 4 }

/// <summary>One landing's plan (all world units and seconds). <see cref="Valid"/> false: a broken reading, nothing to do.</summary>
public readonly record struct LandingPlan(
    bool Valid,
    LandingTier Tier,
    float Severity,
    float VerticalSeverity,
    float HorizontalSeverity,
    float DownSpeed,
    float GroundSpeed,
    float PeakG,
    float CatchSteps,
    int Steps,
    float DipDepth,
    float DipOmega,
    float SettleSeconds,
    Vector2 Direction)
{
    public static readonly LandingPlan Nothing = new(false, LandingTier.None, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, Vector2.Zero);

    /// <summary>How far down the pelvis is <paramref name="t"/> seconds after touch-down (world units, at least 0).</summary>
    public float DipAt(float t) => LandingRules.Dip(t, DownSpeed, DipOmega, DipDepth);
}

public static class LandingRules
{
    /// <summary>Meitou's gravity, world units/s^2.</summary>
    public const float Gravity = 98.1f;
    /// <summary>The most the knees and hips lower the pelvis on a landing, world units at body scale 1 (35 cm).</summary>
    public const float KneeTravel = 3.5f;
    /// <summary>The shallowest dip worth drawing (3 cm).</summary>
    public const float MinDip = 0.3f;
    /// <summary>The deceleration a soft landing is planned for, in g: the dip is as deep as it must be for this, at most KneeTravel.</summary>
    public const float SoftG = 4f;
    /// <summary>Centre-of-mass height and step length at body scale 1 (1 m, 80 cm).</summary>
    public const float ComHeight = 10f, StepLength = 8f;
    /// <summary>The knee spring's frequency limits, 1/s (a dip never faster than 25 ms to its bottom, nor slower than 0.5 s).</summary>
    public const float MinOmega = 2f, MaxOmega = 40f;
    /// <summary>Speeds above this (world units/s, 200 m/s) are a teleport or a broken reading, not a landing.</summary>
    public const float MaxSpeed = 2000f;
    /// <summary>Body scale limits (a character's height over a standard human's).</summary>
    public const float MinScale = 0.5f, MaxScale = 2.5f;

    /// <summary>Where the vertical severity crosses 1, 2, 3, 4 (the knee's peak deceleration at full travel, in g). The first is the lightest
    /// landing that shows; the last is where legs can no longer keep the body up.</summary>
    public static readonly float[] VerticalG = [1.5f, 8f, 14f, 22f];
    /// <summary>Where the horizontal severity crosses 1, 2, 3, 4 (catch steps).</summary>
    public static readonly float[] CatchStepsAt = [0.5f, 1.5f, 3.5f, 6f];
    /// <summary>The norm that combines the two severities.</summary>
    public const float CombineP = 4f;
    /// <summary>The highest severity reported (a reading far past knockdown says nothing more).</summary>
    public const float MaxSeverity = 6f;
    /// <summary>The most stumble steps a landing asks for (Active Ragdoll takes at most three in a row).</summary>
    public const int MaxSteps = 3;

    /// <summary>
    /// The x &gt; 1 at which x e^(1-x) = 0.05: the dip is back within 5% of its depth at SettleK / w after touch-down (checked by brute force in
    /// tests/check). Solved once by bisection.
    /// </summary>
    public static readonly float SettleK = SolveSettle(0.05);

    static float SolveSettle(double share)
    {
        double lo = 1, hi = 50;
        for (int i = 0; i < 200; i++)
        {
            double mid = 0.5 * (lo + hi);
            if (mid * Math.Exp(1 - mid) > share) lo = mid; else hi = mid;
        }
        return (float)(0.5 * (lo + hi));
    }

    /// <summary>Severity on the 0..MaxSeverity scale for a demand <paramref name="x"/> against the four crossing points
    /// <paramref name="at"/> (ascending): 0 to 1 linear up to at[0], then i + the share of the way to at[i+1]; past at[3] the last span's
    /// slope goes on. Not a number or negative: 0.</summary>
    public static float Severity(float x, float[] at)
    {
        if (!float.IsFinite(x) || x <= 0) return float.IsPositiveInfinity(x) ? MaxSeverity : 0;
        if (x <= at[0]) return x / at[0];
        for (int i = 0; i + 1 < at.Length; i++)
            if (x <= at[i + 1]) return i + 1 + (x - at[i]) / (at[i + 1] - at[i]);
        int n = at.Length;
        return MathF.Min(MaxSeverity, n + (x - at[n - 1]) / (at[n - 1] - at[n - 2]));
    }

    /// <summary>The two severities combined (CombineP-norm, at most MaxSeverity).</summary>
    public static float Combine(float vertical, float horizontal)
    {
        float a = MathF.Max(0, vertical), b = MathF.Max(0, horizontal);
        float hi = MathF.Max(a, b);
        if (hi <= 0) return 0;
        float lo = MathF.Min(a, b) / hi;   // scaled, so the powers never overflow
        return MathF.Min(MaxSeverity, hi * MathF.Pow(1 + MathF.Pow(lo, CombineP), 1 / CombineP));
    }

    /// <summary>The tier for a severity.</summary>
    public static LandingTier TierOf(float severity) =>
        !float.IsFinite(severity) || severity < 1 ? LandingTier.None : (LandingTier)Math.Min(4, (int)MathF.Floor(severity));

    /// <summary>The speed of a body that falls <paramref name="drop"/> world units starting at <paramref name="downSpeed"/> (units/s,
    /// downward positive): sqrt(v0^2 + 2 g h). For a landing that is placed on the ground in one step (a let-go near the ground).</summary>
    public static float ImpactSpeed(float downSpeed, float drop)
    {
        if (!float.IsFinite(downSpeed) || !float.IsFinite(drop)) return 0;
        float v0 = MathF.Max(0, downSpeed), h = MathF.Max(0, drop);
        return MathF.Sqrt(v0 * v0 + 2 * Gravity * h);
    }

    /// <summary>The pelvis's dip <paramref name="t"/> s after touch-down for a critically damped knee: v t e^(-w t), never deeper than
    /// <paramref name="cap"/> (0 before touch-down or for a broken reading).</summary>
    public static float Dip(float t, float v, float omega, float cap)
    {
        if (!float.IsFinite(t) || !float.IsFinite(v) || !float.IsFinite(omega) || t <= 0 || v <= 0 || omega <= 0) return 0;
        float d = v * t * MathF.Exp(-omega * t);
        if (!float.IsFinite(d)) return 0;
        // a cap that is not a number is no room at all (fuzz find 2026-12-12: MathF.Max(0, NaN) is NaN, and Clamp to NaN left d uncapped);
        // an infinite cap is no cap
        if (float.IsNaN(cap) || cap <= 0) return 0;
        return MathF.Min(MathF.Max(0, d), cap);
    }

    /// <summary>
    /// The plan for a landing at <paramref name="velocity"/> (world units/s; Y up, so a fall has Y below 0) for a body of
    /// <paramref name="scale"/> (1: a standard human). A broken reading (not a number, faster than MaxSpeed) gives <see cref="LandingPlan.Nothing"/>.
    /// </summary>
    public static LandingPlan Plan(Vector3 velocity, float scale = 1f)
    {
        if (!float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) || !float.IsFinite(velocity.Z)) return LandingPlan.Nothing;
        if (!float.IsFinite(scale)) scale = 1;
        scale = Math.Clamp(scale, MinScale, MaxScale);

        float down = MathF.Max(0, -velocity.Y);
        float ground = MathF.Sqrt(velocity.X * velocity.X + velocity.Z * velocity.Z);
        if (!float.IsFinite(ground) || down > MaxSpeed || ground > MaxSpeed) return LandingPlan.Nothing;

        float travel = KneeTravel * scale;
        float peakG = 2 * down * down / (MathF.E * travel) / Gravity;
        float catchSteps = ground * MathF.Sqrt(ComHeight * scale / Gravity) / (StepLength * scale);

        float sv = Severity(peakG, VerticalG), sh = Severity(catchSteps, CatchStepsAt);
        float s = Combine(sv, sh);
        var tier = TierOf(s);

        // the dip: as deep as a SoftG landing needs, between MinDip and the knee travel; w from v / (e d), inside the spring's limits
        float depth = 0, omega = 0, settle = 0;
        if (down > 0 && tier != LandingTier.None)
        {
            depth = Math.Clamp(2 * down * down / (MathF.E * SoftG * Gravity), MinDip * scale, travel);
            omega = Math.Clamp(down / (MathF.E * depth), MinOmega, MaxOmega);
            depth = MathF.Min(depth, down / (MathF.E * omega));   // the clamped spring's real bottom
            settle = SettleK / omega;
        }

        int steps = tier == LandingTier.Stumble ? Math.Clamp((int)MathF.Ceiling(catchSteps), 1, MaxSteps) : 0;
        var dir = ground > 1e-3f ? new Vector2(velocity.X / ground, velocity.Z / ground) : Vector2.Zero;
        return new LandingPlan(true, tier, s, sv, sh, down, ground, peakG, catchSteps, steps, depth, omega, settle, dir);
    }

    /// <summary>The drop height (world units, from rest) whose straight-down landing reaches vertical severity <paramref name="severity"/>
    /// at <paramref name="scale"/>: for the docs and the in-game help (h = v^2 / 2g with v^2 = g e D a / 2).</summary>
    public static float DropFor(float severity, float scale = 1f)
    {
        float g = severity <= 1 ? VerticalG[0] * MathF.Max(0, severity)
            : severity >= VerticalG.Length ? VerticalG[^1] + (severity - VerticalG.Length) * (VerticalG[^1] - VerticalG[^2])
            : VerticalG[(int)severity - 1] + (severity - (int)severity) * (VerticalG[(int)severity] - VerticalG[(int)severity - 1]);
        float v2 = g * Gravity * MathF.E * KneeTravel * Math.Clamp(scale, MinScale, MaxScale) / 2;
        return v2 / (2 * Gravity);
    }

    /// <summary>The ground speed (world units/s) whose landing reaches horizontal severity tier <paramref name="tier"/> (1..4).</summary>
    public static float GroundSpeedFor(int tier, float scale = 1f)
    {
        float s = Math.Clamp(scale, MinScale, MaxScale);
        return CatchStepsAt[Math.Clamp(tier, 1, 4) - 1] * StepLength * s / MathF.Sqrt(ComHeight * s / Gravity);
    }
}
