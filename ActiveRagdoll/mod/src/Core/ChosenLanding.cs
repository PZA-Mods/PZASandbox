// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
using System.Numerics;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou.Core;

/// <summary>0.14.0: a landing whose tier the calling mod chose (its falls follow its own gravity, so the speed alone grades them wrongly).</summary>
public static class ChosenLanding
{
    /// <summary>Speed the dip is drawn for when the reading is softer than any landing that shows (world units/s at body scale 1).</summary>
    const float LeastDownSpeed = 30f;

    /// <summary>A tier's name ("Absorb", "Stumble", "Brace", "Knockdown", "None"; case does not matter).</summary>
    public static bool TryTier(string? name, out LandingTier tier)
    {
        foreach (var t in Enum.GetValues<LandingTier>())
            if (string.Equals(name, t.ToString(), StringComparison.OrdinalIgnoreCase)) { tier = t; return true; }
        tier = LandingTier.None;
        return false;
    }

    /// <summary>The landing's plan with <paramref name="tier"/> in place of its own; severities are kept inside that tier.</summary>
    public static LandingPlan Plan(Vector3 velocity, float scale, LandingTier tier)
    {
        var plan = LandingRules.Plan(velocity, scale);
        if (!plan.Valid || plan.Tier == tier) return plan;
        if (plan.Tier == LandingTier.None)
        {
            float size = float.IsFinite(scale) ? Math.Clamp(scale, LandingRules.MinScale, LandingRules.MaxScale) : 1f;
            plan = LandingRules.Plan(velocity with { Y = -LeastDownSpeed * MathF.Sqrt(size) }, scale);
        }
        float low = (int)tier, high = low + 0.99f;
        int steps = tier == LandingTier.Stumble ? Math.Clamp((int)MathF.Ceiling(plan.CatchSteps), 1, LandingRules.MaxSteps) : 0;
        return plan with
        {
            Tier = tier, Steps = steps, Severity = Math.Clamp(plan.Severity, low, high),
            VerticalSeverity = MathF.Min(plan.VerticalSeverity, high), HorizontalSeverity = MathF.Min(plan.HorizontalSeverity, high),
        };
    }
}
