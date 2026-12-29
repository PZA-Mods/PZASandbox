// PZA's Active Ragdoll for Meitou: procedural Idle Wall-Lean & Smoking driver (Swampers & idle NPCs).
// Author: PZA. Licence: GPLv3 or later.
// Host thread casts left/right/back wall rays against StaticTiles for idle conscious humanoids and steps IdleLeanSmokeRules.
// Render threads solve 2-bone IK for the leaning arm + free smoking arm, apply relaxed spine/head lean & exhale tilt,
// and publish lock-free hand/mouth world positions for subtle spliff ember + rising smoke wisp visuals.
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Characters;
using Meitou.Modding;
using PZA.ActiveRagdoll.Meitou.Core;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

public readonly record struct SmokeVisualSnapshot(
    Vector3 HandWorld,
    Vector3 SpliffDirWorld,
    Vector3 MouthWorld,
    Vector3 ExhaleDirWorld,
    float EmberGlow,
    float ExhaleWeight,
    float PhaseTime);

public static class IdleLeanSmokeDriver
{
    public const int MaxTrackedCharacters = 12;
    public const float MaxDistanceFromCamera = 450f;

    static readonly Dictionary<long, IdleLeanSmokeState> s_states = [];
    static readonly HashSet<long> s_seen = [];
    static readonly List<(long Key, Vector3 Pos, float Yaw, float DistSq)> s_candidates = [];
    static readonly ConcurrentDictionary<long, Quaternion> s_worldRots = new();
    static readonly ConcurrentDictionary<long, SmokeVisualSnapshot> s_visuals = new();
    static Dictionary<long, IdleLeanSmokeOutput> s_published = [];

    public static void RegisterWorldRotation(long drawKeyMasked, in Matrix4x4 world)
    {
        if (Matrix4x4.Decompose(world, out _, out var rot, out _) && float.IsFinite(rot.W) && rot.LengthSquared() > 1e-6f)
            s_worldRots[drawKeyMasked] = Quaternion.Normalize(rot);
    }

    sealed class RigHandles
    {
        public int Root, Spine1, Spine2, Neck, Head;
        public int LUpperArm, LForearm, LHand, RUpperArm, RForearm, RHand;
    }
    static readonly ConditionalWeakTable<SkeletonRig, RigHandles> s_handles = new();

    public static bool AnyActive => Volatile.Read(ref s_published).Count > 0;
    public static bool IsActive(long drawKeyMasked) => Volatile.Read(ref s_published).ContainsKey(drawKeyMasked);
    public static bool HasVisuals => !s_visuals.IsEmpty;
    public static IEnumerable<SmokeVisualSnapshot> Visuals => s_visuals.Values;

    public static void Clear()
    {
        s_states.Clear();
        s_seen.Clear();
        s_candidates.Clear();
        s_worldRots.Clear();
        s_visuals.Clear();
        Volatile.Write(ref s_published, []);
    }

    public static void UpdateFrame(ModFrame frame, float dt, ActiveRagdollWorld world, Vector3 cameraPos, bool enabled)
    {
        if (!enabled || world.Environment is null)
        {
            if (Volatile.Read(ref s_published).Count > 0 || !s_visuals.IsEmpty) Clear();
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
        Dictionary<long, IdleLeanSmokeOutput>? next = null;
        for (int i = 0; i < s_candidates.Count; i++)
        {
            var (key, pos, yaw, _) = s_candidates[i];
            s_seen.Add(key);

            if (i < 4) world.CoverPoint(pos, 16f);

            s_states.TryGetValue(key, out var st);
            float speed = CharacterMotion.Of(key).GroundSpeed;

            Quaternion rootRot = s_worldRots.TryGetValue(key, out var cachedRot)
                ? cachedRot
                : Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            Vector3 fwd = Vector3.Transform(Vector3.UnitZ, rootRot);
            Vector3 left = Vector3.Transform(Vector3.UnitX, rootRot);
            fwd.Y = 0f; left.Y = 0f;
            if (fwd.LengthSquared() > 1e-6f) fwd = Vector3.Normalize(fwd);
            if (left.LengthSquared() > 1e-6f) left = Vector3.Normalize(left);

            bool hasWall = ProbeNearestWall(world, pos, rootRot, left, fwd, out int wallSide, out Vector3 hitModel, out Vector3 normModel);

            uint seed = (uint)(key ^ (key >> 32));
            var output = IdleLeanSmokeRules.Step(ref st, hasWall, wallSide, hitModel, normModel, speed, allowLean: true, allowSmoke: true, seed, dt);
            s_states[key] = st;
            if (output.Active)
            {
                (next ??= [])[key] = output;
                PublishVisual(key, pos, rootRot, output, st.CycleTime);
            }
            else
            {
                s_visuals.TryRemove(key, out _);
            }
        }

        if (s_states.Count > s_seen.Count)
        {
            List<long>? drop = null;
            foreach (long k in s_states.Keys)
                if (!s_seen.Contains(k)) (drop ??= []).Add(k);
            if (drop is not null)
                foreach (long k in drop) { s_states.Remove(k); s_visuals.TryRemove(k, out _); }
        }

        Volatile.Write(ref s_published, next ?? []);
    }

    static bool ProbeNearestWall(ActiveRagdollWorld world, Vector3 rootPos, Quaternion rootRot, Vector3 leftWorld, Vector3 fwdWorld,
        out int wallSide, out Vector3 hitModel, out Vector3 normModel)
    {
        wallSide = -1;
        hitModel = default;
        normModel = Vector3.UnitZ;
        float bestDist = float.MaxValue;
        bool found = false;
        Quaternion invRot = Quaternion.Conjugate(rootRot);

        // Probe left (-1), right (+1), and behind (0) at shoulder (11.2 u) and waist (8.8 u).
        ReadOnlySpan<(int Side, Vector3 Dir)> probes =
        [
            (-1, leftWorld),
            (+1, -leftWorld),
            (0, -fwdWorld),
        ];

        for (int p = 0; p < probes.Length; p++)
        {
            var (side, dir) = probes[p];
            if (dir.LengthSquared() < 1e-6f) continue;
            foreach (float h in new[] { 11.2f, 8.8f })
            {
                Vector3 origin = rootPos + new Vector3(0f, h, 0f);
                if (world.TryRaycast(origin, dir, IdleLeanSmokeRules.MaxWallDist, out Vector3 wHit, out Vector3 wNorm))
                {
                    float d = Vector3.Distance(origin, wHit);
                    if (d >= IdleLeanSmokeRules.MinWallDist && d < bestDist && MathF.Abs(wNorm.Y) < 0.55f)
                    {
                        bestDist = d;
                        wallSide = side;
                        hitModel = Vector3.Transform(wHit - rootPos, invRot);
                        normModel = Vector3.Transform(wNorm, invRot);
                        found = true;
                    }
                    break;
                }
            }
        }
        return found;
    }

    static void PublishVisual(long key, Vector3 rootPos, Quaternion rootRot, IdleLeanSmokeOutput o, float cycleTime)
    {
        if (!o.Smoking) { s_visuals.TryRemove(key, out _); return; }
        float handSign = o.SmokeSide == 0 ? 1f : -1f;
        Vector3 restHandModel = new(handSign * 1.9f, 10.3f, 2.0f);
        Vector3 mouthModel = new(handSign * 0.25f, 15.1f, 1.35f);
        Vector3 handModel = Vector3.Lerp(restHandModel, mouthModel, o.SmokeLift) + o.PelvisShiftModel;
        Vector3 spliffDirModel = Vector3.Normalize(new Vector3(-handSign * 0.25f, 0.20f, 0.90f));
        Vector3 exhaleDirModel = Vector3.Normalize(new Vector3(-handSign * 0.25f, 0.55f, 0.80f));

        s_visuals[key] = new SmokeVisualSnapshot(
            HandWorld: rootPos + Vector3.Transform(handModel, rootRot),
            SpliffDirWorld: Vector3.Transform(spliffDirModel, rootRot),
            MouthWorld: rootPos + Vector3.Transform(mouthModel + o.PelvisShiftModel, rootRot),
            ExhaleDirWorld: Vector3.Transform(exhaleDirModel, rootRot),
            EmberGlow: o.EmberGlow,
            ExhaleWeight: o.ExhaleWeight,
            PhaseTime: cycleTime);
    }

    public static bool TryApplyPose(long key, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination, bool composeOnExisting = false)
    {
        if (!Volatile.Read(ref s_published).TryGetValue(key, out var o) || !o.Active)
            return false;
        return ApplyOutput(o, skelRig, shape, layers, headPitch, destination, composeOnExisting);
    }

    public static bool ApplyOutput(IdleLeanSmokeOutput o, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination, bool composeOnExisting = false)
    {
        if (!o.Active || destination.Set.Length != skelRig.BoneCount) return false;
        var h = HandlesOf(skelRig);
        if (h.Root < 0 || h.Spine2 < 0 || h.Head < 0 || h.LUpperArm < 0 || h.RUpperArm < 0)
            return false;

        var scratch = skelRig.Rent();
        try
        {
            scratch.PoseDerived(shape, layers, overrides: null, pitch: (headPitch * 0.4f, headPitch * 0.6f));
            if (!composeOnExisting)
                Array.Clear(destination.Set, 0, destination.Set.Length);

            var baseRot = scratch.DerivedRotation;
            var basePos = scratch.DerivedPosition;

            // 1. Subtle relaxed pelvis shift toward the wall + drop.
            Quaternion rootRot = destination.Set[h.Root] ? destination.Rotation[h.Root] : baseRot[h.Root];
            Vector3 rootPos = destination.Set[h.Root] ? destination.Position[h.Root] : basePos[h.Root];
            destination.Set[h.Root] = true;
            destination.Rotation[h.Root] = rootRot;
            destination.Position[h.Root] = rootPos + o.PelvisShiftModel;

            // 2. Relaxed torso lean into wall + inhale chest lift.
            Quaternion spineDelta = Quaternion.Normalize(
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, o.SpineRollRad) *
                Quaternion.CreateFromAxisAngle(Vector3.UnitX, o.SpinePitchRad));
            if (h.Spine1 >= 0)
            {
                Quaternion r1 = destination.Set[h.Spine1] ? destination.Rotation[h.Spine1] : baseRot[h.Spine1];
                destination.Set[h.Spine1] = true;
                destination.Rotation[h.Spine1] = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, spineDelta, 0.45f) * r1);
                destination.Position[h.Spine1] = basePos[h.Spine1] + o.PelvisShiftModel;
            }
            {
                Quaternion r2 = destination.Set[h.Spine2] ? destination.Rotation[h.Spine2] : baseRot[h.Spine2];
                destination.Set[h.Spine2] = true;
                destination.Rotation[h.Spine2] = Quaternion.Normalize(spineDelta * r2);
                destination.Position[h.Spine2] = basePos[h.Spine2] + o.PelvisShiftModel;
            }

            // 3. Head tilt: slight nod toward hand on raise, tilt up & away on exhale.
            if (MathF.Abs(o.HeadPitchRad) > 1e-3f || MathF.Abs(o.HeadYawRad) > 1e-3f)
            {
                Quaternion headDelta = Quaternion.Normalize(
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, o.HeadYawRad) *
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, o.HeadPitchRad));
                if (h.Neck >= 0)
                {
                    Quaternion rn = destination.Set[h.Neck] ? destination.Rotation[h.Neck] : baseRot[h.Neck];
                    destination.Set[h.Neck] = true;
                    destination.Rotation[h.Neck] = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, headDelta, 0.4f) * rn);
                    destination.Position[h.Neck] = basePos[h.Neck] + o.PelvisShiftModel;
                }
                Quaternion rh = destination.Set[h.Head] ? destination.Rotation[h.Head] : baseRot[h.Head];
                destination.Set[h.Head] = true;
                destination.Rotation[h.Head] = Quaternion.Normalize(headDelta * rh);
                destination.Position[h.Head] = basePos[h.Head] + o.PelvisShiftModel;
            }

            // 4. Leaning arm rests on the wall (when side-leaning: WallSide -1 = left arm, +1 = right arm).
            if (o.WallSide == -1 && h.LForearm >= 0 && h.LHand >= 0)
                SolveArm(destination, baseRot, basePos, h.LUpperArm, h.LForearm, h.LHand,
                    o.LeanAnchorModel, o.LeanWeight, isLeft: true, clampOutsideShoulder: true);
            else if (o.WallSide == +1 && h.RForearm >= 0 && h.RHand >= 0)
                SolveArm(destination, baseRot, basePos, h.RUpperArm, h.RForearm, h.RHand,
                    o.LeanAnchorModel, o.LeanWeight, isLeft: false, clampOutsideShoulder: true);

            // 5. Free smoking arm: smoothly raises from relaxed chest/hip rest to mouth and back down.
            if (o.Smoking)
            {
                bool smokeLeft = o.SmokeSide == 0;
                float handSign = smokeLeft ? 1f : -1f;
                int up = smokeLeft ? h.LUpperArm : h.RUpperArm;
                int fo = smokeLeft ? h.LForearm : h.RForearm;
                int hd = smokeLeft ? h.LHand : h.RHand;
                if (up >= 0 && fo >= 0 && hd >= 0)
                {
                    Vector3 headP = basePos[h.Head] + o.PelvisShiftModel;
                    Vector3 shoulderP = basePos[up] + o.PelvisShiftModel;
                    Vector3 restTarget = new(shoulderP.X + handSign * 0.4f, shoulderP.Y - 3.2f, shoulderP.Z + 2.1f);
                    Vector3 mouthTarget = headP + new Vector3(handSign * 0.35f, -0.55f, 1.35f);
                    Vector3 handGoal = Vector3.Lerp(restTarget, mouthTarget, o.SmokeLift);
                    SolveArm(destination, baseRot, basePos, up, fo, hd, handGoal, o.LeanWeight, isLeft: smokeLeft, clampOutsideShoulder: false);
                }
            }

            destination.Weight = 1f;
            return true;
        }
        finally
        {
            skelRig.Return(scratch);
        }
    }

    static void SolveArm(BonePose dst, Quaternion[] baseRot, Vector3[] basePos,
        int iUp, int iFo, int iHd, Vector3 handGoal, float weight, bool isLeft, bool clampOutsideShoulder)
    {
        Vector3 shoulder = basePos[iUp], elbow0 = basePos[iFo], hand0 = basePos[iHd];
        if (clampOutsideShoulder)
        {
            if (isLeft && handGoal.X < shoulder.X + 0.3f) handGoal.X = shoulder.X + 0.3f;
            else if (!isLeft && handGoal.X > shoulder.X - 0.3f) handGoal.X = shoulder.X - 0.3f;
        }
        Vector3 target = Vector3.Lerp(hand0, handGoal, weight);
        // Natural elbow pole: outward & downward so smoking arm and wall-lean arm both bend anatomically.
        Vector3 pole = shoulder + new Vector3(isLeft ? 2.4f : -2.4f, -3.2f, -0.6f);
        var (elbow1, hand1) = TurnHipRules.SolveTwoBoneLeg(shoulder, elbow0, hand0, target, pole);

        Vector3 u0 = elbow0 - shoulder, u1 = elbow1 - shoulder;
        Vector3 f0 = hand0 - elbow0, f1 = hand1 - elbow1;
        if (u0.LengthSquared() < 1e-4f || u1.LengthSquared() < 1e-4f || f0.LengthSquared() < 1e-4f || f1.LengthSquared() < 1e-4f)
            return;

        Quaternion dUp = FromTo(Vector3.Normalize(u0), Vector3.Normalize(u1));
        Quaternion dFo = FromTo(Vector3.Normalize(f0), Vector3.Normalize(f1));

        dst.Set[iUp] = true;
        dst.Rotation[iUp] = Quaternion.Normalize(dUp * baseRot[iUp]);
        dst.Position[iUp] = shoulder;

        dst.Set[iFo] = true;
        dst.Rotation[iFo] = Quaternion.Normalize(dFo * baseRot[iFo]);
        dst.Position[iFo] = elbow1;

        dst.Set[iHd] = true;
        dst.Rotation[iHd] = Quaternion.Normalize(dFo * baseRot[iHd]);
        dst.Position[iHd] = hand1;
    }

    static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.9999f) return Quaternion.Identity;
        if (dot < -0.9999f)
        {
            Vector3 ortho = MathF.Abs(from.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, ortho)), MathF.PI);
        }
        Vector3 c = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1f + dot));
    }

    static RigHandles HandlesOf(SkeletonRig rig) => s_handles.GetValue(rig, static r =>
    {
        var map = ReposePatch.GetBoneMap(r);
        int root = Array.IndexOf(r.Parent, -1);
        return new RigHandles
        {
            Root = root >= 0 ? root : map.GetValueOrDefault("Bip01", -1),
            Spine1 = map.GetValueOrDefault("Bip01 Spine1", -1),
            Spine2 = map.GetValueOrDefault("Bip01 Spine2", -1),
            Neck = map.GetValueOrDefault("Bip01 Neck", -1),
            Head = map.GetValueOrDefault("Bip01 Head", -1),
            LUpperArm = map.GetValueOrDefault("Bip01 L UpperArm", -1),
            LForearm = map.GetValueOrDefault("Bip01 L Forearm", -1),
            LHand = map.GetValueOrDefault("Bip01 L Hand", -1),
            RUpperArm = map.GetValueOrDefault("Bip01 R UpperArm", -1),
            RForearm = map.GetValueOrDefault("Bip01 R Forearm", -1),
            RHand = map.GetValueOrDefault("Bip01 R Hand", -1),
        };
    });
}
