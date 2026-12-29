// PZA's Motion for Meitou: edge teeter and knock-off (framework step 2 maths, 2026-12-12; author PZA, GPLv3 or later). No Meitou types.
//
// One line across the lip: x is the centre of mass's horizontal position past the support's front edge (the lip, or the toes if they stop
// short of it), positive over the drop; u is its speed toward the drop. The body is a linear inverted pendulum of height H (ComHeight),
// T0 = sqrt(H / g), with its centre of pressure at best on the edge (p = 0):
//   x'' = (x - p) / T0^2,  capture point xi = x + u T0.
// - xi <= -TeeterBand: safe, nothing shows.
// - -TeeterBand < xi <= 0: the body comes to rest before the edge by itself (ankles): it teeters, intensity 0..1 as xi nears 0.
// - 0 < xi <= HipCatch: past what the feet can hold, but a hip / arm windmill (a torque about the centre of mass) brings it back. A torque
//   tau acts like a centre-of-pressure shift R = tau / (m g); bang-bang (+R for t1, -R for t1, the flywheel stopped again) moves the capture
//   point back by R (1 - e^(-t1/T0))^2 at most: HipCatch.
// - xi > HipCatch: it goes over (a hand-over to the game's ragdoll). With the centre of pressure on the edge, the orbital energy
//   E = u^2 / 2 - x^2 / (2 T0^2) is kept, so a body still short of the edge (x < 0) crosses it at speed sqrt(2E) after
//   T0 atanh(-x / (u T0)): the throw for the tumble.
// A drop shallower than MinDrop is a step down, never a fall. A knock-off is the same test after a push changes u.
namespace PZA.Motion.Meitou;

/// <summary>What the edge does to a body.</summary>
public enum EdgeOutcome { Safe = 0, Teeter = 1, Recover = 2, FallOff = 3 }

/// <summary>One edge reading's plan (world units, seconds). <see cref="Valid"/> false: a broken reading, nothing to do.</summary>
public readonly record struct EdgePlan(
    bool Valid,
    EdgeOutcome Outcome,
    float Capture,
    float Margin,
    float Intensity,
    float WindmillSeconds,
    float CrossSeconds,
    float CrossSpeed)
{
    public static readonly EdgePlan Nothing = new(false, EdgeOutcome.Safe, 0, 0, 0, 0, 0, 0);
}

public static class EdgeRules
{
    /// <summary>The shallowest drop that can be fallen off (1.5 m, WASD's ledge-fall MinFall): anything less is a step down.</summary>
    public const float MinDrop = 15f;
    /// <summary>How far inside the edge a capture point starts to teeter, world units at scale 1 (30 cm).</summary>
    public const float TeeterBand = 3f;
    /// <summary>The hip / arm windmill's centre-of-pressure shift R = tau / (m g), world units at scale 1 (17 cm: about 120 N m for a 70 kg
    /// body), and how long each half of its bang-bang lasts (s; the flywheel's angle limit, sqrt(theta J / tau) for 0.5 rad, 12 kg m^2).</summary>
    public const float HipReach = 1.7f, HipSeconds = 0.22f;
    /// <summary>Positions past the edge and speeds above these (world units, units/s) are a teleport or a broken reading.</summary>
    public const float MaxReach = 200f, MaxSpeed = 2000f;

    /// <summary>T0 = sqrt(H / g) for a body of <paramref name="scale"/>.</summary>
    public static float T0(float scale = 1f) =>
        MathF.Sqrt(LandingRules.ComHeight * Math.Clamp(float.IsFinite(scale) ? scale : 1f, LandingRules.MinScale, LandingRules.MaxScale) / LandingRules.Gravity);

    /// <summary>How far past the edge (world units) the hip / arm windmill can still bring a capture point back: R (1 - e^(-t1/T0))^2.</summary>
    public static float HipCatch(float scale = 1f)
    {
        float s = Math.Clamp(float.IsFinite(scale) ? scale : 1f, LandingRules.MinScale, LandingRules.MaxScale);
        float a = HipSeconds / T0(s);
        float k = 1 - MathF.Exp(-a);
        return HipReach * s * k * k;
    }

    /// <summary>
    /// The plan for a body whose centre of mass is <paramref name="x"/> past the edge (negative: still over the feet) moving at
    /// <paramref name="u"/> toward the drop, over a drop <paramref name="depth"/> deep, body scale <paramref name="scale"/>.
    /// </summary>
    public static EdgePlan Plan(float x, float u, float depth, float scale = 1f)
    {
        if (!float.IsFinite(x) || !float.IsFinite(u) || MathF.Abs(x) > MaxReach || MathF.Abs(u) > MaxSpeed) return EdgePlan.Nothing;
        if (!float.IsFinite(scale)) scale = 1;
        float s = Math.Clamp(scale, LandingRules.MinScale, LandingRules.MaxScale);
        float t0 = T0(s), band = TeeterBand * s, catchAt = HipCatch(s);
        float xi = x + u * t0;

        // a step down, not a fall: nothing to teeter over (a broken depth counts as none)
        if (!float.IsFinite(depth) || depth < MinDrop) return new EdgePlan(true, EdgeOutcome.Safe, xi, -xi, 0, 0, 0, 0);

        if (xi <= -band) return new EdgePlan(true, EdgeOutcome.Safe, xi, -xi, 0, 0, 0, 0);
        if (xi <= 0) return new EdgePlan(true, EdgeOutcome.Teeter, xi, -xi, Math.Clamp((xi + band) / band, 0, 1), 0, 0, 0);
        if (xi <= catchAt) return new EdgePlan(true, EdgeOutcome.Recover, xi, catchAt - xi, 1, 2 * HipSeconds, 0, 0);

        // over: when and how fast the centre of mass crosses the edge (centre of pressure on the edge, orbital energy kept)
        float cross = 0, speed = MathF.Max(0, u);
        if (x < 0)
        {
            float e2 = u * u - x * x / (t0 * t0);              // 2E > 0, since xi > 0 and x < 0 mean u T0 > -x
            speed = MathF.Sqrt(MathF.Max(0, e2));
            float r = Math.Clamp(-x / (u * t0), 0, 0.999999f);
            cross = t0 * MathF.Atanh(r);
        }
        return new EdgePlan(true, EdgeOutcome.FallOff, xi, catchAt - xi, 1, 0, cross, speed);
    }

    /// <summary>
    /// A push at the edge: a body standing <paramref name="inside"/> world units short of it (centre of mass over the feet, not moving) given
    /// <paramref name="push"/> units/s toward the drop (a hit, a blast; negative: away). The same plan as a body moving at that speed.
    /// </summary>
    public static EdgePlan KnockOff(float inside, float push, float depth, float scale = 1f) =>
        Plan(-MathF.Max(0, float.IsFinite(inside) ? inside : float.NaN), push, depth, scale);

    /// <summary>The least push (units/s) that sends a body standing <paramref name="inside"/> short of the edge over it:
    /// (inside + HipCatch) / T0. For the docs and the in-game help.</summary>
    public static float PushToFall(float inside, float scale = 1f) => (MathF.Max(0, inside) + HipCatch(scale)) / T0(scale);
}
