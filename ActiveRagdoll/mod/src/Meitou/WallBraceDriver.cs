// PZA's Active Ragdoll for Meitou: procedural Hand-on-Wall / Railing / Post Brace IK driver.
// Author: PZA. Licence: GPLv3 or later.
// Host thread casts lateral rays at chest/railing height against ActiveRagdollWorld's StaticTiles for up to 12 nearest
// conscious standing/slow-walking characters; render threads solve 2-bone arm IK lock-free and compose cleanly with
// TurnHipDriver and FootIkDriver inside IPoseModifier.ResolveBonePose (or ReposePrefix fallback).
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Characters;
using Meitou.Modding;
using PZA.ActiveRagdoll.Meitou.Core;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

public static class WallBraceDriver
{
    public const int MaxTrackedCharacters = 12;
    public const float MaxDistanceFromCamera = 450f; // 45 m

    static readonly Dictionary<long, WallBraceState> s_states = [];
    static readonly HashSet<long> s_seen = [];
    static readonly List<(long Key, Vector3 Pos, float Yaw, float DistSq)> s_candidates = [];
    // Exact world rotation reported by PoseModifier / ReposePrefix from Live.World so left/right probes match the rendered mesh 100%.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Quaternion> s_worldRots = new();
    static Dictionary<long, WallBraceOutput> s_published = [];

    /// <summary>Records the character's exact rendered world rotation from Live.World / PoseModifierContext.World.</summary>
    public static void RegisterWorldRotation(long drawKeyMasked, in Matrix4x4 world)
    {
        if (Matrix4x4.Decompose(world, out _, out var rot, out _) && float.IsFinite(rot.W) && rot.LengthSquared() > 1e-6f)
            s_worldRots[drawKeyMasked] = Quaternion.Normalize(rot);
    }

    sealed class RigHandles
    {
        public int LUpperArm, LForearm, LHand, RUpperArm, RForearm, RHand;
    }
    static readonly ConditionalWeakTable<SkeletonRig, RigHandles> s_handles = new();

    public static bool AnyActive => Volatile.Read(ref s_published).Count > 0;

    public static bool IsActive(long drawKeyMasked) => Volatile.Read(ref s_published).ContainsKey(drawKeyMasked);

    public static void Clear()
    {
        s_states.Clear();
        s_seen.Clear();
        s_candidates.Clear();
        s_worldRots.Clear();
        Volatile.Write(ref s_published, []);
    }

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
        Dictionary<long, WallBraceOutput>? next = null;
        for (int i = 0; i < s_candidates.Count; i++)
        {
            var (key, pos, yaw, _) = s_candidates[i];
            s_seen.Add(key);

            if (i < 4) world.CoverPoint(pos, 16f);

            s_states.TryGetValue(key, out var st);
            float speed = CharacterMotion.Of(key).GroundSpeed;

            // Use exact rendered world rotation from Live.World when available (guarantees left/right match the mesh 100%).
            Quaternion rootRot = s_worldRots.TryGetValue(key, out var cachedRot)
                ? cachedRot
                : Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            Vector3 fwd = Vector3.Transform(Vector3.UnitZ, rootRot);
            Vector3 left = Vector3.Transform(Vector3.UnitX, rootRot);
            fwd.Y = 0f; left.Y = 0f;
            if (fwd.LengthSquared() > 1e-6f) fwd = Vector3.Normalize(fwd);
            if (left.LengthSquared() > 1e-6f) left = Vector3.Normalize(left);

            // Probe slightly forward of the shoulders at chest height (11.5 u) and waist/railing height (8.8 u).
            bool lHit = ProbeSide(world, pos, rootRot, left, fwd, out Vector3 lPosModel, out Vector3 lNormModel);
            bool rHit = ProbeSide(world, pos, rootRot, -left, fwd, out Vector3 rPosModel, out Vector3 rNormModel);

            var output = WallBraceRules.Step(ref st, lHit, lPosModel, lNormModel, rHit, rPosModel, rNormModel, speed, dt);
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

    static bool ProbeSide(ActiveRagdollWorld world, Vector3 rootPos, Quaternion rootRot, Vector3 sideDirWorld, Vector3 fwdWorld,
        out Vector3 hitModel, out Vector3 normModel)
    {
        hitModel = default;
        normModel = Vector3.UnitX;
        Vector3 dir = Vector3.Normalize(sideDirWorld + fwdWorld * 0.25f);
        Quaternion invRot = Quaternion.Conjugate(rootRot);
        // Check chest height (walls/pillars) first, then waist height (railings/balustrades).
        foreach (float h in new[] { 11.5f, 8.8f })
        {
            Vector3 origin = rootPos + new Vector3(0f, h, 0f) + fwdWorld * 0.8f;
            if (world.TryRaycast(origin, dir, WallBraceRules.MaxWallDist, out Vector3 wHit, out Vector3 wNorm))
            {
                hitModel = Vector3.Transform(wHit - rootPos, invRot);
                normModel = Vector3.Transform(wNorm, invRot);
                return true;
            }
        }
        return false;
    }

    public static bool TryApplyPose(long key, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination, bool composeOnExisting = false)
    {
        if (!Volatile.Read(ref s_published).TryGetValue(key, out var wb) || !wb.Active)
            return false;
        return ApplyOutput(wb, skelRig, shape, layers, headPitch, destination, composeOnExisting);
    }

    public static bool ApplyOutput(WallBraceOutput wb, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination, bool composeOnExisting = false)
    {
        if (!wb.Active || destination.Set.Length != skelRig.BoneCount) return false;
        var h = HandlesOf(skelRig);
        if (h.LUpperArm < 0 || h.LForearm < 0 || h.LHand < 0 || h.RUpperArm < 0 || h.RForearm < 0 || h.RHand < 0)
            return false;

        var scratch = skelRig.Rent();
        try
        {
            scratch.PoseDerived(shape, layers, overrides: null, pitch: (headPitch * 0.4f, headPitch * 0.6f));
            if (!composeOnExisting)
                Array.Clear(destination.Set, 0, destination.Set.Length);

            if (wb.LeftWeight > WallBraceRules.ActiveWeightThreshold)
                SolveArm(destination, scratch.DerivedRotation, scratch.DerivedPosition,
                    h.LUpperArm, h.LForearm, h.LHand, wb.LeftTargetModel, wb.LeftWeight, isLeft: true);
            if (wb.RightWeight > WallBraceRules.ActiveWeightThreshold)
                SolveArm(destination, scratch.DerivedRotation, scratch.DerivedPosition,
                    h.RUpperArm, h.RForearm, h.RHand, wb.RightTargetModel, wb.RightWeight, isLeft: false);

            destination.Weight = 1f;
            return true;
        }
        finally
        {
            skelRig.Return(scratch);
        }
    }

    static void SolveArm(
        BonePose dst,
        Quaternion[] derivedRot,
        Vector3[] derivedPos,
        int hUpper, int hFore, int hHand,
        Vector3 targetHand, float weight, bool isLeft)
    {
        Vector3 shoulder = derivedPos[hUpper];
        Vector3 elbow0 = derivedPos[hFore];
        Vector3 hand0 = derivedPos[hHand];

        // Guard against any target crossing in front of the chest: keep target strictly outside the shoulder on its own side.
        float shoulderSide = isLeft ? 1f : -1f;
        if ((targetHand.X - shoulder.X) * shoulderSide < 0.75f)
            targetHand.X = shoulder.X + shoulderSide * 0.75f;
        targetHand.Y = Math.Clamp(targetHand.Y, shoulder.Y - 4.2f, shoulder.Y + 0.5f);

        // Elbow bends naturally outward, slightly down, and back (-Z).
        Vector3 pole = elbow0 + new Vector3(isLeft ? 2.5f : -2.5f, -2.5f, -2.0f);
        var (elbow1, hand1) = TurnHipRules.SolveTwoBoneLeg(shoulder, elbow0, hand0, targetHand, pole);

        Quaternion qUpper = FromToRotation(elbow0 - shoulder, elbow1 - shoulder);
        Quaternion qFore = FromToRotation(hand0 - elbow0, hand1 - elbow1);

        Quaternion targetUpper = Quaternion.Normalize(qUpper * derivedRot[hUpper]);
        Quaternion targetFore = Quaternion.Normalize(qFore * derivedRot[hFore]);

        dst.Set[hUpper] = true;
        dst.Rotation[hUpper] = weight >= 0.999f ? targetUpper : Quaternion.Normalize(Quaternion.Slerp(derivedRot[hUpper], targetUpper, weight));
        dst.Set[hFore] = true;
        dst.Rotation[hFore] = weight >= 0.999f ? targetFore : Quaternion.Normalize(Quaternion.Slerp(derivedRot[hFore], targetFore, weight));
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
            LUpperArm = Find("Bip01 L UpperArm"),
            LForearm = Find("Bip01 L Forearm"),
            LHand = Find("Bip01 L Hand"),
            RUpperArm = Find("Bip01 R UpperArm"),
            RForearm = Find("Bip01 R Forearm"),
            RHand = Find("Bip01 R Hand"),
        };
    });
}
