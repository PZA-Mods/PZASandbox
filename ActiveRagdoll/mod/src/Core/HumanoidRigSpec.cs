// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// Biomechanical humanoid rig specification for Kenshi's Bip01 skeleton (10 world units = 1 metre).
// Unlike Kenshi's 13-body uniform-mass .phs ragdoll, this defines realistic segment mass fractions,
// anatomical swing/twist limits, collapse tiers (for knee-buckling guided collapse), and optional
// hand/foot/clavicle bodies when present in the Ogre SkeletonRig.

using System.Numerics;

namespace PZA.ActiveRagdoll.Meitou.Core;

/// <summary>Anatomical region used for hit impulse routing, muscle weakening, and collapse tiers.</summary>
public enum BodyRegion
{
    Pelvis,
    LowerSpine,
    UpperSpine,
    Head,
    LeftArm,
    RightArm,
    LeftLeg,
    RightLeg,
}

/// <summary>Broad biomechanical race class for Kenshi humanoids (mass, capsule bulk, servo force, and balance resistance).</summary>
public enum HumanoidRaceKind
{
    Human = 0,
    Shek = 1,
    Hive = 2,
    Skeleton = 3,
}

/// <summary>Active weapon grip state used to shape arm windmilling and grip retention during standing staggers.</summary>
public enum WeaponStanceKind
{
    Unarmed = 0,
    OneHanded = 1,
    TwoHanded = 2,
    Ranged = 3,
}

/// <summary>Per-race + height-scaled biomechanical multipliers applied when building an <see cref="ActiveRagdollRig"/>.</summary>
public readonly record struct HumanoidRaceProfile(
    HumanoidRaceKind Kind,
    float MassScale,
    float RadiusScale,
    float ServoForceScale,
    float BalanceThresholdScale,
    /// <summary>0.20.0: how much of a power suit is worn, 0 none to 1 a full set (already in the other numbers; the steps read it).</summary>
    float Suit = 0f)
{
    public static readonly HumanoidRaceProfile Default = new(HumanoidRaceKind.Human, 1f, 1f, 1f, 1f);

    /// <summary>Classifies a Kenshi race name (e.g. "Shek", "Hive Worker Drone", "Skeleton", "Greenlander") + gender + height scale.</summary>
    public static HumanoidRaceProfile From(string? raceName, bool female = false, float heightScale = 1f)
    {
        string r = raceName ?? "";
        HumanoidRaceKind kind;
        float mass, radius, force, bal;
        if (r.Contains("shek", StringComparison.OrdinalIgnoreCase))
        {
            kind = HumanoidRaceKind.Shek;
            mass = female ? 1.20f : 1.30f;
            radius = 1.12f;
            force = 1.24f;
            bal = 1.18f;
        }
        else if (r.Contains("hive", StringComparison.OrdinalIgnoreCase)
              || r.Contains("fogman", StringComparison.OrdinalIgnoreCase)
              || r.Contains("fog ", StringComparison.OrdinalIgnoreCase))
        {
            kind = HumanoidRaceKind.Hive;
            mass = 0.72f;
            radius = 0.84f;
            force = 0.86f;
            bal = 0.86f;
        }
        else if (r.Contains("skeleton", StringComparison.OrdinalIgnoreCase)
              || r.Contains("soldierbot", StringComparison.OrdinalIgnoreCase)
              || r.Contains("thrall", StringComparison.OrdinalIgnoreCase)
              || r.Contains("screamer", StringComparison.OrdinalIgnoreCase)
              || r.Contains("p4", StringComparison.OrdinalIgnoreCase))
        {
            kind = HumanoidRaceKind.Skeleton;
            mass = 1.48f;
            radius = 0.96f;
            force = 1.38f;
            bal = 1.26f;
        }
        else
        {
            kind = HumanoidRaceKind.Human;
            mass = female ? 0.88f : 1.0f;
            radius = female ? 0.94f : 1.0f;
            force = female ? 0.92f : 1.0f;
            bal = 1.0f;
        }

        float s = float.IsFinite(heightScale) && heightScale > 0.1f ? Math.Clamp(heightScale, 0.75f, 1.45f) : 1f;
        if (MathF.Abs(s - 1f) > 1e-3f)
        {
            mass *= Math.Clamp(MathF.Pow(s, 2.5f), 0.55f, 2.20f);
            radius *= Math.Clamp(s, 0.80f, 1.35f);
            force *= Math.Clamp(MathF.Pow(s, 2.1f), 0.60f, 2.00f);
        }
        return new HumanoidRaceProfile(kind, mass, radius, force, bal);
    }

    /// <summary>What a full power suit adds: weight, the servos that carry it, and a harder stand.</summary>
    public const float SuitMass = 0.6f, SuitForce = 0.6f, SuitBalance = 0.5f, SuitStepTime = 0.25f;

    /// <summary>0.20.0: the same body in a power suit (<paramref name="share"/> 0 none, 1 a full set).</summary>
    public HumanoidRaceProfile InSuit(float share)
    {
        float s = float.IsFinite(share) ? Math.Clamp(share, 0f, 1f) : 0f;
        return s <= 0f ? this : this with
        {
            MassScale = MassScale * (1f + SuitMass * s),
            ServoForceScale = ServoForceScale * (1f + SuitForce * s),
            BalanceThresholdScale = BalanceThresholdScale * (1f + SuitBalance * s),
            Suit = s,
        };
    }
}

/// <summary>Definition of one rigid body segment in the active humanoid rig.</summary>
public readonly record struct RigSegmentSpec(
    string BoneName,
    string? ParentBoneName,
    BodyRegion Region,
    /// <summary>Biomechanical mass in kg (total humanoid ~72 kg).</summary>
    float MassKg,
    /// <summary>Capsule radius in Kenshi world units (10 units = 1 m).</summary>
    float Radius,
    /// <summary>Capsule cylinder length in Kenshi world units.</summary>
    float Length,
    /// <summary>Default local offset from parent joint in rest pose (Kenshi units, Y-up).</summary>
    Vector3 DefaultLocalOffset,
    /// <summary>Anatomical maximum swing angle in radians.</summary>
    float MaxSwingRadians,
    /// <summary>Anatomical minimum/maximum twist angles in radians.</summary>
    float MinTwistRadians,
    float MaxTwistRadians,
    /// <summary>Base AngularServo frequency (Hz) when conscious and uninjured.</summary>
    float BaseServoHz,
    /// <summary>Base AngularServo max torque impulse scale.</summary>
    float BaseMaxForce,
    /// <summary>Collapse tier for guided KO collapse: 0 = buckles first (knees/ankles), 1 = hips/spine, 2 = arms/head.</summary>
    int CollapseTier,
    /// <summary>Whether this segment is part of the upper-body reactive set (used in standing hit-reaction mode).</summary>
    bool UpperBody,
    /// <summary>The bone this segment's capsule ends at (its joint to the next segment); null: a free end of FixedLength along the parent's direction.</summary>
    string? EndBoneName = null,
    /// <summary>Length of a free end (Kenshi units).</summary>
    float FixedLength = 1.2f);

/// <summary>Standard biomechanical humanoid rig matched to Kenshi's Bip01 bone names.</summary>
public static class HumanoidRigSpec
{
    /// <summary>Kenshi world scale: 10 world units per metre, gravity -98.1 units/s^2.</summary>
    public const float UnitsPerMetre = 10f;
    public const float Gravity = -98.1f;

    /// <summary>
    /// 17-segment biomechanical humanoid rig (Pelvis root + Spine/Neck/Head + Arms/Hands + Legs/Feet).
    /// Parent always precedes child so topological traversal is a simple forward loop.
    /// </summary>
    public static readonly RigSegmentSpec[] Humanoid =
    [
        // Root
        new("Bip01 Pelvis", null, BodyRegion.Pelvis,
            MassKg: 11.5f, Radius: 1.55f, Length: 1.4f,
            DefaultLocalOffset: new(0f, 9.6f, 0f),
            MaxSwingRadians: 0f, MinTwistRadians: 0f, MaxTwistRadians: 0f,
            BaseServoHz: 14f, BaseMaxForce: 80000f, CollapseTier: 1, UpperBody: false, EndBoneName: "Bip01 L Thigh"),

        // Spine chain & head (ROM limits from MotionLab empirical Kenshi Bip01 prior: 340 vanilla clips / 288,838 keyframes)
        new("Bip01 Spine", "Bip01 Pelvis", BodyRegion.LowerSpine,
            MassKg: 5.5f, Radius: 1.45f, Length: 1.5f,
            DefaultLocalOffset: new(0f, 1.5f, 0f),
            MaxSwingRadians: 0.80f, MinTwistRadians: -0.28f, MaxTwistRadians: 0.30f,
            BaseServoHz: 14f, BaseMaxForce: 65000f, CollapseTier: 1, UpperBody: true, EndBoneName: "Bip01 Spine1"),

        new("Bip01 Spine1", "Bip01 Spine", BodyRegion.LowerSpine,
            MassKg: 7.0f, Radius: 1.5f, Length: 1.5f,
            DefaultLocalOffset: new(0f, 1.5f, 0f),
            MaxSwingRadians: 0.85f, MinTwistRadians: -0.45f, MaxTwistRadians: 0.35f,
            BaseServoHz: 14f, BaseMaxForce: 62000f, CollapseTier: 1, UpperBody: true, EndBoneName: "Bip01 Spine2"),

        new("Bip01 Spine2", "Bip01 Spine1", BodyRegion.UpperSpine,
            MassKg: 12.0f, Radius: 1.65f, Length: 2.1f,
            DefaultLocalOffset: new(0f, 2.0f, 0f),
            MaxSwingRadians: 0.67f, MinTwistRadians: -0.22f, MaxTwistRadians: 0.30f,
            BaseServoHz: 14f, BaseMaxForce: 60000f, CollapseTier: 1, UpperBody: true, EndBoneName: "Bip01 Neck"),

        new("Bip01 Neck", "Bip01 Spine2", BodyRegion.Head,
            MassKg: 1.4f, Radius: 0.65f, Length: 0.7f,
            DefaultLocalOffset: new(0f, 2.0f, 0f),
            MaxSwingRadians: 0.78f, MinTwistRadians: -0.55f, MaxTwistRadians: 0.45f,
            BaseServoHz: 12f, BaseMaxForce: 18000f, CollapseTier: 2, UpperBody: true, EndBoneName: "Bip01 Head"),

        new("Bip01 Head", "Bip01 Neck", BodyRegion.Head,
            MassKg: 4.8f, Radius: 1.05f, Length: 0.6f,
            DefaultLocalOffset: new(0f, 1.1f, 0f),
            MaxSwingRadians: 0.77f, MinTwistRadians: -1.03f, MaxTwistRadians: 0.93f,
            BaseServoHz: 11f, BaseMaxForce: 22000f, CollapseTier: 2, UpperBody: true, EndBoneName: "Bip01 HeadNub"),

        // Left arm (elbow is a pure 1-DOF hinge in Kenshi: 0 deg axial twist; shoulder absorbs [-108, +80] deg roll)
        new("Bip01 L UpperArm", "Bip01 Spine2", BodyRegion.LeftArm,
            MassKg: 2.2f, Radius: 0.62f, Length: 2.4f,
            DefaultLocalOffset: new(-1.9f, 1.4f, 0f),
            MaxSwingRadians: 2.15f, MinTwistRadians: -1.88f, MaxTwistRadians: 1.39f,
            BaseServoHz: 11f, BaseMaxForce: 24000f, CollapseTier: 2, UpperBody: true, EndBoneName: "Bip01 L Forearm"),

        new("Bip01 L Forearm", "Bip01 L UpperArm", BodyRegion.LeftArm,
            MassKg: 1.3f, Radius: 0.50f, Length: 2.2f,
            DefaultLocalOffset: new(-2.5f, 0f, 0f),
            MaxSwingRadians: 2.25f, MinTwistRadians: -0.25f, MaxTwistRadians: 0.25f,
            BaseServoHz: 10f, BaseMaxForce: 16000f, CollapseTier: 2, UpperBody: true, EndBoneName: "Bip01 L Hand"),

        new("Bip01 L Hand", "Bip01 L Forearm", BodyRegion.LeftArm,
            MassKg: 0.45f, Radius: 0.42f, Length: 0.8f,
            DefaultLocalOffset: new(-2.2f, 0f, 0f),
            MaxSwingRadians: 1.65f, MinTwistRadians: -1.13f, MaxTwistRadians: 1.12f,
            BaseServoHz: 9f, BaseMaxForce: 6000f, CollapseTier: 2, UpperBody: true),

        // Right arm (elbow pure 1-DOF hinge; shoulder absorbs [-67, +109] deg roll)
        new("Bip01 R UpperArm", "Bip01 Spine2", BodyRegion.RightArm,
            MassKg: 2.2f, Radius: 0.62f, Length: 2.4f,
            DefaultLocalOffset: new(1.9f, 1.4f, 0f),
            MaxSwingRadians: 2.15f, MinTwistRadians: -1.17f, MaxTwistRadians: 1.90f,
            BaseServoHz: 11f, BaseMaxForce: 24000f, CollapseTier: 2, UpperBody: true, EndBoneName: "Bip01 R Forearm"),

        new("Bip01 R Forearm", "Bip01 R UpperArm", BodyRegion.RightArm,
            MassKg: 1.3f, Radius: 0.50f, Length: 2.2f,
            DefaultLocalOffset: new(2.5f, 0f, 0f),
            MaxSwingRadians: 2.25f, MinTwistRadians: -0.25f, MaxTwistRadians: 0.25f,
            BaseServoHz: 10f, BaseMaxForce: 16000f, CollapseTier: 2, UpperBody: true, EndBoneName: "Bip01 R Hand"),

        new("Bip01 R Hand", "Bip01 R Forearm", BodyRegion.RightArm,
            MassKg: 0.45f, Radius: 0.42f, Length: 0.8f,
            DefaultLocalOffset: new(2.2f, 0f, 0f),
            MaxSwingRadians: 1.65f, MinTwistRadians: -1.13f, MaxTwistRadians: 1.12f,
            BaseServoHz: 9f, BaseMaxForce: 6000f, CollapseTier: 2, UpperBody: true),

        // Left leg (knee is a pure 1-DOF hinge in Kenshi: 0 deg axial twist; tier 0 knees/feet buckle first on guided collapse)
        new("Bip01 L Thigh", "Bip01 Pelvis", BodyRegion.LeftLeg,
            MassKg: 7.4f, Radius: 0.95f, Length: 3.4f,
            DefaultLocalOffset: new(-1.0f, -1.0f, 0f),
            MaxSwingRadians: 1.85f, MinTwistRadians: -1.10f, MaxTwistRadians: 0.55f,
            BaseServoHz: 15f, BaseMaxForce: 75000f, CollapseTier: 1, UpperBody: false, EndBoneName: "Bip01 L Calf"),

        new("Bip01 L Calf", "Bip01 L Thigh", BodyRegion.LeftLeg,
            MassKg: 3.4f, Radius: 0.72f, Length: 3.4f,
            DefaultLocalOffset: new(0f, -4.0f, 0f),
            MaxSwingRadians: 2.45f, MinTwistRadians: -0.05f, MaxTwistRadians: 0.05f,
            BaseServoHz: 14f, BaseMaxForce: 52000f, CollapseTier: 0, UpperBody: false, EndBoneName: "Bip01 L Foot"),

        new("Bip01 L Foot", "Bip01 L Calf", BodyRegion.LeftLeg,
            MassKg: 1.0f, Radius: 0.32f, Length: 1.4f,
            DefaultLocalOffset: new(0f, -4.0f, 0.5f),
            MaxSwingRadians: 1.04f, MinTwistRadians: -0.55f, MaxTwistRadians: 0.45f,
            BaseServoHz: 12f, BaseMaxForce: 22000f, CollapseTier: 0, UpperBody: false, EndBoneName: "Bip01 L Toe0"),

        // Right leg (knee pure 1-DOF hinge)
        new("Bip01 R Thigh", "Bip01 Pelvis", BodyRegion.RightLeg,
            MassKg: 7.4f, Radius: 0.95f, Length: 3.4f,
            DefaultLocalOffset: new(1.0f, -1.0f, 0f),
            MaxSwingRadians: 1.85f, MinTwistRadians: -0.55f, MaxTwistRadians: 1.10f,
            BaseServoHz: 15f, BaseMaxForce: 75000f, CollapseTier: 1, UpperBody: false, EndBoneName: "Bip01 R Calf"),

        new("Bip01 R Calf", "Bip01 R Thigh", BodyRegion.RightLeg,
            MassKg: 3.4f, Radius: 0.72f, Length: 3.4f,
            DefaultLocalOffset: new(0f, -4.0f, 0f),
            MaxSwingRadians: 2.45f, MinTwistRadians: -0.05f, MaxTwistRadians: 0.05f,
            BaseServoHz: 14f, BaseMaxForce: 52000f, CollapseTier: 0, UpperBody: false, EndBoneName: "Bip01 R Foot"),

        new("Bip01 R Foot", "Bip01 R Calf", BodyRegion.RightLeg,
            MassKg: 1.0f, Radius: 0.32f, Length: 1.4f,
            DefaultLocalOffset: new(0f, -4.0f, 0.5f),
            MaxSwingRadians: 1.04f, MinTwistRadians: -0.55f, MaxTwistRadians: 0.45f,
            BaseServoHz: 12f, BaseMaxForce: 22000f, CollapseTier: 0, UpperBody: false, EndBoneName: "Bip01 R Toe0"),
    ];

    /// <summary>
    /// How strongly a body is pulled to the animated position when its pin is whole (0 = never pinned). The legs are held hardest (they
    /// stand on the navmesh), the spine in between, the arms and head lightly so a blow whips them.
    /// </summary>
    public static float PinBaseOf(string boneName)
    {
        if (boneName.EndsWith("Pelvis", StringComparison.Ordinal)) return 0f;   // the pelvis has its own support
        if (boneName.EndsWith("Spine", StringComparison.Ordinal)) return 0.35f;
        if (boneName.EndsWith("Spine1", StringComparison.Ordinal) || boneName.EndsWith("Spine2", StringComparison.Ordinal)) return 0.30f;
        if (boneName.EndsWith("Neck", StringComparison.Ordinal)) return 0.12f;
        if (boneName.EndsWith("Head", StringComparison.Ordinal)) return 0.10f;
        if (boneName.EndsWith("UpperArm", StringComparison.Ordinal)) return 0.08f;
        if (boneName.EndsWith("Forearm", StringComparison.Ordinal)) return 0.05f;
        if (boneName.EndsWith("Hand", StringComparison.Ordinal)) return 0.04f;
        if (boneName.EndsWith("Thigh", StringComparison.Ordinal)) return 0.55f;
        if (boneName.EndsWith("Calf", StringComparison.Ordinal)) return 0.60f;
        if (boneName.EndsWith("Foot", StringComparison.Ordinal)) return 0.80f;
        return 0.2f;
    }

    /// <summary>Maps Kenshi's medical body part index (0..6) to the primary struck bone name.</summary>
    public static string BoneForMedicalPart(int medicalPart, bool lowStrike) => medicalPart switch
    {
        0 => "Bip01 Head",
        1 => lowStrike ? "Bip01 Spine" : "Bip01 Spine2",
        2 => "Bip01 Spine",
        3 => "Bip01 L UpperArm",
        4 => "Bip01 R UpperArm",
        5 => "Bip01 L Thigh",
        6 => "Bip01 R Thigh",
        _ => "Bip01 Spine2",
    };

    /// <summary>Alternative bone names used by some Kenshi/Meitou skeletons (e.g. Bip01 vs Bip01 Pelvis).</summary>
    public static readonly Dictionary<string, string[]> BoneAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Bip01 Pelvis"] = ["Bip01 Pelvis", "Bip01"],
        ["Bip01 Spine"] = ["Bip01 Spine", "Bip01 Spine1"],
        ["Bip01 Spine2"] = ["Bip01 Spine2", "Bip01 Spine1"],
    };
}
