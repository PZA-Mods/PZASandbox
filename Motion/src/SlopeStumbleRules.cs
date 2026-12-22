// PZA's Motion for Meitou: procedural Slope-Stumble Footing Recovery rules.
// Author: PZA. Licence: GPLv3 or later.
// Pure math (no game types): when a character slips or lands onto a moderate-to-steep hillside (22..48 deg) rather than a sheer cliff,
// lets them lean back to brake, windmill their arms, and chain rapid downhill scramble steps to catch their footing if the slope
// flattens or speed bleeds off — only spilling into a braced ragdoll fall when the slope is too steep (>50 deg) or steps run out.
using System.Numerics;

namespace PZA.Motion.Meitou;

public enum SlopeStumbleOutcome
{
    None = 0,
    Scrambling = 1,
    Recovered = 2,
    Spilled = 3,
}

public struct SlopeStumbleState
{
    public bool Active;
    public float Elapsed;
    public float ScrambleSpeed;
    public float SlopeDeg;
    public Vector3 DownhillDir;
}

public readonly record struct SlopeStumbleOutput(
    SlopeStumbleOutcome Outcome,
    float SlopeDeg,
    Vector3 DownhillDir,
    float BrakeLeanRad,
    float WindmillIntensity,
    float StepDurationSeconds,
    float ScrambleSpeed);

public static class SlopeStumbleRules
{
    /// <summary>Minimum slope angle (degrees) that triggers downhill stumble-scrambling.</summary>
    public const float MinSlopeDeg = 22f;
    /// <summary>Maximum slope angle (degrees) where a character can still try to catch footing; steeper spills into ragdoll.</summary>
    public const float MaxRecoverableSlopeDeg = 42f;
    /// <summary>Slope angle (degrees) below which a scrambling character immediately regains footing.</summary>
    public const float FlattenRecoveryDeg = 19f;
    /// <summary>Horizontal speed (u/s, 10 = 1 m/s) below which a scrambling character has braked enough to stand upright.</summary>
    public const float RecoverySpeed = 14f;
    /// <summary>Maximum downward impact speed (u/s) that can be redirected into a slope stumble rather than an instant fall.</summary>
    public const float MaxEntryDownSpeed = 95f;
    /// <summary>Maximum scramble steps and total scramble time before either catching footing or spilling.</summary>
    public const int MaxScrambleSteps = 6;
    public const float MaxScrambleSeconds = 1.75f;

    /// <summary>Extracts slope angle (degrees) and horizontal unit downhill direction from a world-space surface normal.</summary>
    public static bool MeasureSlope(Vector3 groundNormal, out float slopeDeg, out Vector3 downhillDir)
    {
        slopeDeg = 0f;
        downhillDir = Vector3.UnitZ;
        if (!Finite(groundNormal)) return false;
        float lenSq = groundNormal.LengthSquared();
        if (lenSq < 1e-6f) return false;
        Vector3 n = groundNormal / MathF.Sqrt(lenSq);
        float ny = Math.Clamp(n.Y, -1f, 1f);
        slopeDeg = MathF.Acos(ny) * (180f / MathF.PI);
        Vector3 horiz = new(n.X, 0f, n.Z);
        float hLen = horiz.Length();
        if (hLen > 1e-4f) downhillDir = horiz / hLen;
        return true;
    }

    /// <summary>
    /// True when landing/stepping onto <paramref name="groundNormal"/> can enter a downhill footing-recovery scramble
    /// instead of immediately ragdolling.
    /// </summary>
    public static bool CanCatchOnSlope(Vector3 groundNormal, float downSpeed, float horizSpeed,
        out float slopeDeg, out Vector3 downhillDir)
    {
        if (!MeasureSlope(groundNormal, out slopeDeg, out downhillDir)) return false;
        if (!float.IsFinite(downSpeed) || !float.IsFinite(horizSpeed)) return false;
        if (slopeDeg < MinSlopeDeg || slopeDeg > MaxRecoverableSlopeDeg) return false;
        if (downSpeed > MaxEntryDownSpeed) return false;
        return true;
    }

    /// <summary>Starts a slope-stumble recovery sequence from initial speed and slope normal.</summary>
    public static void Begin(ref SlopeStumbleState s, Vector3 groundNormal, float initialSpeed)
    {
        MeasureSlope(groundNormal, out float deg, out var dir);
        s = new SlopeStumbleState
        {
            Active = true,
            Elapsed = 0f,
            ScrambleSpeed = Math.Clamp(float.IsFinite(initialSpeed) ? initialSpeed : 32f, 18f, 95f),
            SlopeDeg = deg,
            DownhillDir = dir,
        };
    }

    /// <summary>
    /// Advances the slope-stumble state by <paramref name="dt"/> seconds. Returns whether the character is still scrambling,
    /// caught their footing (<see cref="SlopeStumbleOutcome.Recovered"/>), or spilled into a fall (<see cref="SlopeStumbleOutcome.Spilled"/>).
    /// </summary>
    public static SlopeStumbleOutput Step(ref SlopeStumbleState s, Vector3 groundNormal, int stepsTaken, float dt)
    {
        if (!s.Active)
            return new SlopeStumbleOutput(SlopeStumbleOutcome.None, 0f, Vector3.UnitZ, 0f, 0f, 0.30f, 0f);

        float step = (float.IsFinite(dt) && dt > 1e-5f) ? MathF.Min(dt, 0.25f) : 0f;
        s.Elapsed += step;

        if (MeasureSlope(groundNormal, out float deg, out var dir))
        {
            s.SlopeDeg = deg;
            if (deg >= 5f) s.DownhillDir = dir;
        }

        // Cliff drop-off mid-scramble -> immediate spill into braced fall.
        if (s.SlopeDeg > MaxRecoverableSlopeDeg + 2f)
        {
            s.Active = false;
            return new SlopeStumbleOutput(SlopeStumbleOutcome.Spilled, s.SlopeDeg, s.DownhillDir, 0f, 1f, 0.20f, s.ScrambleSpeed);
        }

        // Net downhill acceleration = gravity*sin(slope) - foot-braking drag (increases as more steps plant).
        float sinSlope = MathF.Sin(s.SlopeDeg * (MathF.PI / 180f));
        float gravityPush = LandingRules.Gravity * sinSlope * 0.42f;
        float footBrake = 26f + MathF.Min(stepsTaken, MaxScrambleSteps) * 5.5f;
        s.ScrambleSpeed = MathF.Max(0f, s.ScrambleSpeed + (gravityPush - footBrake) * step);

        // Reached flatter ground or bled off speed -> caught footing!
        if ((s.SlopeDeg <= FlattenRecoveryDeg && s.Elapsed >= 0.18f) || s.ScrambleSpeed <= RecoverySpeed)
        {
            s.Active = false;
            return new SlopeStumbleOutput(SlopeStumbleOutcome.Recovered, s.SlopeDeg, s.DownhillDir, 0f, 0f, 0.30f, s.ScrambleSpeed);
        }

        // Ran out of scramble steps or time window: recover if moderately slow & gentle, else spill into braced fall.
        if (stepsTaken >= MaxScrambleSteps || s.Elapsed >= MaxScrambleSeconds)
        {
            s.Active = false;
            bool caught = s.SlopeDeg < 28f && s.ScrambleSpeed < 28f;
            return new SlopeStumbleOutput(caught ? SlopeStumbleOutcome.Recovered : SlopeStumbleOutcome.Spilled,
                s.SlopeDeg, s.DownhillDir, 0f, caught ? 0f : 1f, 0.22f, s.ScrambleSpeed);
        }

        float steepFrac = Math.Clamp((s.SlopeDeg - MinSlopeDeg) / (MaxRecoverableSlopeDeg - MinSlopeDeg), 0f, 1f);
        float speedFrac = Math.Clamp((s.ScrambleSpeed - RecoverySpeed) / 55f, 0f, 1f);
        float brakeLean = 0.14f + 0.20f * MathF.Max(steepFrac, speedFrac);
        float windmill = 0.50f + 0.50f * MathF.Max(steepFrac, speedFrac);
        float stepDur = Math.Clamp(0.24f - 0.06f * speedFrac, 0.17f, 0.24f);

        return new SlopeStumbleOutput(SlopeStumbleOutcome.Scrambling, s.SlopeDeg, s.DownhillDir, brakeLean, windmill, stepDur, s.ScrambleSpeed);
    }

    /// <summary>
    /// Classifies a WASD ledge lip from two ground-height samples ahead along the travel direction:
    /// true when the terrain ahead is a continuous catchable hillside (22..42 deg, no sheer vertical cliff drop > 9 u),
    /// false for building roofs, walls, or steep cliffs (> 42 deg).
    /// </summary>
    public static bool CanScrambleDownLedge(float lipY, float gNear, float gFar, float nearDist, float farDist, out float slopeDeg)
    {
        slopeDeg = 0f;
        if (!float.IsFinite(lipY) || !float.IsFinite(gNear) || !float.IsFinite(gFar)) return false;
        float run = farDist - nearDist;
        if (run <= 0.5f || nearDist <= 0.1f) return false;
        float immediateDrop = lipY - gNear;
        // Sheer vertical drop right off a roof/wall/cliff lip -> full ragdoll, not a hillside scramble.
        if (immediateDrop < 0.5f || immediateDrop > MathF.Max(9.0f, nearDist * 1.45f)) return false;
        float drop = gNear - gFar;
        if (drop <= 0.1f) return false;
        slopeDeg = MathF.Atan2(drop, run) * (180f / MathF.PI);
        return slopeDeg >= MinSlopeDeg && slopeDeg <= MaxRecoverableSlopeDeg;
    }

    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
