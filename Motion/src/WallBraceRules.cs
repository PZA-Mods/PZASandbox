// PZA's Motion for Meitou: procedural Hand-on-Wall / Railing / Post Brace IK rules.
// Author: PZA. Licence: GPLv3 or later.
// Pure math (no game types): when a standing or slow-walking character is beside a vertical wall, railing, or post,
// smoothly reaches the near hand out to rest/brace against the surface (fades out cleanly at run speed or when stepping away).
using System.Numerics;

namespace PZA.Motion.Meitou;

public struct WallBraceState
{
    public bool Initialized;
    public float LeftWeight;
    public float RightWeight;
    public Vector3 LeftTargetModel;
    public Vector3 RightTargetModel;
    public Vector3 LeftNormalModel;
    public Vector3 RightNormalModel;
}

public readonly record struct WallBraceOutput(
    float LeftWeight,
    Vector3 LeftTargetModel,
    Vector3 LeftNormalModel,
    float RightWeight,
    Vector3 RightTargetModel,
    Vector3 RightNormalModel,
    bool Active);

public static class WallBraceRules
{
    /// <summary>Lateral reach envelope from character center (model units, 10 = 1 m).</summary>
    public const float MinWallDist = 2.5f;
    public const float MaxWallDist = 5.2f;

    /// <summary>Horizontal speed (u/s) above which wall-brace fades out so walking/WASD characters keep normal arm swing.</summary>
    public const float SpeedFadeStart = 4f;
    public const float SpeedFadeEnd = 14f;

    /// <summary>Blend-in / blend-out exponential rates (1/s).</summary>
    public const float BlendInRate = 4.5f;
    public const float BlendOutRate = 8.5f;
    public const float TargetSmoothRate = 14f;

    /// <summary>Palm offset off the wall surface along its normal so fingers/palm rest on the surface without clipping inside.</summary>
    public const float PalmSurfaceOffset = 0.35f;

    public const float ActiveWeightThreshold = 0.02f;

    /// <summary>
    /// Steps wall/railing brace IK state from left and right lateral raycast results (already in model space: +X left, +Y up, +Z forward).
    /// </summary>
    public static WallBraceOutput Step(
        ref WallBraceState s,
        bool leftHit, Vector3 leftHitModel, Vector3 leftNormalModel,
        bool rightHit, Vector3 rightHitModel, Vector3 rightNormalModel,
        float horizSpeed,
        float dt)
    {
        float speedFactor = SpeedGate(horizSpeed);

        // Validate wall hits: must be reasonably vertical (|normal.Y| < 0.55) and within comfortable arm reach.
        bool lValid = speedFactor > 0.01f && IsValidContact(leftHit, leftHitModel, leftNormalModel, isLeft: true);
        bool rValid = speedFactor > 0.01f && IsValidContact(rightHit, rightHitModel, rightNormalModel, isLeft: false);
        // In narrow doorways/corridors where walls are on both sides, only brace the single nearer wall.
        if (lValid && rValid)
        {
            if (leftHitModel.X <= -rightHitModel.X) rValid = false;
            else lValid = false;
        }

        Vector3 lGoal = lValid ? leftHitModel + SafeNormalize(leftNormalModel) * PalmSurfaceOffset : s.LeftTargetModel;
        Vector3 rGoal = rValid ? rightHitModel + SafeNormalize(rightNormalModel) * PalmSurfaceOffset : s.RightTargetModel;
        Vector3 lNorm = lValid ? SafeNormalize(leftNormalModel) : Vector3.UnitX;
        Vector3 rNorm = rValid ? SafeNormalize(rightNormalModel) : -Vector3.UnitX;

        float wantL = lValid ? speedFactor : 0f;
        float wantR = rValid ? speedFactor : 0f;

        if (!s.Initialized)
        {
            s = new WallBraceState
            {
                Initialized = true,
                LeftWeight = 0f,
                RightWeight = 0f,
                LeftTargetModel = lValid ? lGoal : new Vector3(3.5f, 11f, 1.5f),
                RightTargetModel = rValid ? rGoal : new Vector3(-3.5f, 11f, 1.5f),
                LeftNormalModel = lNorm,
                RightNormalModel = rNorm,
            };
        }

        if (float.IsFinite(dt) && dt > 1e-5f)
        {
            float step = MathF.Min(dt, 0.25f);
            float kL = 1f - MathF.Exp(-(wantL > s.LeftWeight ? BlendInRate : BlendOutRate) * step);
            float kR = 1f - MathF.Exp(-(wantR > s.RightWeight ? BlendInRate : BlendOutRate) * step);
            float kt = 1f - MathF.Exp(-TargetSmoothRate * step);

            s.LeftWeight = Math.Clamp(s.LeftWeight + (wantL - s.LeftWeight) * kL, 0f, 1f);
            s.RightWeight = Math.Clamp(s.RightWeight + (wantR - s.RightWeight) * kR, 0f, 1f);

            if (lValid)
            {
                s.LeftTargetModel = s.LeftWeight < 0.05f ? lGoal : Vector3.Lerp(s.LeftTargetModel, lGoal, kt);
                s.LeftNormalModel = SafeNormalize(Vector3.Lerp(s.LeftNormalModel, lNorm, kt));
            }
            if (rValid)
            {
                s.RightTargetModel = s.RightWeight < 0.05f ? rGoal : Vector3.Lerp(s.RightTargetModel, rGoal, kt);
                s.RightNormalModel = SafeNormalize(Vector3.Lerp(s.RightNormalModel, rNorm, kt));
            }
        }

        bool active = s.LeftWeight > ActiveWeightThreshold || s.RightWeight > ActiveWeightThreshold;
        return new WallBraceOutput(
            s.LeftWeight, s.LeftTargetModel, s.LeftNormalModel,
            s.RightWeight, s.RightTargetModel, s.RightNormalModel,
            active);
    }

    static float SpeedGate(float speed)
    {
        if (!float.IsFinite(speed) || speed <= SpeedFadeStart) return 1f;
        if (speed >= SpeedFadeEnd) return 0f;
        float t = (speed - SpeedFadeStart) / (SpeedFadeEnd - SpeedFadeStart);
        return 1f - t * t * (3f - 2f * t);
    }

    static bool IsValidContact(bool hit, Vector3 p, Vector3 n, bool isLeft)
    {
        if (!hit || !Finite(p) || !Finite(n)) return false;
        if (MathF.Abs(n.Y) > 0.65f) return false; // ignore floors/ceilings; allow walls, railings, sloped posts
        float lat = isLeft ? p.X : -p.X;
        if (lat < MinWallDist || lat > MaxWallDist) return false;
        if (p.Y < 7.0f || p.Y > 15.0f) return false; // waist-to-shoulder height
        return true;
    }

    static Vector3 SafeNormalize(Vector3 v)
    {
        if (!Finite(v)) return Vector3.UnitX;
        float ls = v.LengthSquared();
        return ls > 1e-8f ? v / MathF.Sqrt(ls) : Vector3.UnitX;
    }

    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
