// PZA's Active Ragdoll Prototype for Meitou: procedural hip-pivot turning & centripetal lean driver (0.10.0).
// Author: PZA. Licence: GPLv3 or later.
// Host thread steps TurnHipRules for up to 24 nearest conscious standing characters and publishes an immutable snapshot;
// render threads read lock-free in CharacterRenderer.Repose (only when no ActiveRagdoll rig or Meitou ragdoll holds the character).
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Characters;
using Meitou.Modding;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

public static class TurnHipDriver
{
    public const float MaxCameraDistance = 350f;   // 35 m (10 world units = 1 m)
    public const int MaxTrackedCharacters = 24;

    sealed class BoneHandles
    {
        public int Pelvis = -1, Spine = -1, Spine1 = -1, Spine2 = -1, Neck = -1, Head = -1;
        public int LThigh = -1, LCalf = -1, LFoot = -1;
        public int RThigh = -1, RCalf = -1, RFoot = -1;
    }

    static readonly ConditionalWeakTable<SkeletonRig, BoneHandles> s_handles = new();
    static readonly Dictionary<long, TurnHipState> s_states = [];
    static readonly List<(long Key, Vector3 Accel, float Yaw, float DistSq)> s_candidates = [];
    static readonly HashSet<long> s_seen = [];
    static Dictionary<long, TurnHipOutput> s_published = [];

    /// <summary>True when at least one character has an active hip-pivot or turn-lean pose this frame (lock-free).</summary>
    public static bool AnyActive => Volatile.Read(ref s_published).Count > 0;

    /// <summary>True when <paramref name="key"/> (draw key without epoch byte) has an active turn pose this frame (lock-free).</summary>
    public static bool IsActive(long key) => Volatile.Read(ref s_published).ContainsKey(key);

    /// <summary>Number of characters with active turn poses this frame (for status / diagnostics).</summary>
    public static int ActiveCount => Volatile.Read(ref s_published).Count;

    /// <summary>Clears all tracked turn states (new world or setting switched off).</summary>
    public static void Clear()
    {
        s_states.Clear();
        Volatile.Write(ref s_published, []);
    }

    /// <summary>Host thread (called once per frame from ReposePatch.FrameStep): updates nearby standing characters.</summary>
    public static void UpdateFrame(ModFrame frame, float dt, Vector3 cameraPos, bool enabled)
    {
        if (!enabled || frame.Paused)
        {
            if (!enabled && (s_states.Count > 0 || AnyActive)) Clear();
            return;
        }
        s_candidates.Clear();
        float maxDistSq = MaxCameraDistance * MaxCameraDistance;
        var chars = frame.Snapshot.Characters;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c.Down || c.Body is { Unconscious: true } or { Dead: true } || c.Ragdoll is not null) continue;
            float dSq = Vector3.DistanceSquared(c.Position, cameraPos);
            if (!float.IsFinite(dSq) || dSq > maxDistSq) continue;
            long key = HitBridge.DrawKeyOf(c.Id);
            s_candidates.Add((key, CharacterMotion.Of(key).Acceleration, CharacterMotion.DrawnYaw(frame, i), dSq));
        }

        if (s_candidates.Count > MaxTrackedCharacters)
        {
            s_candidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
            s_candidates.RemoveRange(MaxTrackedCharacters, s_candidates.Count - MaxTrackedCharacters);
        }

        StepCandidates(s_candidates, dt);
    }

    static long s_testTick;

    /// <summary>Offline test entry: steps a list of (drawKey, position, yaw) entries, each call one new tick, and publishes active outputs.</summary>
    public static void StepForTest(ReadOnlySpan<(long Key, Vector3 Pos, float Yaw)> entries, float dt)
    {
        s_candidates.Clear();
        s_testTick++;
        for (int i = 0; i < entries.Length; i++)
        {
            CharacterMotion.Feed(entries[i].Key, s_testTick, entries[i].Pos);
            s_candidates.Add((entries[i].Key, CharacterMotion.Of(entries[i].Key).Acceleration, entries[i].Yaw, 0f));
        }
        StepCandidates(s_candidates, dt);
    }

    static void StepCandidates(List<(long Key, Vector3 Accel, float Yaw, float DistSq)> list, float dt)
    {
        s_seen.Clear();
        Dictionary<long, TurnHipOutput>? next = null;
        for (int i = 0; i < list.Count; i++)
        {
            var (key, accel, yaw, _) = list[i];
            s_seen.Add(key);
            s_states.TryGetValue(key, out var st);
            var output = TurnHipRules.StepWith(ref st, accel, yaw, dt);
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
                foreach (long k in drop) s_states.Remove(k);
        }

        Volatile.Write(ref s_published, next ?? []);
    }

    /// <summary>
    /// Render thread (parallel-safe, lock-free): writes hip-pivot yaw lag, upper-body counter-rotation, centripetal lean,
    /// and two-bone leg IK onto <paramref name="destination"/> for a turning character. Returns false if inactive.
    /// </summary>
    public static bool TryApplyPose(long key, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination, bool? yieldLegIk = null)
    {
        if (!Volatile.Read(ref s_published).TryGetValue(key, out var turn) || !turn.Active)
            return false;
        return ApplyOutput(turn, skelRig, shape, layers, headPitch, destination, yieldLegIk);
    }

    /// <summary>Applies a computed <see cref="TurnHipOutput"/> onto <paramref name="destination"/> (callable directly by offline tests).</summary>
    public static bool ApplyOutput(TurnHipOutput turn, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination, bool? yieldLegIk = null)
    {
        if (!turn.Active || destination.Set.Length != skelRig.BoneCount) return false;
        var h = HandlesOf(skelRig);
        if (h.Pelvis < 0) return false;

        var scratch = skelRig.Rent();
        try
        {
            scratch.PoseDerived(shape, layers, overrides: null, pitch: (headPitch * 0.4f, headPitch * 0.6f));
            Array.Clear(destination.Set, 0, destination.Set.Length);

            Quaternion qHipLag = Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn.HipLagRad);
            Quaternion qLean = turn.LeanAngleRad > 1e-4f
                ? Quaternion.CreateFromAxisAngle(turn.LeanAxisModel, turn.LeanAngleRad)
                : Quaternion.Identity;
            Quaternion qPelvisDelta = Quaternion.Normalize(qLean * qHipLag);

            // Pelvis: full hip lag + centripetal lean.
            SetDelta(destination, scratch.DerivedRotation, h.Pelvis, qPelvisDelta);

            // Upper body: progressively counter-rotates back to facing so chest & head lead the turn while hips pivot underneath.
            SetDelta(destination, scratch.DerivedRotation, h.Spine,
                Quaternion.Normalize(qLean * Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn.HipLagRad * 0.65f)));
            SetDelta(destination, scratch.DerivedRotation, h.Spine1,
                Quaternion.Normalize(qLean * Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn.HipLagRad * 0.35f)));
            Quaternion qChestLean = turn.LeanAngleRad > 1e-4f
                ? Quaternion.CreateFromAxisAngle(turn.LeanAxisModel, turn.LeanAngleRad * 0.85f)
                : Quaternion.Identity;
            SetDelta(destination, scratch.DerivedRotation, h.Spine2, qChestLean);
            Quaternion qHeadLean = turn.LeanAngleRad > 1e-4f
                ? Quaternion.CreateFromAxisAngle(turn.LeanAxisModel, turn.LeanAngleRad * 0.40f)
                : Quaternion.Identity;
            SetDelta(destination, scratch.DerivedRotation, h.Neck, qHeadLean);
            SetDelta(destination, scratch.DerivedRotation, h.Head, qHeadLean);

            // Two-bone leg IK: keep feet pinned to their animated ground positions as the pelvis pivots/banks.
            // Yield leg bones to Meitou 0.36+ native Full-body IK (CharacterIk) when enabled so they never fight/snap.
            if (!(yieldLegIk ?? PoseModifierBridge.IsNativeFullBodyIkEnabled))
            {
                Vector3 pelvisPos = scratch.DerivedPosition[h.Pelvis];
                ApplyLegIk(destination, scratch.DerivedRotation, scratch.DerivedPosition, pelvisPos, qPelvisDelta, h.LThigh, h.LCalf, h.LFoot);
                ApplyLegIk(destination, scratch.DerivedRotation, scratch.DerivedPosition, pelvisPos, qPelvisDelta, h.RThigh, h.RCalf, h.RFoot);
            }

            destination.Weight = 1f;
            return true;
        }
        finally
        {
            skelRig.Return(scratch);
        }
    }

    static void SetDelta(BonePose dst, Quaternion[] derivedRot, int handle, Quaternion delta)
    {
        if (handle < 0 || handle >= dst.Set.Length) return;
        dst.Set[handle] = true;
        dst.Rotation[handle] = Quaternion.Normalize(delta * derivedRot[handle]);
    }

    static void ApplyLegIk(BonePose dst, Quaternion[] derivedRot, Vector3[] derivedPos, Vector3 pelvisPos, Quaternion qPelvisDelta,
        int thigh, int calf, int foot)
    {
        if (thigh < 0 || calf < 0 || foot < 0) return;
        Vector3 hip0 = derivedPos[thigh], knee0 = derivedPos[calf], ankle0 = derivedPos[foot];
        Vector3 hipNew = pelvisPos + Vector3.Transform(hip0 - pelvisPos, qPelvisDelta);
        var (kneeNew, ankleNew) = TurnHipRules.SolveTwoBoneLeg(hipNew, knee0, ankle0, ankle0, knee0);

        Vector3 oldUpper = knee0 - hip0, newUpper = kneeNew - hipNew;
        Vector3 oldLower = ankle0 - knee0, newLower = ankleNew - kneeNew;
        if (oldUpper.LengthSquared() < 1e-5f || newUpper.LengthSquared() < 1e-5f
            || oldLower.LengthSquared() < 1e-5f || newLower.LengthSquared() < 1e-5f)
            return;

        Quaternion qThigh = FromTo(Vector3.Normalize(oldUpper), Vector3.Normalize(newUpper));
        Quaternion qCalf = FromTo(Vector3.Normalize(oldLower), Vector3.Normalize(newLower));

        dst.Set[thigh] = true;
        dst.Rotation[thigh] = Quaternion.Normalize(qThigh * derivedRot[thigh]);
        dst.Set[calf] = true;
        dst.Rotation[calf] = Quaternion.Normalize(qCalf * derivedRot[calf]);
        // Keep the foot sole level with the animated ground contact.
        dst.Set[foot] = true;
        dst.Rotation[foot] = derivedRot[foot];
    }

    static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float d = Vector3.Dot(a, b);
        if (d > 0.99999f) return Quaternion.Identity;
        if (d < -0.99999f)
        {
            Vector3 ax = Vector3.Normalize(Vector3.Cross(a, MathF.Abs(a.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY));
            return Quaternion.CreateFromAxisAngle(ax, MathF.PI);
        }
        Vector3 c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1f + d));
    }

    static BoneHandles HandlesOf(SkeletonRig rig) => s_handles.GetValue(rig, static r =>
    {
        var map = ReposePatch.GetBoneMap(r);
        int Find(string name) => map.TryGetValue(name, out int h) ? h : -1;
        return new BoneHandles
        {
            Pelvis = Find("Bip01 Pelvis"),
            Spine = Find("Bip01 Spine"),
            Spine1 = Find("Bip01 Spine1"),
            Spine2 = Find("Bip01 Spine2"),
            Neck = Find("Bip01 Neck"),
            Head = Find("Bip01 Head"),
            LThigh = Find("Bip01 L Thigh"),
            LCalf = Find("Bip01 L Calf"),
            LFoot = Find("Bip01 L Foot"),
            RThigh = Find("Bip01 R Thigh"),
            RCalf = Find("Bip01 R Calf"),
            RFoot = Find("Bip01 R Foot"),
        };
    });
}
