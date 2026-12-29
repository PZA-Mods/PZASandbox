// PZA's Active Ragdoll for Meitou: procedural foot-placement IK on stairs, ramps, and uneven terrain.
// Author: PZA. Licence: GPLv3 or later.
// Host thread raycasts both feet against ActiveRagdollWorld's StaticTiles (terrain + buildings + stairs + ramps)
// for up to 24 nearest conscious standing characters and publishes an immutable snapshot.
// Render threads read lock-free in IPoseModifier.ResolveBonePose (or ReposePrefix fallback) and compose cleanly with TurnHipDriver.
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Characters;
using Meitou.Modding;
using PZA.ActiveRagdoll.Meitou.Core;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

public static class FootIkDriver
{
    public const int MaxTrackedCharacters = 24;
    public const float MaxDistanceFromCamera = 600f; // 60 m

    // Host thread state
    static readonly Dictionary<long, FootIkState> s_states = [];
    static readonly HashSet<long> s_seen = [];
    static readonly List<(long Key, Vector3 Pos, float Yaw, float DistSq)> s_candidates = [];

    // Latest animated model-space foot XZ offsets reported by render threads so raycasts hit the exact foot positions.
    static readonly ConcurrentDictionary<long, (Vector3 LeftFoot, Vector3 RightFoot)> s_footHints = new();

    // Immutable snapshot swapped once per frame by host thread; read lock-free by parallel pose workers.
    static Dictionary<long, FootIkOutput> s_published = [];

    // Cached bone handles per SkeletonRig.
    sealed class RigHandles
    {
        public int Root, Pelvis, Spine, Spine1, LThigh, LCalf, LFoot, RThigh, RCalf, RFoot;
    }
    static readonly ConditionalWeakTable<SkeletonRig, RigHandles> s_handles = new();

    public static bool AnyActive => Volatile.Read(ref s_published).Count > 0;

    public static bool IsActive(long drawKeyMasked) => Volatile.Read(ref s_published).ContainsKey(drawKeyMasked);

    public static void Clear()
    {
        s_states.Clear();
        s_seen.Clear();
        s_candidates.Clear();
        s_footHints.Clear();
        Volatile.Write(ref s_published, []);
    }

    /// <summary>Host thread (once a frame in ReposePatch.FrameStep): raycasts left/right feet and publishes FootIkOutput.</summary>
    public static void UpdateFrame(ModFrame frame, float dt, ActiveRagdollWorld world, Vector3 cameraPos, bool enabled)
    {
        if (!enabled || world.Environment is null)
        {
            if (Volatile.Read(ref s_published).Count > 0) Clear();
            return;
        }

        s_candidates.Clear();
        float maxDistSq = MaxDistanceFromCamera * MaxDistanceFromCamera;
        var chars = frame.Snapshot.Characters;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c.Animal || c.Down || c.Body is not { Unconscious: false, Dead: false } || c.Ragdoll is not null) continue;
            float dSq = Vector3.DistanceSquared(c.Position, cameraPos);
            if (dSq > maxDistSq) continue;
            s_candidates.Add((HitBridge.DrawKeyOf(c.Id), c.Position, c.Yaw, dSq));
        }

        if (s_candidates.Count > MaxTrackedCharacters)
        {
            s_candidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
            s_candidates.RemoveRange(MaxTrackedCharacters, s_candidates.Count - MaxTrackedCharacters);
        }

        s_seen.Clear();
        Dictionary<long, FootIkOutput>? next = null;
        for (int i = 0; i < s_candidates.Count; i++)
        {
            var (key, pos, yaw, _) = s_candidates[i];
            s_seen.Add(key);

            // Stream static terrain/building/stair tiles around the nearest characters (nearest 6 get tile coverage budget).
            if (i < 6) world.CoverPoint(pos, 16f);

            // Compute world XZ for left and right feet using last animated foot hint (or default ±1.35 u stance).
            Vector3 lLocal = new(1.35f, 0f, 0f), rLocal = new(-1.35f, 0f, 0f);
            if (s_footHints.TryGetValue(key, out var hint))
            {
                lLocal = hint.LeftFoot;
                rLocal = hint.RightFoot;
            }
            float cy = MathF.Cos(yaw), sy = MathF.Sin(yaw);
            Vector3 fwdWorld = new(sy, 0f, cy);
            float lx = pos.X + lLocal.X * cy + lLocal.Z * sy;
            float lz = pos.Z - lLocal.X * sy + lLocal.Z * cy;
            float rx = pos.X + rLocal.X * cy + rLocal.Z * sy;
            float rz = pos.Z - rLocal.X * sy + rLocal.Z * cy;

            // 2-ray heel + toe probe per foot (eliminates stair-lip height jumps and gives clean tread slope).
            float fromY = pos.Y + 6.5f;
            const float heelBack = -0.45f, toeFwd = 0.95f;
            bool lhHit = world.TryGroundSurface(lx + fwdWorld.X * heelBack, lz + fwdWorld.Z * heelBack, fromY, 14f, out float lhY, out Vector3 lhN);
            bool ltHit = world.TryGroundSurface(lx + fwdWorld.X * toeFwd, lz + fwdWorld.Z * toeFwd, fromY, 14f, out float ltY, out Vector3 ltN);
            var (lHit, lY, lN) = FootIkRules.CombineHeelToe(lhHit, lhY, lhN, ltHit, ltY, ltN, fwdWorld, toeFwd - heelBack);

            bool rhHit = world.TryGroundSurface(rx + fwdWorld.X * heelBack, rz + fwdWorld.Z * heelBack, fromY, 14f, out float rhY, out Vector3 rhN);
            bool rtHit = world.TryGroundSurface(rx + fwdWorld.X * toeFwd, rz + fwdWorld.Z * toeFwd, fromY, 14f, out float rtY, out Vector3 rtN);
            var (rHit, rY, rN) = FootIkRules.CombineHeelToe(rhHit, rhY, rhN, rtHit, rtY, rtN, fwdWorld, toeFwd - heelBack);

            s_states.TryGetValue(key, out var st);
            var output = FootIkRules.Step(ref st, pos.Y, yaw, lHit, lY, lN, rHit, rY, rN, dt);
            s_states[key] = st;
            if (output.Active)
                (next ??= [])[key] = output;
        }

        if (s_states.Count > s_seen.Count)
        {
            List<long>? drop = null;
            foreach (long k in s_states.Keys)
                if (!s_seen.Contains(k)) (drop ??= []).Add(k);
            if (drop is not null)
                foreach (long k in drop) { s_states.Remove(k); s_footHints.TryRemove(k, out _); }
        }

        Volatile.Write(ref s_published, next ?? []);
    }

    /// <summary>
    /// Render thread (parallel-safe, lock-free): applies pelvis drop, 2-bone leg IK, and ankle slope alignment
    /// onto <paramref name="destination"/>. If <paramref name="composeOnExisting"/> is true (e.g. TurnHipDriver already wrote
    /// pelvis/spine), preserves existing upper-body rotations while updating root drop + legs/ankles.
    /// </summary>
    public static bool TryApplyPose(long key, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination, bool composeOnExisting = false)
    {
        if (!Volatile.Read(ref s_published).TryGetValue(key, out var ik) || !ik.Active)
            return false;
        return ApplyOutput(key, ik, skelRig, shape, layers, headPitch, destination, composeOnExisting);
    }

    /// <summary>Applies a computed <see cref="FootIkOutput"/> onto <paramref name="destination"/> (callable directly by offline tests).</summary>
    public static bool ApplyOutput(long key, FootIkOutput ik, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination, bool composeOnExisting = false)
    {
        if (!ik.Active || destination.Set.Length != skelRig.BoneCount) return false;
        var h = HandlesOf(skelRig);
        if (h.Root < 0 || h.LThigh < 0 || h.LCalf < 0 || h.LFoot < 0 || h.RThigh < 0 || h.RCalf < 0 || h.RFoot < 0)
            return false;

        var scratch = skelRig.Rent();
        try
        {
            scratch.PoseDerived(shape, layers, overrides: null, pitch: (headPitch * 0.4f, headPitch * 0.6f));
            if (!composeOnExisting)
                Array.Clear(destination.Set, 0, destination.Set.Length);

            // Record animated foot XZ hints for next host-thread raycast.
            Vector3 lFootAnim = scratch.DerivedPosition[h.LFoot];
            Vector3 rFootAnim = scratch.DerivedPosition[h.RFoot];
            if (key != 0) s_footHints[key] = (lFootAnim, rFootAnim);

            // Drop/lift the root bone (Bip01) vertically so the lower foot reaches the lower stair/ramp cleanly.
            Vector3 rootPos = scratch.DerivedPosition[h.Root];
            Vector3 droppedRoot = rootPos + new Vector3(0f, ik.PelvisOffset, 0f);
            destination.Set[h.Root] = true;
            destination.Rotation[h.Root] = scratch.DerivedRotation[h.Root];
            destination.Position[h.Root] = droppedRoot;

            // Subtle hip roll toward the lower step with upper-spine counter-roll to keep the chest/head balanced.
            if (MathF.Abs(ik.HipRollRad) > 1e-4f && h.Pelvis >= 0)
            {
                Quaternion qPelvisBase = composeOnExisting && destination.Set[h.Pelvis] ? destination.Rotation[h.Pelvis] : scratch.DerivedRotation[h.Pelvis];
                destination.Set[h.Pelvis] = true;
                destination.Rotation[h.Pelvis] = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, ik.HipRollRad) * qPelvisBase);
                if (h.Spine >= 0)
                {
                    Quaternion qSpineBase = composeOnExisting && destination.Set[h.Spine] ? destination.Rotation[h.Spine] : scratch.DerivedRotation[h.Spine];
                    destination.Set[h.Spine] = true;
                    destination.Rotation[h.Spine] = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, ik.HipRollRad * 0.45f) * qSpineBase);
                }
                if (h.Spine1 >= 0)
                {
                    Quaternion qSpine1Base = composeOnExisting && destination.Set[h.Spine1] ? destination.Rotation[h.Spine1] : scratch.DerivedRotation[h.Spine1];
                    destination.Set[h.Spine1] = true;
                    destination.Rotation[h.Spine1] = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, ik.HipRollRad * 0.15f) * qSpine1Base);
                }
            }

            // Solve both legs in model space relative to the shifted root.
            SolveLeg(destination, scratch.DerivedRotation, scratch.DerivedPosition,
                h.LThigh, h.LCalf, h.LFoot, ik.PelvisOffset, ik.LeftFootTargetY, ik.LeftNormalModel);
            SolveLeg(destination, scratch.DerivedRotation, scratch.DerivedPosition,
                h.RThigh, h.RCalf, h.RFoot, ik.PelvisOffset, ik.RightFootTargetY, ik.RightNormalModel);

            destination.Weight = 1f;
            return true;
        }
        finally
        {
            skelRig.Return(scratch);
        }
    }

    static void SolveLeg(
        BonePose dst,
        Quaternion[] derivedRot,
        Vector3[] derivedPos,
        int hThigh, int hCalf, int hFoot,
        float pelvisOffset, float footTargetY, Vector3 slopeNormalModel)
    {
        Vector3 hip0 = derivedPos[hThigh];
        Vector3 knee0 = derivedPos[hCalf];
        Vector3 foot0 = derivedPos[hFoot];

        float lockW = FootIkRules.GroundLockWeight(foot0.Y);
        if (lockW <= 0.01f) return;

        // Relative to the dropped root, clamp vertical foot lift so the knee never hyper-folds into a kneel on steep hillsides.
        float relLift = Math.Clamp(footTargetY - pelvisOffset, -1.2f, 2.5f) * lockW;
        Vector3 targetFoot = foot0 + new Vector3(0f, relLift, 0f);

        // Knee bends forward (+Z in Kenshi Bip01 model space), preserving natural anatomical hinge direction.
        Vector3 poleHint = knee0 + new Vector3(0f, 0f, 3.5f);
        var (knee1, foot1) = TurnHipRules.SolveTwoBoneLeg(hip0, knee0, foot0, targetFoot, poleHint);

        Vector3 thighDir0 = knee0 - hip0, thighDir1 = knee1 - hip0;
        Vector3 calfDir0 = foot0 - knee0, calfDir1 = foot1 - knee1;

        Quaternion qThigh = FromToRotation(thighDir0, thighDir1);
        Quaternion qCalf = FromToRotation(calfDir0, calfDir1);

        dst.Set[hThigh] = true;
        dst.Rotation[hThigh] = Quaternion.Normalize(qThigh * derivedRot[hThigh]);
        dst.Set[hCalf] = true;
        dst.Rotation[hCalf] = Quaternion.Normalize(qCalf * derivedRot[hCalf]);

        // Align boot sole to the stair/ramp surface normal (blended by ground-lock weight).
        Quaternion qSlope = FootIkRules.AnkleTiltRotation(slopeNormalModel);
        if (lockW < 0.999f)
            qSlope = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, qSlope, lockW));
        dst.Set[hFoot] = true;
        dst.Rotation[hFoot] = Quaternion.Normalize(qSlope * derivedRot[hFoot]);
    }

    static Quaternion FromToRotation(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-5f || lb < 1e-5f) return Quaternion.Identity;
        Vector3 u = a / la, v = b / lb;
        float dot = Math.Clamp(Vector3.Dot(u, v), -1f, 1f);
        if (dot > 0.99995f) return Quaternion.Identity;
        if (dot < -0.99995f)
        {
            Vector3 ortho = MathF.Abs(u.X) < 0.9f ? Vector3.Cross(u, Vector3.UnitX) : Vector3.Cross(u, Vector3.UnitY);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(ortho), MathF.PI);
        }
        Vector3 axis = Vector3.Cross(u, v);
        return Quaternion.Normalize(new Quaternion(axis.X, axis.Y, axis.Z, 1f + dot));
    }

    static RigHandles HandlesOf(SkeletonRig rig) => s_handles.GetValue(rig, static r =>
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int h = 0; h < r.BoneCount; h++)
            if (r.ByHandle[h]?.Name is { Length: > 0 } name) map[name] = h;
        int Find(string n) => map.TryGetValue(n, out int h) ? h : -1;
        return new RigHandles
        {
            Root = Find("Bip01"),
            Pelvis = Find("Bip01 Pelvis"),
            Spine = Find("Bip01 Spine"),
            Spine1 = Find("Bip01 Spine1"),
            LThigh = Find("Bip01 L Thigh"),
            LCalf = Find("Bip01 L Calf"),
            LFoot = Find("Bip01 L Foot"),
            RThigh = Find("Bip01 R Thigh"),
            RCalf = Find("Bip01 R Calf"),
            RFoot = Find("Bip01 R Foot"),
        };
    });
}
