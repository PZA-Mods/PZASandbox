// PZA's Motion for Meitou: universal 4-corner terrain slope alignment rules for animals & large animals.
// Author: PZA. Licence: GPLv3 or later.
// Pure math (no game types): fits a smooth terrain pitch + roll + vertical root offset from 4-corner ground raycasts
// (front-left, front-right, back-left, back-right) scaled to each animal's real skeleton footprint (Goat -> Leviathan).
using System.Numerics;

namespace PZA.Motion.Meitou;

public struct AnimalSlopeState
{
    public bool Initialized;
    public float PitchRad;
    public float RollRad;
    public float RootOffsetY;
}

public readonly record struct AnimalSlopeOutput(
    float PitchRad,
    float RollRad,
    float RootOffsetY,
    bool Active);

public static class AnimalSlopeRules
{
    /// <summary>Maximum uphill/downhill pitch (~38 deg) and side-slope roll (~28 deg) for animals.</summary>
    public const float MaxPitchRad = 0.66f;
    public const float MaxRollRad = 0.49f;

    /// <summary>Maximum vertical root drop/lift (model units, 10 = 1 m) to keep feet grounded on crests and troughs.</summary>
    public const float MaxRootDrop = 6.0f;
    public const float MaxRootLift = 4.0f;

    /// <summary>Weighty exponential smoothing rates (1/s) so large animals tilt smoothly over hills without jitter.</summary>
    public const float AngleSmoothRate = 8.5f;
    public const float HeightSmoothRate = 10.0f;

    /// <summary>Minimum tilt (~1.7 deg) or height delta (0.12 u) to activate.</summary>
    public const float ActiveAngleThreshold = 0.03f;
    public const float ActiveHeightThreshold = 0.12f;

    /// <summary>
    /// Steps terrain alignment for one animal from 4-corner world ground hits (FL, FR, BL, BR).
    /// Kenshi model space: +Z forward, +Y up, +X left.
    /// Uphill (+Z higher than -Z) => negative X rotation; left higher than right (+X higher than -X) => positive Z rotation.
    /// </summary>
    public static AnimalSlopeOutput Step(
        ref AnimalSlopeState s,
        float rootY,
        float halfLength,
        float halfWidth,
        bool flHit, float flY,
        bool frHit, float frY,
        bool blHit, float blY,
        bool brHit, float brY,
        float dt)
    {
        if (!float.IsFinite(rootY) || !(halfLength > 0.5f) || !(halfWidth > 0.5f))
            return Inactive();

        float spanZ = MathF.Max(2f, halfLength * 2f);
        float spanX = MathF.Max(2f, halfWidth * 2f);

        // Compute front/back and left/right average ground heights from available hits.
        bool hasFront = flHit || frHit;
        bool hasBack = blHit || brHit;
        bool hasLeft = flHit || blHit;
        bool hasRight = frHit || brHit;

        float frontY = (flHit && frHit) ? 0.5f * (flY + frY) : flHit ? flY : frHit ? frY : rootY;
        float backY = (blHit && brHit) ? 0.5f * (blY + brY) : blHit ? blY : brHit ? brY : rootY;
        float leftY = (flHit && blHit) ? 0.5f * (flY + blY) : flHit ? flY : blHit ? blY : rootY;
        float rightY = (frHit && brHit) ? 0.5f * (frY + brY) : frHit ? frY : brHit ? brY : rootY;

        // Positive pitchRad = nose up (frontY > backY). In +X left / +Y up / +Z forward, nose-up is negative rotation around +X.
        float rawPitch = (hasFront && hasBack)
            ? Math.Clamp(MathF.Atan2(frontY - backY, spanZ), -MaxPitchRad, MaxPitchRad)
            : 0f;

        // Positive rollRad = left side higher (leftY > rightY). In +X left / +Y up / +Z forward, left-up is negative rotation around +Z.
        float rawRoll = (hasLeft && hasRight)
            ? Math.Clamp(MathF.Atan2(leftY - rightY, spanX), -MaxRollRad, MaxRollRad)
            : 0f;

        int hits = (flHit ? 1 : 0) + (frHit ? 1 : 0) + (blHit ? 1 : 0) + (brHit ? 1 : 0);
        float avgY = hits > 0
            ? ((flHit ? flY : 0f) + (frHit ? frY : 0f) + (blHit ? blY : 0f) + (brHit ? brY : 0f)) / hits
            : rootY;
        float rawOffsetY = hits > 0 ? Math.Clamp(avgY - rootY, -MaxRootDrop, MaxRootLift) : 0f;

        if (!s.Initialized || !float.IsFinite(s.PitchRad) || !float.IsFinite(s.RollRad) || !float.IsFinite(s.RootOffsetY))
        {
            s = new AnimalSlopeState
            {
                Initialized = true,
                PitchRad = rawPitch,
                RollRad = rawRoll,
                RootOffsetY = rawOffsetY,
            };
        }
        else if (float.IsFinite(dt) && dt > 1e-5f)
        {
            float step = MathF.Min(dt, 0.25f);
            float ka = 1f - MathF.Exp(-AngleSmoothRate * step);
            float kh = 1f - MathF.Exp(-HeightSmoothRate * step);
            s.PitchRad += (rawPitch - s.PitchRad) * ka;
            s.RollRad += (rawRoll - s.RollRad) * ka;
            s.RootOffsetY += (rawOffsetY - s.RootOffsetY) * kh;
        }

        bool active = MathF.Abs(s.PitchRad) > ActiveAngleThreshold
                      || MathF.Abs(s.RollRad) > ActiveAngleThreshold
                      || MathF.Abs(s.RootOffsetY) > ActiveHeightThreshold;

        return new AnimalSlopeOutput(s.PitchRad, s.RollRad, s.RootOffsetY, active);
    }

    /// <summary>Model-space root alignment quaternion (+Z forward, +Y up, +X left) from pitch (nose up) and roll (left up).</summary>
    public static Quaternion AlignmentRotation(float pitchRad, float rollRad)
    {
        if (!float.IsFinite(pitchRad) || !float.IsFinite(rollRad)) return Quaternion.Identity;
        float p = Math.Clamp(pitchRad, -MaxPitchRad, MaxPitchRad);
        float r = Math.Clamp(rollRad, -MaxRollRad, MaxRollRad);
        if (MathF.Abs(p) < 1e-5f && MathF.Abs(r) < 1e-5f) return Quaternion.Identity;
        // Nose up (+Z -> +Y) = -X rotation; Left up (+X -> +Y) = -Z rotation.
        return Quaternion.Normalize(
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -p)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -r));
    }

    static AnimalSlopeOutput Inactive() => new(0f, 0f, 0f, false);
}
