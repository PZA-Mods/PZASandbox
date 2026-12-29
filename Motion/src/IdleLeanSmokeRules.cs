// PZA's Motion for Meitou: procedural Idle Wall-Lean & Smoking rules (e.g., Swampers leaning on walls/posts and smoking).
// Author: PZA. Licence: GPLv3 or later.
// Pure math (no game types): when an idle character stands beside (or with their back to) a vertical wall, railing, or post,
// smoothly blends into a relaxed lean posture while the free arm runs a natural rest -> raise-to-mouth -> inhale -> lower-and-exhale
// smoking cycle with deterministic per-character timing. Fades out immediately on movement, combat, or hits.
using System.Numerics;

namespace PZA.Motion.Meitou;

public enum SmokePhase
{
    IdleRest = 0,
    RaiseToMouth = 1,
    Inhale = 2,
    LowerAndExhale = 3,
}

public struct IdleLeanSmokeState
{
    public bool Initialized;
    public float IdleSeconds;
    public float LeanWeight;
    public int WallSide;          // -1 = wall on left (+X), +1 = wall on right (-X), 0 = wall behind (-Z)
    public Vector3 AnchorModel;
    public float CycleTime;
    public float CycleDuration;
}

public readonly record struct IdleLeanSmokeOutput(
    float LeanWeight,
    int WallSide,
    bool Smoking,
    int SmokeSide,                // 0 = left hand, 1 = right hand (always free arm opposite leaning shoulder)
    SmokePhase Phase,
    float SmokeLift,              // 0 = relaxed rest near chest/hip, 1 = raised to mouth
    float EmberGlow,              // 0.25..1.0 glow intensity at spliff tip
    float ExhaleWeight,           // 0..1 smoke exhale pulse from mouth
    Vector3 LeanAnchorModel,      // wall surface anchor for leaning elbow/hand
    Vector3 PelvisShiftModel,     // subtle shift toward wall + relaxed drop
    float SpineRollRad,           // relaxed lean into wall
    float SpinePitchRad,          // subtle slouch / inhale chest lift
    float HeadPitchRad,           // nod down on raise, tilt up on exhale
    float HeadYawRad,             // slight look toward hand on raise, away on exhale
    bool Active);

public static class IdleLeanSmokeRules
{
    public const float MinWallDist = 2.6f;
    public const float MaxWallDist = 6.2f;
    public const float MaxIdleSpeed = 2.5f;         // 0.25 m/s (10 u = 1 m)
    public const float DefaultIdleDelay = 1.4f;     // seconds standing still before leaning in
    public const float BlendInRate = 2.8f;          // relaxed ~0.35 s ease-in
    public const float BlendOutRate = 9.5f;         // crisp exit when walking or entering combat
    public const float ActiveThreshold = 0.02f;

    /// <summary>
    /// Steps the procedural wall-lean + smoking state machine.
    /// <paramref name="wallSide"/>: -1 = wall on character's left (+X), +1 = right (-X), 0 = behind (-Z).
    /// Set <paramref name="idleDelay"/> to 0 for immediate preview/command mode.
    /// </summary>
    public static IdleLeanSmokeOutput Step(
        ref IdleLeanSmokeState s,
        bool hasWall,
        int wallSide,
        Vector3 wallHitModel,
        Vector3 wallNormalModel,
        float horizSpeed,
        bool allowLean,
        bool allowSmoke,
        uint seed,
        float dt,
        float idleDelay = DefaultIdleDelay)
    {
        if (!s.Initialized)
        {
            float frac = (Hash(seed) % 1000u) / 1000f;
            float dur = 9.0f + ((Hash(seed ^ 0x9E3779B9u) % 1000u) / 1000f) * 3.5f; // 9.0 .. 12.5 s
            s = new IdleLeanSmokeState
            {
                Initialized = true,
                IdleSeconds = 0f,
                LeanWeight = 0f,
                WallSide = wallSide,
                AnchorModel = Finite(wallHitModel) ? wallHitModel : new Vector3(3.6f, 11f, 0f),
                CycleDuration = dur,
                CycleTime = frac * dur,
            };
        }

        float step = (float.IsFinite(dt) && dt > 1e-5f) ? MathF.Min(dt, 0.25f) : 0f;
        bool still = float.IsFinite(horizSpeed) && horizSpeed <= MaxIdleSpeed;
        bool validWall = hasWall && allowLean && still && IsValidWall(wallSide, wallHitModel, wallNormalModel);

        if (validWall)
            s.IdleSeconds = MathF.Min(s.IdleSeconds + step, 30f);
        else
            s.IdleSeconds = 0f;

        bool wantLean = validWall && s.IdleSeconds >= MathF.Max(0f, idleDelay);
        float targetW = wantLean ? 1f : 0f;
        if (step > 0f)
        {
            float rate = targetW > s.LeanWeight ? BlendInRate : BlendOutRate;
            float k = 1f - MathF.Exp(-rate * step);
            s.LeanWeight = Math.Clamp(s.LeanWeight + (targetW - s.LeanWeight) * k, 0f, 1f);
        }

        if (validWall)
        {
            Vector3 goal = wallHitModel + SafeNormalize(wallNormalModel) * 0.35f;
            if (s.LeanWeight < 0.05f)
            {
                s.WallSide = wallSide;
                s.AnchorModel = goal;
            }
            else if (step > 0f)
            {
                float kt = 1f - MathF.Exp(-10f * step);
                s.AnchorModel = Vector3.Lerp(s.AnchorModel, goal, kt);
            }
        }

        // Advance smoking cycle while leaned in.
        bool smoking = allowSmoke && s.LeanWeight > ActiveThreshold;
        if (smoking && step > 0f)
        {
            s.CycleTime += step;
            if (s.CycleTime >= s.CycleDuration)
                s.CycleTime -= s.CycleDuration;
        }

        float u = s.CycleDuration > 1e-3f ? Math.Clamp(s.CycleTime / s.CycleDuration, 0f, 1f) : 0f;
        SmokePhase phase;
        float smokeLift, emberGlow, exhaleW, inhaleLift;
        float headPitch = 0f, headYaw = 0f;

        // Free hand: opposite the leaning shoulder (if leaning left (-1), smoke with right hand (1); if leaning right (+1), left hand (0); back-lean -> right hand).
        int smokeSide = s.WallSide == +1 ? 0 : 1;
        float handSign = smokeSide == 0 ? 1f : -1f; // +X left, -X right

        if (!smoking)
        {
            phase = SmokePhase.IdleRest;
            smokeLift = 0f;
            emberGlow = 0f;
            exhaleW = 0f;
            inhaleLift = 0f;
        }
        else if (u < 0.50f)
        {
            phase = SmokePhase.IdleRest;
            smokeLift = 0f;
            emberGlow = 0.28f + 0.06f * MathF.Sin(s.CycleTime * 2.1f);
            exhaleW = 0f;
            inhaleLift = 0f;
        }
        else if (u < 0.62f)
        {
            phase = SmokePhase.RaiseToMouth;
            float t = SmoothStep((u - 0.50f) / 0.12f);
            smokeLift = t;
            emberGlow = 0.30f + 0.35f * t;
            exhaleW = 0f;
            inhaleLift = 0f;
            headPitch = 0.10f * t;
            headYaw = 0.09f * handSign * t;
        }
        else if (u < 0.74f)
        {
            phase = SmokePhase.Inhale;
            float t = (u - 0.62f) / 0.12f;
            smokeLift = 1f;
            emberGlow = 0.65f + 0.35f * MathF.Sin(MathF.PI * t);
            exhaleW = 0f;
            inhaleLift = MathF.Sin(MathF.PI * t);
            headPitch = 0.10f - 0.04f * t;
            headYaw = 0.09f * handSign;
        }
        else if (u < 0.90f)
        {
            phase = SmokePhase.LowerAndExhale;
            float t = (u - 0.74f) / 0.16f;
            smokeLift = 1f - SmoothStep(Math.Clamp(t * 1.35f, 0f, 1f));
            emberGlow = 0.65f - 0.35f * t;
            exhaleW = MathF.Sin(MathF.PI * Math.Clamp((t - 0.12f) / 0.88f, 0f, 1f));
            inhaleLift = 0f;
            headPitch = -0.15f * exhaleW;
            headYaw = -0.13f * handSign * exhaleW;
        }
        else
        {
            phase = SmokePhase.IdleRest;
            smokeLift = 0f;
            emberGlow = 0.28f;
            exhaleW = 0f;
            inhaleLift = 0f;
        }

        float w = s.LeanWeight;
        // Relaxed lean posture (kept well within anatomical limits so it never looks broken).
        Vector3 pelvisShift = s.WallSide switch
        {
            -1 => new Vector3(0.95f * w, -0.35f * w, 0f),   // wall on left (+X)
            +1 => new Vector3(-0.95f * w, -0.35f * w, 0f),  // wall on right (-X)
            _ => new Vector3(0f, -0.45f * w, -0.90f * w),   // wall behind (-Z)
        };
        float spineRoll = s.WallSide switch
        {
            -1 => -0.14f * w, // lean upper torso gently toward +X wall
            +1 => 0.14f * w,  // lean upper torso gently toward -X wall
            _ => 0f,
        };
        float spinePitch = (s.WallSide == 0 ? -0.11f : 0.05f) * w - 0.04f * inhaleLift * w;

        bool active = w > ActiveThreshold;
        return new IdleLeanSmokeOutput(
            LeanWeight: w,
            WallSide: s.WallSide,
            Smoking: smoking,
            SmokeSide: smokeSide,
            Phase: phase,
            SmokeLift: smokeLift * w,
            EmberGlow: emberGlow * w,
            ExhaleWeight: exhaleW * w,
            LeanAnchorModel: s.AnchorModel,
            PelvisShiftModel: pelvisShift,
            SpineRollRad: spineRoll,
            SpinePitchRad: spinePitch,
            HeadPitchRad: headPitch * w,
            HeadYawRad: headYaw * w,
            Active: active);
    }

    static bool IsValidWall(int wallSide, Vector3 p, Vector3 n)
    {
        if (!Finite(p) || !Finite(n)) return false;
        if (MathF.Abs(n.Y) > 0.55f) return false;
        if (p.Y < 7.0f || p.Y > 15.5f) return false;
        float dist = wallSide switch
        {
            -1 => p.X,
            +1 => -p.X,
            _ => -p.Z,
        };
        return dist >= MinWallDist && dist <= MaxWallDist;
    }

    static float SmoothStep(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    static uint Hash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }

    static Vector3 SafeNormalize(Vector3 v)
    {
        if (!Finite(v)) return Vector3.UnitZ;
        float ls = v.LengthSquared();
        return ls > 1e-8f ? v / MathF.Sqrt(ls) : Vector3.UnitZ;
    }

    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
