// PZA's Motion for Meitou: procedural hip-pivot turning and centripetal lean (Little Polygon Locomotion Part 1 pattern).
// Author: PZA. Licence: GPLv3 or later.
// Pure math (no Meitou types): compiled into ActiveRagdoll and WASD.
// - Critically-damped spring (DampSpring) lags the pelvis yaw smoothly behind the character's facing yaw while turning,
//   so the chest/head lead into the turn and the hips pivot through to follow.
// - Horizontal acceleration (centripetal during a turn, forward/back on start/stop) produces a subtle smoothed lean (Up x Accel).
// - Two-bone leg IK (SolveTwoBoneLeg) keeps the feet pinned to their ground positions during the hip pivot/lean (natural knee bends).
using System.Numerics;

namespace PZA.Motion.Meitou;

/// <summary>Per-character state for procedural hip-pivot turning and acceleration lean.</summary>
public struct TurnHipState
{
    public bool Initialized;
    public Vector3 PrevPos;
    public float PrevYaw;
    public Vector3 Velocity;
    public Vector3 SmoothAccel;
    public Vector3 SmoothAccelVel;
    public float HipYaw;
    public float HipYawVel;
}

/// <summary>Model-space hip pivot and lean output for one frame (Kenshi Bip01: +Y up, +Z forward, +X left).</summary>
public readonly record struct TurnHipOutput(
    /// <summary>Signed yaw lag of the pelvis relative to the character's facing (radians, clamped to [-MaxHipLagRad, +MaxHipLagRad]).</summary>
    float HipLagRad,
    /// <summary>Unit lean axis in model space (horizontal plane), derived from Up x Accel.</summary>
    Vector3 LeanAxisModel,
    /// <summary>Lean angle in radians around <see cref="LeanAxisModel"/> (clamped to [0, MaxLeanRad]).</summary>
    float LeanAngleRad,
    /// <summary>True when either hip yaw lag or lean is large enough to be worth posing.</summary>
    bool Active);

public static class TurnHipRules
{
    /// <summary>Maximum pelvis yaw lag behind facing (28 deg in radians).</summary>
    public const float MaxHipLagRad = 28f * MathF.PI / 180f;
    /// <summary>Maximum centripetal/acceleration lean angle (12 deg in radians).</summary>
    public const float MaxLeanRad = 12f * MathF.PI / 180f;
    /// <summary>Critically-damped spring time constant (s) for hip yaw catch-up and acceleration lean smoothing.</summary>
    public const float HipLagDuration = 0.14f;
    public const float LeanSmoothDuration = 0.22f;
    /// <summary>Radians of lean per (world-unit/s^2) of horizontal acceleration (10 u = 1 m; 100 u/s^2 = 1 g -> ~10 deg).</summary>
    public const float LeanPerAccel = 0.00175f;
    /// <summary>Single-step displacement above which the character is treated as teleported and state resets cleanly (world units).</summary>
    public const float TeleportResetDist = 60f;
    /// <summary>Minimum visible threshold below which Active is false (avoids posing idle characters).</summary>
    public const float ActiveLagThreshold = 0.012f;
    public const float ActiveLeanThreshold = 0.008f;

    /// <summary>Wraps an angle (radians) into (-pi, pi]. Non-finite returns 0.</summary>
    public static float WrapAngle(float rad)
    {
        if (!float.IsFinite(rad)) return 0f;
        float a = MathF.IEEERemainder(rad, 2f * MathF.PI);
        return float.IsFinite(a) ? a : 0f;
    }

    /// <summary>
    /// Critically-damped spring (Little Polygon / Game Programming Gems 4): unconditionally stable for any dt >= 0,
    /// zero overshoot when starting from rest.
    /// </summary>
    public static void DampSpring(ref float value, ref float speed, float target, float duration, float dt)
    {
        if (!float.IsFinite(value)) value = 0f;
        if (!float.IsFinite(speed)) speed = 0f;
        if (!float.IsFinite(target)) target = value;
        if (!float.IsFinite(dt) || dt <= 0f) return;
        float d = float.IsFinite(duration) ? MathF.Max(0.01f, duration) : 0.15f;
        float step = MathF.Min(dt, 0.25f);
        float omega = 2f / d;
        float exp = MathF.Exp(-omega * step);
        float change = value - target;
        float temp = (speed + change * omega) * step;
        speed = (speed - temp * omega) * exp;
        value = target + (change + temp) * exp;
    }

    /// <summary>
    /// Advances one character's hip-pivot and centripetal lean state over <paramref name="dt"/> seconds, from a position that is new on every
    /// call. A game position that steps with the ticks goes through <see cref="TickMotion"/> and <see cref="StepWith"/> instead.
    /// </summary>
    public static TurnHipOutput Step(ref TurnHipState s, Vector3 worldPos, float worldYaw, float dt)
    {
        if (!Finite(worldPos) || !float.IsFinite(worldYaw))
            return new TurnHipOutput(0f, Vector3.UnitX, 0f, false);

        float yaw = WrapAngle(worldYaw);
        if (!s.Initialized || !Finite(s.PrevPos) || Vector3.DistanceSquared(worldPos, s.PrevPos) > TeleportResetDist * TeleportResetDist)
        {
            s = new TurnHipState
            {
                Initialized = true,
                PrevPos = worldPos,
                PrevYaw = yaw,
                HipYaw = yaw,
            };
            return new TurnHipOutput(0f, Vector3.UnitX, 0f, false);
        }

        if (!float.IsFinite(dt) || dt <= 1e-5f)
        {
            float lag0 = Math.Clamp(WrapAngle(s.HipYaw - yaw), -MaxHipLagRad, MaxHipLagRad);
            return BuildOutput(lag0, s.SmoothAccel, yaw);
        }

        float step = MathF.Min(dt, 0.25f);

        // Horizontal velocity & acceleration (centripetal during a turn, forward/back on start/stop).
        Vector3 vel = new((worldPos.X - s.PrevPos.X) / step, 0f, (worldPos.Z - s.PrevPos.Z) / step);
        Vector3 rawAccel = new((vel.X - s.Velocity.X) / step, 0f, (vel.Z - s.Velocity.Z) / step);
        s.PrevPos = worldPos;
        s.Velocity = vel;
        return Advance(ref s, rawAccel, yaw, step);
    }

    /// <summary>
    /// The same step from an acceleration measured elsewhere (<see cref="TickMotion"/>) and the yaw the body is drawn at.
    /// </summary>
    public static TurnHipOutput StepWith(ref TurnHipState s, Vector3 worldAccel, float drawnYaw, float dt)
    {
        if (!Finite(worldAccel) || !float.IsFinite(drawnYaw))
            return new TurnHipOutput(0f, Vector3.UnitX, 0f, false);

        float yaw = WrapAngle(drawnYaw);
        if (!s.Initialized)
        {
            s = new TurnHipState { Initialized = true, PrevYaw = yaw, HipYaw = yaw };
            return new TurnHipOutput(0f, Vector3.UnitX, 0f, false);
        }

        if (!float.IsFinite(dt) || dt <= 1e-5f)
            return BuildOutput(Math.Clamp(WrapAngle(s.HipYaw - yaw), -MaxHipLagRad, MaxHipLagRad), s.SmoothAccel, yaw);
        return Advance(ref s, new Vector3(worldAccel.X, 0f, worldAccel.Z), yaw, MathF.Min(dt, 0.25f));
    }

    static TurnHipOutput Advance(ref TurnHipState s, Vector3 rawAccel, float yaw, float step)
    {
        // Clamp extreme impulse spikes from navmesh snaps.
        float rawLen = rawAccel.Length();
        if (rawLen > 400f) rawAccel *= 400f / rawLen;

        float ax = s.SmoothAccel.X, vx = s.SmoothAccelVel.X;
        float az = s.SmoothAccel.Z, vz = s.SmoothAccelVel.Z;
        DampSpring(ref ax, ref vx, rawAccel.X, LeanSmoothDuration, step);
        DampSpring(ref az, ref vz, rawAccel.Z, LeanSmoothDuration, step);
        s.SmoothAccel = new Vector3(ax, 0f, az);
        s.SmoothAccelVel = new Vector3(vx, 0f, vz);

        // Critically-damped hip yaw chasing the character's facing yaw.
        float deltaYaw = WrapAngle(yaw - s.HipYaw);
        float hipTarget = s.HipYaw + deltaYaw;
        DampSpring(ref s.HipYaw, ref s.HipYawVel, hipTarget, HipLagDuration, step);
        s.HipYaw = WrapAngle(s.HipYaw);

        s.PrevYaw = yaw;

        float hipLag = Math.Clamp(WrapAngle(s.HipYaw - yaw), -MaxHipLagRad, MaxHipLagRad);
        return BuildOutput(hipLag, s.SmoothAccel, yaw);
    }

    static TurnHipOutput BuildOutput(float hipLag, Vector3 smoothAccelWorld, float worldYaw)
    {
        // Lean axis = Up x Accel (world space), then transformed into model space (Meitou yaw 0 faces +Z, RotateY(-yaw)).
        Vector3 leanWorld = Vector3.Cross(Vector3.UnitY, smoothAccelWorld);
        float leanMag = leanWorld.Length();
        float leanAngle = Math.Clamp(leanMag * LeanPerAccel, 0f, MaxLeanRad);
        Vector3 leanAxisModel = Vector3.UnitX;
        if (leanMag > 1e-4f && leanAngle > 1e-4f)
        {
            Vector3 lw = leanWorld / leanMag;
            float c = MathF.Cos(-worldYaw), s = MathF.Sin(-worldYaw);
            leanAxisModel = Vector3.Normalize(new Vector3(lw.X * c + lw.Z * s, 0f, -lw.X * s + lw.Z * c));
        }
        bool active = MathF.Abs(hipLag) > ActiveLagThreshold || leanAngle > ActiveLeanThreshold;
        return new TurnHipOutput(hipLag, leanAxisModel, leanAngle, active);
    }

    /// <summary>
    /// Analytic two-bone IK for a leg (hip -> knee -> ankle) in model space.
    /// Returns the new knee and ankle positions keeping exact segment lengths (l1, l2) with the knee bending toward <paramref name="poleHint"/>.
    /// </summary>
    public static (Vector3 Knee, Vector3 Ankle) SolveTwoBoneLeg(Vector3 hip, Vector3 knee0, Vector3 ankle0, Vector3 targetAnkle, Vector3 poleHint)
    {
        if (!Finite(hip) || !Finite(knee0) || !Finite(ankle0) || !Finite(targetAnkle))
            return (knee0, ankle0);
        float l1 = Vector3.Distance(hip, knee0);
        float l2 = Vector3.Distance(knee0, ankle0);
        if (l1 < 0.05f || l2 < 0.05f) return (knee0, ankle0);

        Vector3 toGoal = targetAnkle - hip;
        float d = toGoal.Length();
        if (d < 1e-4f) return (knee0, ankle0);
        Vector3 ax = toGoal / d;
        float minD = MathF.Abs(l1 - l2) + 0.02f;
        float maxD = l1 + l2 - 0.01f;
        d = Math.Clamp(d, minD, maxD);
        Vector3 ankle = hip + ax * d;

        float a = (l1 * l1 - l2 * l2 + d * d) / (2f * d);
        float hSq = MathF.Max(0f, l1 * l1 - a * a);
        float h = MathF.Sqrt(hSq);

        Vector3 pole = Finite(poleHint) ? (poleHint - hip) : (knee0 - hip);
        pole -= ax * Vector3.Dot(pole, ax);
        if (pole.LengthSquared() < 1e-6f) pole = Vector3.UnitZ - ax * Vector3.Dot(Vector3.UnitZ, ax);
        if (pole.LengthSquared() < 1e-6f) pole = Vector3.UnitX;
        pole = Vector3.Normalize(pole);

        Vector3 knee = hip + ax * a + pole * h;
        return (knee, ankle);
    }

    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
