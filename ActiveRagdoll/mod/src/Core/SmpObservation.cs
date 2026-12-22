// PZA's Active Ragdoll Prototype for Meitou: zero-allocation SMP observation encoder & action decoder.
// Author: PZA. Licence: GPLv3 or later.
// Matches MimicKit's char_env.compute_char_obs layout 1-to-1 for kenshi_humanoid.xml (18 bodies, 51 DoFs, 5 key bodies):
//   [0]        root_h (pelvis height above ground, metres, normalized by standingHeight / 0.96)
//   [1..7]     root_rot_obs: 6D tan-norm (local +X fwd, local +Z up in MimicKit frame)
//   [7..10]    root_vel_obs (m/s, MimicKit heading-local frame)
//   [10..13]   root_ang_vel_obs (rad/s, MimicKit heading-local frame)
//   [13..115]  17 non-root joints x 6D tan-norm of relative joint rotation (MimicKit frame)
//   [115..166] 17 non-root joints x 3D relative angular velocity (rad/s, MimicKit frame)
//   [166..181] 5 key bodies (head, r_hand, l_hand, r_foot, l_foot) x 3D position relative to pelvis (metres, heading-local)
// Total CanonicalObsDim = 1 + 6 + 6 + 102 + 51 + 15 = 181 floats.
// Action layout (51 floats):
//   17 non-root joints x 3 floats: target relative expmap rotation (rad, MimicKit frame) -> AngularServo target quaternion.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace PZA.ActiveRagdoll.Meitou.Core;

public static class SmpObservation
{
    public const int JointCount = 17;
    public const int KeyBodyCount = 5;
    public const int CanonicalObsDim = 1 + 6 + 6 + JointCount * 6 + JointCount * 3 + KeyBodyCount * 3;   // 181
    public const int CanonicalActionDim = JointCount * 3;                                                // 51
    const float UnitsToMetres = 0.1f;

    // Canonical segment indices in HumanoidRigSpec.Humanoid for key_bodies: ["head", "r_hand", "l_hand", "r_foot", "l_foot"]
    static readonly int[] KeyBodySegments = [5, 11, 8, 17, 14];

    /// <summary>Converts a Kenshi vector (+X left, +Y up, +Z fwd) into MimicKit basis (+X fwd, +Y left, +Z up).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector3 KenshiToMimic(Vector3 k) => new(k.Z, k.X, k.Y);

    /// <summary>Converts a MimicKit vector (+X fwd, +Y left, +Z up) into Kenshi basis (+X left, +Y up, +Z fwd).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector3 MimicToKenshi(Vector3 m) => new(m.Y, m.Z, m.X);

    /// <summary>Quaternion -> shortest-arc 3D exponential map (axis * angle, radians).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector3 QuatToExpMap(Quaternion q)
    {
        float lenSq = q.LengthSquared();
        if (!(lenSq > 1e-8f) || !float.IsFinite(lenSq)) return Vector3.Zero;
        q = Quaternion.Normalize(q);
        if (q.W < 0f) q = -q;
        var v = new Vector3(q.X, q.Y, q.Z);
        float s = v.Length();
        if (s < 1e-6f) return Vector3.Zero;
        float ang = 2f * MathF.Atan2(s, Math.Clamp(q.W, -1f, 1f));
        return v * (ang / s);
    }

    /// <summary>3D exponential map (axis * angle, radians) -> unit quaternion.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Quaternion ExpMapToQuat(Vector3 e)
    {
        float ang = e.Length();
        if (!(ang > 1e-6f) || !float.IsFinite(ang)) return Quaternion.Identity;
        float half = 0.5f * ang;
        Vector3 ax = e * (MathF.Sin(half) / ang);
        return Quaternion.Normalize(new Quaternion(ax.X, ax.Y, ax.Z, MathF.Cos(half)));
    }

    /// <summary>MimicKit torch_util.quat_to_tan_norm: rotated +Z (forward in Kenshi -> +X tan in MimicKit) and +Y (up in Kenshi -> +Z norm in MimicKit).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void WriteTanNormKenshi(Span<float> dst, ref int k, Quaternion qKenshi)
    {
        Vector3 tan = KenshiToMimic(Vector3.Transform(Vector3.UnitZ, qKenshi));
        Vector3 norm = KenshiToMimic(Vector3.Transform(Vector3.UnitY, qKenshi));
        WriteVec3(dst, ref k, tan);
        WriteVec3(dst, ref k, norm);
    }

    /// <summary>
    /// Encodes the rig's current physical state into <paramref name="obs"/> (length >= 181) matching MimicKit's compute_char_obs with zero allocations.
    /// </summary>
    public static bool Encode(ActiveRagdollRig rig, float groundY, float standingHeight, Span<float> obs)
    {
        if (obs.Length < CanonicalObsDim || rig.SegmentCount < 2) return false;
        obs[..CanonicalObsDim].Clear();

        if (!rig.TryGetSegmentKinematics(0, out var rootPose, out var rootLinVel, out var rootAngVel, out _))
            return false;

        // Race-scale normalized root height in nominal human metres (standing pelvis = 0.96 m)
        float hScale = standingHeight > 1f ? (9.6f / standingHeight) : 1f;
        float rootH = (rootPose.Position.Y - groundY) * UnitsToMetres * hScale;

        // Heading-invariant horizontal frame (removes yaw around Kenshi +Y)
        Vector3 fwd = Vector3.Transform(Vector3.UnitZ, rootPose.Orientation);
        float yaw = MathF.Atan2(fwd.X, fwd.Z);
        Quaternion invHeading = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -yaw);
        Quaternion localRootRot = Quaternion.Normalize(invHeading * rootPose.Orientation);

        Vector3 localLinVel = KenshiToMimic(Vector3.Transform(rootLinVel, invHeading)) * UnitsToMetres;
        Vector3 localAngVel = KenshiToMimic(Vector3.Transform(rootAngVel, invHeading));

        int k = 0;
        obs[k++] = float.IsFinite(rootH) ? Math.Clamp(rootH, -0.5f, 3f) : 0.96f;
        WriteTanNormKenshi(obs, ref k, localRootRot);
        WriteVec3(obs, ref k, localLinVel);
        WriteVec3(obs, ref k, localAngVel);

        // 17 non-root joints: 6D tan-norm relative rotations (102 floats)
        int count = Math.Min(JointCount, rig.SegmentCount - 1);
        for (int j = 0; j < count; j++)
        {
            int segIdx = j + 1;
            if (!rig.TryGetSegmentKinematics(segIdx, out var cPose, out _, out _, out int parentIdx)
                || parentIdx < 0
                || !rig.TryGetSegmentKinematics(parentIdx, out var pPose, out _, out _, out _))
            {
                k += 6;
                continue;
            }
            Quaternion rel = Quaternion.Normalize(Quaternion.Conjugate(pPose.Orientation) * cPose.Orientation);
            WriteTanNormKenshi(obs, ref k, rel);
        }
        k = 13 + JointCount * 6;

        // 17 non-root joints: 3D local angular velocities (51 floats)
        for (int j = 0; j < count; j++)
        {
            int segIdx = j + 1;
            if (!rig.TryGetSegmentKinematics(segIdx, out _, out _, out var cAngVel, out int parentIdx)
                || parentIdx < 0
                || !rig.TryGetSegmentKinematics(parentIdx, out var pPose, out _, out var pAngVel, out _))
            {
                k += 3;
                continue;
            }
            Vector3 relAngVelK = Vector3.Transform(cAngVel - pAngVel, Quaternion.Conjugate(pPose.Orientation));
            WriteVec3(obs, ref k, KenshiToMimic(relAngVelK));
        }
        k = 13 + JointCount * 9;

        // 5 key bodies (head, r_hand, l_hand, r_foot, l_foot): positions relative to root in heading-local metres (15 floats)
        for (int b = 0; b < KeyBodyCount; b++)
        {
            int segIdx = KeyBodySegments[b];
            if (rig.TryGetSegmentKinematics(segIdx, out var bPose, out _, out _, out _))
            {
                Vector3 relPos = Vector3.Transform(bPose.Position - rootPose.Position, invHeading) * UnitsToMetres * hScale;
                WriteVec3(obs, ref k, KenshiToMimic(relPos));
            }
            else k += 3;
        }
        return true;
    }

    /// <summary>Decodes 51-float MimicKit expmap action vector into per-joint relative target quaternions (Kenshi frame) on <paramref name="rig"/>.</summary>
    public static void ApplyActionTargets(ActiveRagdollRig rig, ReadOnlySpan<float> action, float blend = 1f)
    {
        if (action.Length < CanonicalActionDim || rig.SegmentCount < 2) return;
        float w = Math.Clamp(blend, 0f, 1f);
        if (w <= 1e-4f) return;

        int count = Math.Min(JointCount, rig.SegmentCount - 1);
        for (int j = 0; j < count; j++)
        {
            int o = j * 3;
            Vector3 expMimic = new(action[o], action[o + 1], action[o + 2]);
            Vector3 expKenshi = MimicToKenshi(expMimic);
            Quaternion qDelta = ExpMapToQuat(expKenshi * w);
            rig.SetSegmentTargetDelta(j + 1, qDelta);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void WriteVec3(Span<float> dst, ref int k, Vector3 v)
    {
        dst[k++] = float.IsFinite(v.X) ? v.X : 0f;
        dst[k++] = float.IsFinite(v.Y) ? v.Y : 0f;
        dst[k++] = float.IsFinite(v.Z) ? v.Z : 0f;
    }
}
