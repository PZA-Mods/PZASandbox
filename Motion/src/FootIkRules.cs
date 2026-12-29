// PZA's Motion for Meitou: procedural foot-placement IK rules for stairs, ramps, and uneven terrain.
// Author: PZA. Licence: GPLv3 or later.
// Pure math (no game types): computes smooth pelvis drop, per-foot vertical targets, swing-phase ground-lock fade,
// and clamped ankle slope alignment (paired with TurnHipRules.SolveTwoBoneLeg).
using System.Numerics;

namespace PZA.Motion.Meitou;

public struct FootIkState
{
    public bool Initialized;
    public float PelvisOffset;
    public float LeftOffset;
    public float RightOffset;
    public Vector3 LeftNormal;
    public Vector3 RightNormal;
}

public readonly record struct FootIkOutput(
    float PelvisOffset,
    float LeftFootTargetY,
    float RightFootTargetY,
    Vector3 LeftNormalModel,
    Vector3 RightNormalModel,
    float HipRollRad,
    bool Active);

public static class FootIkRules
{
    /// <summary>Maximum step-up and step-down (model units, 10 = 1 m) handled by foot IK (prevents kneeling/crawling on steep hills).</summary>
    public const float MaxStepUp = 2.4f;
    public const float MaxStepDown = 2.6f;
    public const float MaxPelvisDrop = 2.2f;
    public const float MaxPelvisLift = 0.8f;
    /// <summary>Maximum vertical spread between left and right feet before clamping (prevents >60 deg extreme knee fold on steep slopes).</summary>
    public const float MaxFootSpread = 3.0f;

    /// <summary>Maximum ankle slope tilt (radians, ~25 deg — natural on hills without breaking ankles).</summary>
    public const float MaxAnkleTiltRad = 0.44f;

    /// <summary>Maximum subtle hip roll (radians, ~5 deg) toward the lower foot on stairs/slopes.</summary>
    public const float MaxHipRollRad = 0.087f;

    /// <summary>Foot height above animated root where swing-phase ground-lock fades from 1 to 0.</summary>
    public const float FootLiftFadeStart = 1.0f;
    public const float FootLiftFadeEnd = 3.5f;

    /// <summary>Smooth exponential rates (1/s) for pelvis, foot offsets, and surface normals.</summary>
    public const float PelvisRate = 10f;
    public const float FootRate = 14f;
    public const float NormalRate = 10f;

    /// <summary>Minimum offset (units) or normal tilt (cos) required to activate Foot IK (zero cost on flat ground).</summary>
    public const float ActiveOffsetThreshold = 0.08f;
    public const float ActiveNormalCosThreshold = 0.9985f; // ~3.1 deg slope

    /// <summary>
    /// Steps one character's foot-placement IK state from per-foot world ground raycast hits.
    /// <paramref name="rootY"/> is the character's world root Y; <paramref name="worldYaw"/> is facing yaw (radians, 0 = +Z).
    /// </summary>
    public static FootIkOutput Step(
        ref FootIkState s,
        float rootY,
        float worldYaw,
        bool leftHit,
        float leftGroundY,
        Vector3 leftNormalWorld,
        bool rightHit,
        float rightGroundY,
        Vector3 rightNormalWorld,
        float dt)
    {
        if (!float.IsFinite(rootY) || !float.IsFinite(worldYaw))
            return Inactive();

        float rawL = leftHit && float.IsFinite(leftGroundY) ? Math.Clamp(leftGroundY - rootY, -MaxStepDown, MaxStepUp) : 0f;
        float rawR = rightHit && float.IsFinite(rightGroundY) ? Math.Clamp(rightGroundY - rootY, -MaxStepDown, MaxStepUp) : 0f;
        // Clamp extreme left/right height spread on steep hillsides so neither knee folds past a natural athletic stance.
        float spread = rawL - rawR;
        if (MathF.Abs(spread) > MaxFootSpread)
        {
            float mid = 0.5f * (rawL + rawR);
            float half = 0.5f * MaxFootSpread;
            rawL = spread > 0f ? mid + half : mid - half;
            rawR = spread > 0f ? mid - half : mid + half;
        }
        float rawPelvis = Math.Clamp(MathF.Min(rawL, rawR), -MaxPelvisDrop, MaxPelvisLift);

        Vector3 nL = leftHit ? ToModelNormal(leftNormalWorld, worldYaw) : Vector3.UnitY;
        Vector3 nR = rightHit ? ToModelNormal(rightNormalWorld, worldYaw) : Vector3.UnitY;

        if (!s.Initialized || !float.IsFinite(s.PelvisOffset) || !float.IsFinite(s.LeftOffset) || !float.IsFinite(s.RightOffset))
        {
            s = new FootIkState
            {
                Initialized = true,
                PelvisOffset = rawPelvis,
                LeftOffset = rawL,
                RightOffset = rawR,
                LeftNormal = nL,
                RightNormal = nR,
            };
        }
        else if (float.IsFinite(dt) && dt > 1e-5f)
        {
            float step = MathF.Min(dt, 0.25f);
            float kp = 1f - MathF.Exp(-PelvisRate * step);
            float kf = 1f - MathF.Exp(-FootRate * step);
            float kn = 1f - MathF.Exp(-NormalRate * step);
            s.PelvisOffset += (rawPelvis - s.PelvisOffset) * kp;
            s.LeftOffset += (rawL - s.LeftOffset) * kf;
            s.RightOffset += (rawR - s.RightOffset) * kf;
            s.LeftNormal = SafeNormalize(Vector3.Lerp(s.LeftNormal, nL, kn));
            s.RightNormal = SafeNormalize(Vector3.Lerp(s.RightNormal, nR, kn));
        }

        bool active = MathF.Abs(s.PelvisOffset) > ActiveOffsetThreshold
                      || MathF.Abs(s.LeftOffset) > ActiveOffsetThreshold
                      || MathF.Abs(s.RightOffset) > ActiveOffsetThreshold
                      || s.LeftNormal.Y < ActiveNormalCosThreshold
                      || s.RightNormal.Y < ActiveNormalCosThreshold;

        // Subtle hip roll toward the lower step (+Z forward, +X left -> positive roll around +Z drops left hip, raises right hip).
        float footDiff = s.RightOffset - s.LeftOffset; // > 0 when right foot is higher (left hip drops slightly)
        float hipRoll = Math.Clamp(footDiff * 0.025f, -MaxHipRollRad, MaxHipRollRad);

        return new FootIkOutput(s.PelvisOffset, s.LeftOffset, s.RightOffset, s.LeftNormal, s.RightNormal, hipRoll, active);
    }

    /// <summary>
    /// Combines a heel and toe ground raycast for one foot into a smoothed ground height and slope normal,
    /// preventing stair-lip height jumps when standing across a tread edge.
    /// </summary>
    public static (bool Hit, float GroundY, Vector3 NormalWorld) CombineHeelToe(
        bool heelHit, float heelY, Vector3 heelNormal,
        bool toeHit, float toeY, Vector3 toeNormal,
        Vector3 forwardWorld, float heelToToeDist = 1.4f)
    {
        if (!heelHit && !toeHit) return (false, 0f, Vector3.UnitY);
        if (heelHit && !toeHit) return (true, heelY, SafeNormalize(heelNormal));
        if (!heelHit && toeHit) return (true, toeY, SafeNormalize(toeNormal));

        // Reject wild cliff drops between heel and toe (> 4.0 units) by preferring the higher support surface.
        float dy = toeY - heelY;
        if (MathF.Abs(dy) > 4.0f)
            return heelY >= toeY ? (true, heelY, SafeNormalize(heelNormal)) : (true, toeY, SafeNormalize(toeNormal));

        float avgY = 0.55f * heelY + 0.45f * toeY;
        Vector3 avgNorm = SafeNormalize(heelNormal + toeNormal);

        // Blend in the empirical pitch slope from heel->toe so stepped treads get a natural ankle angle.
        if (Finite(forwardWorld) && forwardWorld.LengthSquared() > 1e-4f && heelToToeDist > 0.2f)
        {
            Vector3 f = Vector3.Normalize(new Vector3(forwardWorld.X, 0f, forwardWorld.Z));
            Vector3 tangent = Vector3.Normalize(f * heelToToeDist + new Vector3(0f, Math.Clamp(dy, -1.8f, 1.8f), 0f));
            Vector3 right = Vector3.Cross(Vector3.UnitY, f);
            Vector3 spanNorm = SafeNormalize(Vector3.Cross(tangent, right));
            if (spanNorm.Y > 0.4f)
                avgNorm = SafeNormalize(Vector3.Lerp(avgNorm, spanNorm, 0.45f));
        }
        return (true, avgY, avgNorm);
    }

    /// <summary>1 when the animated foot is planted near the ground, smoothly fading to 0 while lifted mid-stride.</summary>
    public static float GroundLockWeight(float animFootYAboveRoot)
    {
        if (!float.IsFinite(animFootYAboveRoot) || animFootYAboveRoot <= FootLiftFadeStart) return 1f;
        if (animFootYAboveRoot >= FootLiftFadeEnd) return 0f;
        float t = (animFootYAboveRoot - FootLiftFadeStart) / (FootLiftFadeEnd - FootLiftFadeStart);
        // Smoothstep fade-out
        return 1f - t * t * (3f - 2f * t);
    }

    /// <summary>Shortest-arc ankle slope alignment rotation from +Y to <paramref name="normalModel"/>, clamped to <see cref="MaxAnkleTiltRad"/>.</summary>
    public static Quaternion AnkleTiltRotation(Vector3 normalModel)
    {
        Vector3 n = SafeNormalize(normalModel);
        float dot = Math.Clamp(n.Y, -1f, 1f);
        if (dot >= 0.99995f) return Quaternion.Identity;
        Vector3 axis = Vector3.Cross(Vector3.UnitY, n);
        float axisLen = axis.Length();
        if (axisLen < 1e-5f) return Quaternion.Identity;
        float angle = MathF.Min(MathF.Acos(dot), MaxAnkleTiltRad);
        return Quaternion.CreateFromAxisAngle(axis / axisLen, angle);
    }

    static Vector3 ToModelNormal(Vector3 worldNormal, float worldYaw)
    {
        if (!Finite(worldNormal) || worldNormal.LengthSquared() < 1e-6f) return Vector3.UnitY;
        Vector3 n = Vector3.Normalize(worldNormal);
        if (n.Y < 0.2f) return Vector3.UnitY; // reject vertical walls / overhangs
        float c = MathF.Cos(-worldYaw), s = MathF.Sin(-worldYaw);
        return SafeNormalize(new Vector3(n.X * c + n.Z * s, n.Y, -n.X * s + n.Z * c));
    }

    static Vector3 SafeNormalize(Vector3 v)
    {
        if (!Finite(v)) return Vector3.UnitY;
        float ls = v.LengthSquared();
        return ls > 1e-8f ? v / MathF.Sqrt(ls) : Vector3.UnitY;
    }

    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    static FootIkOutput Inactive() => new(0f, 0f, 0f, Vector3.UnitY, Vector3.UnitY, 0f, false);
}
