// PZA's Active Ragdoll for Meitou: keeps the feet on the ground when a hit reaction takes the hips.
// Author: PZA. Licence: GPLv3 or later.
// Meitou's Full-body IK (and our own FootIkDriver) lets go of a character at once when a mod poses its root, and up to Meitou 0.47 when a mod
// poses any spine bone. Its hip drop and foot heights then vanished in one frame: the body hopped (3.6 cm on the flat, 18.7 cm on stairs).
// ModifyPalette shows us the body after that IK, so each free frame notes where the hips and feet ended up; a reaction then keeps those offsets
// itself and holds the standing foot while the hips move. 0.13.3: it also fades the reaction in and out itself, between the grounded body and the
// reaction, and hands Meitou a full-strength pose. Left to BonePose.Weight, the fade went by way of the ungrounded animation, and Meitou's IK
// started again from zero afterwards (3 to 17 cm of hop); after a full-strength pose its state is new and it takes the ground heights at once. All of it runs on Meitou's pose workers; a character is posed by one at a time.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Characters;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

public static class FootHoldDriver
{
    /// <summary>Seconds in which the held offsets fade once a reaction becomes a fall, landing or kneel (those write the whole body).</summary>
    public const float FallFadeSeconds = 0.25f;
    /// <summary>The held offsets belong to the ground they were taken on: they fade as the character moves this far from it (units, 10 = 1 m).</summary>
    public const float MoveFadeFrom = 0.5f, MoveFadeTo = 4f;
    const float MaxRootOffset = 4f, MaxFootOffset = 6f;

    sealed class Handles { public int Root, Pelvis, LThigh, LCalf, LFoot, RThigh, RCalf, RFoot, Neck, Head; public bool Ok; }

    sealed class State
    {
        public bool Free, Noted, Held;                 // Free: no reaction this frame, so the palette shows the grounded body
        public Vector3 Root, LFoot, RFoot, Place;      // the grounded body (model space) and where it stood (world)
        public Quaternion LFootRot = Quaternion.Identity, RFootRot = Quaternion.Identity;
        public Vector3 RootOff, LOff, ROff;            // held: grounded minus animated
        public Quaternion LTilt = Quaternion.Identity, RTilt = Quaternion.Identity;
        public long FallFrom, Seen;
    }

    static readonly ConditionalWeakTable<SkeletonRig, Handles> s_handles = new();
    static readonly ConcurrentDictionary<long, State> s_states = new();
    static long s_holds;
    public static long Holds => Interlocked.Read(ref s_holds);

    // The animated pose of the character this worker is on (stashed by ReposePrefix, used by ResolveBonePose right after it on the same thread).
    [ThreadStatic] static Vector3[]? t_pos;
    [ThreadStatic] static Quaternion[]? t_rot;
    [ThreadStatic] static long t_key;
    [ThreadStatic] static float t_pitch;

    static bool? s_onlyRoot;
    /// <summary>True on a Meitou whose IK keeps running under a pose of the upper body alone (CharacterIk.IsBodyRagdolled).</summary>
    public static bool IkStaysUnderUpperBody => s_onlyRoot ??=
        HarmonyLib.AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterIk") is { } t && HarmonyLib.AccessTools.Method(t, "IsBodyRagdolled") is not null;

    public static void Clear() => s_states.Clear();

    public static void Prune()
    {
        long old = Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency;
        foreach (var (k, s) in s_states) if (s.Seen < old) s_states.TryRemove(k, out _);
    }

    public static void StashAnimated(long key, Vector3[] pos, Quaternion[] rot, int count, float headPitch = 0f)
    {
        t_pitch = headPitch;
        if (t_pos is null || t_pos.Length < count) { t_pos = new Vector3[count]; t_rot = new Quaternion[count]; }
        Array.Copy(pos, t_pos, count); Array.Copy(rot, t_rot!, count); t_key = key;
    }

    /// <summary>The look pitch of the character this worker is on (0: not sampled).</summary>
    public static float PitchOf(long key) => t_key == key ? t_pitch : 0f;

    /// <summary>
    /// 0.15.0: a fall starts from the pose another mod drew. The rig poses the big bones; the others (fingers, collar bones, toes) let go of that
    /// pose over a moment: each keeps <paramref name="keep"/> (1..0) of the angle it had to its parent.
    /// </summary>
    public static void EaseLoose(long key, SkeletonRig rig, BonePose dst, DrawnPose from, float keep)
    {
        if (keep <= 0f || t_key != key || t_rot is null || t_rot.Length < rig.BoneCount || from.Rot.Length != rig.BoneCount || dst.Set.Length != rig.BoneCount) return;
        for (int b = 0; b < rig.BoneCount; b++) Ease(rig, dst, t_rot, from, keep, b);
    }

    static Quaternion Ease(SkeletonRig rig, BonePose dst, Quaternion[] anim, DrawnPose from, float keep, int b)
    {
        if (dst.Set[b]) return dst.Rotation[b];
        int p = rig.Parent[b];
        if (p < 0) return anim[b];
        var parent = Ease(rig, dst, anim, from, keep, p);
        var own = parent * Quaternion.Conjugate(anim[p]) * anim[b];
        var held = parent * Quaternion.Conjugate(from.Rot[p]) * from.Rot[b];
        dst.Set[b] = true;
        return dst.Rotation[b] = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Normalize(own), Quaternion.Normalize(held), keep));
    }

    /// <summary>ResolveBonePose, every character: says whether this frame's palette will show the grounded body.</summary>
    public static void MarkFrame(long key, bool free, bool meitouPosed)
    {
        if (!s_states.TryGetValue(key, out var s)) { if (!free) return; s = s_states.GetOrAdd(key, static _ => new State()); }
        s.Free = free; s.Seen = Stopwatch.GetTimestamp();
        if (meitouPosed) { s.Noted = false; s.Held = false; }
    }

    /// <summary>ModifyPalette: notes the grounded hips and feet of a character no reaction holds.</summary>
    public static void Note(long key, SkeletonRig rig, in Matrix4x4 world, ReadOnlySpan<Matrix4x4> palette)
    {
        if (!s_states.TryGetValue(key, out var s) || !s.Free) return;
        var h = HandlesOf(rig);
        if (!h.Ok || Math.Max(h.Root, Math.Max(h.LFoot, h.RFoot)) >= palette.Length) { s.Noted = false; return; }
        s.Root = Vector3.Transform(rig.BindPosition[h.Root], palette[h.Root]);
        s.LFoot = Vector3.Transform(rig.BindPosition[h.LFoot], palette[h.LFoot]);
        s.RFoot = Vector3.Transform(rig.BindPosition[h.RFoot], palette[h.RFoot]);
        s.LFootRot = RotationOf(palette[h.LFoot], rig.BindRotationInverse[h.LFoot]);
        s.RFootRot = RotationOf(palette[h.RFoot], rig.BindRotationInverse[h.RFoot]);
        s.Place = world.Translation;
        s.Noted = Finite(s.Root) && Finite(s.LFoot) && Finite(s.RFoot);
        s.Held = false; s.FallFrom = 0;
    }

    /// <summary>ResolveBonePose with a reaction's pose: puts the noted offsets under it. Returns true when Meitou's IK still runs under the pose.</summary>
    public static bool Apply(long key, SkeletonRig rig, in Matrix4x4 world, BonePose dst, bool legsAnimated, float getUp = 0f)
    {
        if (t_key != key || t_pos is null || t_rot is null || t_pos.Length < rig.BoneCount) return false;
        var h = HandlesOf(rig);
        if (!h.Ok || dst.Set.Length != rig.BoneCount) return false;
        if (legsAnimated && !dst.Set[h.Root] && !dst.Set[h.Pelvis] && IkStaysUnderUpperBody) return true;

        s_states.TryGetValue(key, out var s);
        float k = 0f;
        if (s is { Noted: true })
        {
            if (!s.Held)
            {
                s.Held = true; s.FallFrom = 0;
                s.RootOff = Cap(s.Root - t_pos[h.Root], MaxRootOffset) * new Vector3(1f, 1f, 0f);
                s.LOff = new Vector3(0f, Math.Clamp(s.LFoot.Y - t_pos[h.LFoot].Y, -MaxFootOffset, MaxFootOffset), 0f);
                s.ROff = new Vector3(0f, Math.Clamp(s.RFoot.Y - t_pos[h.RFoot].Y, -MaxFootOffset, MaxFootOffset), 0f);
                s.LTilt = Quaternion.Normalize(s.LFootRot * Quaternion.Conjugate(t_rot[h.LFoot]));
                s.RTilt = Quaternion.Normalize(s.RFootRot * Quaternion.Conjugate(t_rot[h.RFoot]));
                Interlocked.Increment(ref s_holds);
            }
            Vector3 moved = world.Translation - s.Place; moved.Y = 0f;
            k = 1f - Smooth((moved.Length() - MoveFadeFrom) / (MoveFadeTo - MoveFadeFrom));
            if (legsAnimated) s.FallFrom = 0;
            else
            {
                if (s.FallFrom == 0) s.FallFrom = Stopwatch.GetTimestamp();
                // the last part of a get-up brings the ground back in, so it ends on the grounded body Meitou's IK goes on from
                k *= MathF.Max(1f - Smooth((float)Stopwatch.GetElapsedTime(s.FallFrom).TotalSeconds / FallFadeSeconds), Core.ActiveRagdollRig.GroundBack(getUp));
            }
        }
        if (k <= 1e-3f && !legsAnimated) return false;
        if (k > 1e-3f) TakeFade(rig, h, dst, t_pos, t_rot, t_pitch, k);
        Compose(rig, h, dst, t_pos, t_rot, legsAnimated, s is null ? default : s.RootOff * k, s is null ? default : s.LOff * k, s is null ? default : s.ROff * k,
            s is null ? Quaternion.Identity : Quaternion.Slerp(Quaternion.Identity, s.LTilt, k), s is null ? Quaternion.Identity : Quaternion.Slerp(Quaternion.Identity, s.RTilt, k));
        return false;
    }

    /// <summary>
    /// Does (part of) the pose's fade here, toward the animation the held offsets are then put under, and raises the weight Meitou sees to match:
    /// all of it where the character still stands on the noted ground (<paramref name="k"/> 1), none of it once it has walked off.
    /// </summary>
    static void TakeFade(SkeletonRig rig, Handles h, BonePose dst, Vector3[] pos, Quaternion[] rot, float pitch, float k)
    {
        float w = Math.Clamp(dst.Weight, 0f, 1f);
        if (w >= 1f) return;
        float seen = w + (1f - w) * k, own = w / seen;
        for (int b = 0; b < dst.Set.Length; b++)
        {
            if (!dst.Set[b]) continue;
            // Meitou turns the neck and head by the look pitch after an override, so the animated side goes in without its own.
            float turn = b == h.Neck ? pitch * 0.4f : b == h.Head ? pitch * 0.6f : 0f;
            var anim = turn == 0f ? rot[b] : Quaternion.Normalize(Quaternion.CreateFromAxisAngle(rig.SideAxis, -turn) * rot[b]);
            dst.Rotation[b] = Quaternion.Normalize(Quaternion.Lerp(anim, dst.Rotation[b], own));   // Lerp takes the shorter arc
        }
        if (dst.Set[h.Root]) dst.Position[h.Root] = Vector3.Lerp(pos[h.Root], dst.Position[h.Root], own);
        dst.Weight = seen;
    }

    /// <summary>For the offline check.</summary>
    public static void ComposeForTest(SkeletonRig rig, BonePose dst, Vector3[] pos, Quaternion[] rot, bool legsAnimated, Vector3 rootOff, Vector3 lOff, Vector3 rOff) =>
        Compose(rig, HandlesOf(rig), dst, pos, rot, legsAnimated, rootOff, lOff, rOff, Quaternion.Identity, Quaternion.Identity);

    static void Compose(SkeletonRig rig, Handles h, BonePose dst, Vector3[] pos, Quaternion[] rot, bool legsAnimated,
        Vector3 rootOff, Vector3 lOff, Vector3 rOff, Quaternion lTilt, Quaternion rTilt)
    {
        if (!dst.Set[h.Root])
        {
            if (rootOff.LengthSquared() < 1e-6f && lOff.LengthSquared() < 1e-6f && rOff.LengthSquared() < 1e-6f) return;
            dst.Set[h.Root] = true; dst.Rotation[h.Root] = rot[h.Root]; dst.Position[h.Root] = pos[h.Root];
        }
        dst.Position[h.Root] += rootOff;
        Leg(rig, dst, pos, rot, h.LThigh, h.LCalf, h.LFoot, legsAnimated, rootOff, lOff, lTilt);
        Leg(rig, dst, pos, rot, h.RThigh, h.RCalf, h.RFoot, legsAnimated, rootOff, rOff, rTilt);
    }

    static void Leg(SkeletonRig rig, BonePose dst, Vector3[] pos, Quaternion[] rot, int thigh, int calf, int foot, bool legsAnimated,
        Vector3 rootOff, Vector3 off, Quaternion tilt)
    {
        bool own = dst.Set[thigh];   // the reaction poses this leg (a step, a struck leg, a fall)
        var (hip, qThigh) = Derived(rig, dst, pos, rot, thigh);
        var (knee, qCalf) = Derived(rig, dst, pos, rot, calf);
        var (ankle, qFoot) = Derived(rig, dst, pos, rot, foot);
        // A leg the reaction poses keeps its own movement; the other one keeps standing where it stood, however the hips move.
        Vector3 goal = own || !legsAnimated ? ankle - rootOff + off : pos[foot] + off;
        if (!Finite(goal) || !Finite(hip) || !Finite(knee) || !Finite(ankle)) return;
        if (Vector3.DistanceSquared(goal, ankle) > 1e-6f)
        {
            var (knee1, ankle1) = TurnHipRules.SolveTwoBoneLeg(hip, knee, ankle, goal, knee + new Vector3(0f, 0f, 3.5f));
            if (Finite(knee1) && Finite(ankle1))
            {
                qThigh = Quaternion.Normalize(FromTo(knee - hip, knee1 - hip) * qThigh);
                qCalf = Quaternion.Normalize(FromTo(ankle - knee, ankle1 - knee1) * qCalf);
            }
        }
        dst.Set[thigh] = dst.Set[calf] = dst.Set[foot] = true;
        dst.Rotation[thigh] = qThigh; dst.Rotation[calf] = qCalf;
        dst.Rotation[foot] = Quaternion.Normalize(tilt * qFoot);
    }

    /// <summary>A bone as Meitou will derive it under the pose: posed rotations are absolute, the other bones follow their parent.</summary>
    static (Vector3 Pos, Quaternion Rot) Derived(SkeletonRig rig, BonePose dst, Vector3[] pos, Quaternion[] rot, int bone)
    {
        int parent = rig.Parent[bone];
        Vector3 p; Quaternion q;
        if (parent < 0) { p = dst.Set[bone] ? dst.Position[bone] : pos[bone]; q = rot[bone]; }
        else
        {
            var (pp, pq) = Derived(rig, dst, pos, rot, parent);
            var turn = pq * Quaternion.Conjugate(rot[parent]);
            p = pp + Vector3.Transform(pos[bone] - pos[parent], turn);
            q = Quaternion.Normalize(turn * rot[bone]);
        }
        return (p, dst.Set[bone] ? dst.Rotation[bone] : q);
    }

    internal static Quaternion RotationOf(Matrix4x4 m, Quaternion bindInverse)
    {
        Vector3 x = new(m.M11, m.M12, m.M13), y = new(m.M21, m.M22, m.M23), z = new(m.M31, m.M32, m.M33);
        float lx = x.Length(), ly = y.Length(), lz = z.Length();
        if (!(lx > 1e-5f && ly > 1e-5f && lz > 1e-5f)) return Quaternion.Identity;
        x /= lx; y /= ly; z /= lz;
        var q = Quaternion.CreateFromRotationMatrix(new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1));
        return Quaternion.Normalize(q * Quaternion.Conjugate(bindInverse));
    }

    static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-5f || lb < 1e-5f) return Quaternion.Identity;
        a /= la; b /= lb;
        float d = Vector3.Dot(a, b);
        if (d < -0.9999f) return Quaternion.Identity;
        var c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1f + d));
    }

    static float Smooth(float x) { x = Math.Clamp(x, 0f, 1f); return x * x * (3f - 2f * x); }
    static Vector3 Cap(Vector3 v, float max) { float l = v.Length(); return l > max ? v * (max / l) : v; }
    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    static Handles HandlesOf(SkeletonRig rig) => s_handles.GetValue(rig, static r =>
    {
        var map = ReposePatch.GetBoneMap(r);
        int F(string n) => map.TryGetValue(n, out int i) ? i : -1;
        var h = new Handles { Root = F("Bip01"), Pelvis = F("Bip01 Pelvis"), LThigh = F("Bip01 L Thigh"), LCalf = F("Bip01 L Calf"), LFoot = F("Bip01 L Foot"),
            RThigh = F("Bip01 R Thigh"), RCalf = F("Bip01 R Calf"), RFoot = F("Bip01 R Foot"), Neck = F("Bip01 Neck"), Head = F("Bip01 Head") };
        h.Ok = h.Root >= 0 && h.Pelvis >= 0 && h.LThigh >= 0 && h.LCalf >= 0 && h.LFoot >= 0 && h.RThigh >= 0 && h.RCalf >= 0 && h.RFoot >= 0 && r.Parent[h.Root] < 0;
        return h;
    });
}
