// PZA's Active Ragdoll for Meitou: universal 4-corner terrain alignment for animals & large animals (Garru, Bulls, Bonedogs, Beak Things, Leviathans, Crabs, Skimmers, etc.).
// Author: PZA. Licence: GPLv3 or later.
// Auto-detects any non-humanoid animal skeleton, measures its real footprint scaled by live character Scale,
// casts 4 corner rays (FL/FR/BL/BR) on the host thread against StaticTiles, and aligns the animal's root bone(s)
// smoothly to terrain pitch, roll, and vertical contour inside IPoseModifier.ResolveBonePose.
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Characters;
using Meitou.Modding;
using PZA.ActiveRagdoll.Meitou.Core;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

public static class AnimalSlopeDriver
{
    public const int MaxTrackedAnimals = 24;
    public const float MaxDistanceFromCamera = 900f; // 90 m (large animals like Leviathans/Garru are visible far away)

    sealed class AnimalRigInfo
    {
        public bool IsAnimal;
        public int[] RootHandles = [];
        public float HalfLength;
        public float HalfWidth;
    }

    static readonly ConditionalWeakTable<SkeletonRig, AnimalRigInfo> s_rigInfo = new();

    // Reported by render threads when an animal skeleton is drawn: live scaled (halfLength, halfWidth) + exact rendered rotation.
    static readonly ConcurrentDictionary<long, (float HalfLen, float HalfWid)> s_footprints = new();
    static readonly ConcurrentDictionary<long, Quaternion> s_worldRots = new();

    /// <summary>Records the animal's exact rendered world rotation from Live.World / PoseModifierContext.World.</summary>
    public static void RegisterWorldRotation(long drawKeyMasked, in Matrix4x4 world)
    {
        if (Matrix4x4.Decompose(world, out _, out var rot, out _) && float.IsFinite(rot.W) && rot.LengthSquared() > 1e-6f)
            s_worldRots[drawKeyMasked] = Quaternion.Normalize(rot);
    }

    // Host thread state
    static readonly Dictionary<long, AnimalSlopeState> s_states = [];
    static readonly HashSet<long> s_seen = [];
    static readonly List<(long Key, Vector3 Pos, float Yaw, float HalfLen, float HalfWid, float DistSq)> s_candidates = [];

    // Immutable snapshot read lock-free by parallel pose workers.
    static Dictionary<long, AnimalSlopeOutput> s_published = [];

    public static bool AnyActive => Volatile.Read(ref s_published).Count > 0;

    public static bool IsActive(long drawKeyMasked) => Volatile.Read(ref s_published).ContainsKey(drawKeyMasked);

    public static void Clear()
    {
        s_states.Clear();
        s_seen.Clear();
        s_candidates.Clear();
        s_footprints.Clear();
        s_worldRots.Clear();
        Volatile.Write(ref s_published, []);
    }

    /// <summary>
    /// Called from PoseModifier / ReposePrefix to record any drawn character's real scaled skeleton footprint
    /// (the host thread filters strictly to animals via <c>c.Body is null</c>).
    /// </summary>
    public static bool RegisterFootprint(long drawKeyMasked, SkeletonRig? rig, float scale)
    {
        if (rig is null) return false;
        var info = InfoOf(rig);
        if (info.RootHandles.Length == 0) return false;
        float sc = float.IsFinite(scale) && scale > 0.1f ? Math.Clamp(scale, 0.2f, 5.0f) : 1f;
        s_footprints[drawKeyMasked] = (
            Math.Clamp(info.HalfLength * sc, 2.5f, 45f),
            Math.Clamp(info.HalfWidth * sc, 1.8f, 30f));
        return true;
    }

    /// <summary>Host thread (once a frame in ReposePatch.FrameStep): casts 4 corner rays per animal and publishes AnimalSlopeOutput.</summary>
    public static void UpdateFrame(ModFrame frame, float dt, ActiveRagdollWorld world, Vector3 cameraPos, bool enabled)
    {
        if (!enabled || world.Environment is null)
        {
            if (Volatile.Read(ref s_published).Count > 0) Volatile.Write(ref s_published, []);
            return;
        }

        s_candidates.Clear();
        float maxDistSq = MaxDistanceFromCamera * MaxDistanceFromCamera;
        var chars = frame.Snapshot.Characters;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (!c.Animal || c.Down || c.Ragdoll is not null) continue; // Meitou's authoritative animal flag (covers Bulls, Garru, Bonedogs, Leviathans, etc.)
            long key = HitBridge.DrawKeyOf(c.Id);
            (float halfLen, float halfWid) = s_footprints.TryGetValue(key, out var fp) ? fp : (6.0f, 3.5f);
            float dSq = Vector3.DistanceSquared(c.Position, cameraPos);
            if (dSq > maxDistSq) continue;
            s_candidates.Add((key, c.Position, c.Yaw, halfLen, halfWid, dSq));
        }

        if (s_candidates.Count > MaxTrackedAnimals)
        {
            s_candidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
            s_candidates.RemoveRange(MaxTrackedAnimals, s_candidates.Count - MaxTrackedAnimals);
        }

        s_seen.Clear();
        Dictionary<long, AnimalSlopeOutput>? next = null;
        for (int i = 0; i < s_candidates.Count; i++)
        {
            var (key, pos, yaw, halfL, halfW, _) = s_candidates[i];
            s_seen.Add(key);

            // Stream StaticTiles around the nearest animals (radius scaled to animal size so Leviathans get full coverage).
            if (i < 6) world.CoverPoint(pos, MathF.Max(18f, halfL + 10f));

            Quaternion rootRot = s_worldRots.TryGetValue(key, out var cachedRot)
                ? cachedRot
                : Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            Vector3 fwd = Vector3.Transform(Vector3.UnitZ, rootRot);
            Vector3 left = Vector3.Transform(Vector3.UnitX, rootRot);
            fwd.Y = 0f; left.Y = 0f;
            if (fwd.LengthSquared() > 1e-6f) fwd = Vector3.Normalize(fwd); else fwd = new Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
            if (left.LengthSquared() > 1e-6f) left = Vector3.Normalize(left); else left = new Vector3(MathF.Cos(yaw), 0f, -MathF.Sin(yaw));
            float fx = fwd.X * halfL, fz = fwd.Z * halfL;
            float lx = left.X * halfW, lz = left.Z * halfW;

            float probeUp = MathF.Max(10f, halfL * 0.9f);
            float probeRange = probeUp * 2.4f;
            float fromY = pos.Y + probeUp;

            bool flHit = world.TryGroundHeight(pos.X + fx + lx, pos.Z + fz + lz, fromY, probeRange, out float flY);
            bool frHit = world.TryGroundHeight(pos.X + fx - lx, pos.Z + fz - lz, fromY, probeRange, out float frY);
            bool blHit = world.TryGroundHeight(pos.X - fx + lx, pos.Z - fz + lz, fromY, probeRange, out float blY);
            bool brHit = world.TryGroundHeight(pos.X - fx - lx, pos.Z - fz - lz, fromY, probeRange, out float brY);

            s_states.TryGetValue(key, out var st);
            var output = AnimalSlopeRules.Step(ref st, pos.Y, halfL, halfW, flHit, flY, frHit, frY, blHit, blY, brHit, brY, dt);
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
                foreach (long k in drop) { s_states.Remove(k); s_footprints.TryRemove(k, out _); }
        }

        Volatile.Write(ref s_published, next ?? []);
    }

    public static bool TryApplyPose(long key, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination)
    {
        if (!Volatile.Read(ref s_published).TryGetValue(key, out var slope) || !slope.Active)
            return false;
        return ApplyOutput(slope, skelRig, shape, layers, headPitch, destination);
    }

    /// <summary>Applies <see cref="AnimalSlopeOutput"/> to the animal's root bone(s) (callable directly by offline tests).</summary>
    public static bool ApplyOutput(AnimalSlopeOutput slope, SkeletonRig skelRig, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        float headPitch, BonePose destination)
    {
        if (!slope.Active || destination.Set.Length != skelRig.BoneCount) return false;
        var info = InfoOf(skelRig);
        if (info.RootHandles.Length == 0) return false;

        var scratch = skelRig.Rent();
        try
        {
            scratch.PoseDerived(shape, layers, overrides: null, pitch: (headPitch * 0.4f, headPitch * 0.6f));
            Array.Clear(destination.Set, 0, destination.Set.Length);

            Quaternion qAlign = AnimalSlopeRules.AlignmentRotation(slope.PitchRad, slope.RollRad);
            Vector3 yOff = new(0f, slope.RootOffsetY, 0f);

            // BonePose stores model-space derived rotations (not local rotations), so rotate EVERY bone in the animal's
            // skeleton by qAlign; Meitou's PoseDerived then chains child positions around the pitched/rolled root.
            for (int h = 0; h < skelRig.BoneCount; h++)
            {
                Quaternion baseRot = scratch.DerivedRotation[h];
                if (!float.IsFinite(baseRot.W)) continue;
                destination.Set[h] = true;
                destination.Rotation[h] = Quaternion.Normalize(qAlign * baseRot);
            }
            for (int i = 0; i < info.RootHandles.Length; i++)
            {
                int h = info.RootHandles[i];
                if (h < 0 || h >= destination.Set.Length) continue;
                destination.Position[h] = scratch.DerivedPosition[h] + yOff;
            }

            destination.Weight = 1f;
            return true;
        }
        finally
        {
            skelRig.Return(scratch);
        }
    }

    static AnimalRigInfo InfoOf(SkeletonRig rig) => s_rigInfo.GetValue(rig, static r =>
    {
        var roots = new List<int>(2);
        for (int h = 0; h < r.BoneCount; h++)
            if (r.Parent[h] < 0)
                roots.Add(h);
        if (roots.Count == 0)
            return new AnimalRigInfo { IsAnimal = false };

        // Measure rest-pose bone XZ footprint (front/back & left/right span).
        float minX = 0f, maxX = 0f, minZ = 0f, maxZ = 0f;
        var sc = r.Rent();
        try
        {
            sc.PoseDerived(null, ReadOnlySpan<ActiveLayer>.Empty, overrides: null, pitch: (0f, 0f));
            for (int h = 0; h < r.BoneCount; h++)
            {
                var p = sc.DerivedPosition[h];
                if (!float.IsFinite(p.X + p.Y + p.Z)) continue;
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
            }
        }
        finally { r.Return(sc); }

        float halfL = Math.Clamp((maxZ - minZ) * 0.35f, 3.0f, 38f);
        float halfW = Math.Clamp((maxX - minX) * 0.35f, 2.0f, 24f);
        return new AnimalRigInfo
        {
            IsAnimal = true,
            RootHandles = [.. roots],
            HalfLength = halfL,
            HalfWidth = halfW,
        };
    });
}
