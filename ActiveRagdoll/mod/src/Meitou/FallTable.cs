// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.15.0: falls other mods hand over (ActiveRagdollApi.Fall): the pose the body had on screen, and who may end the fall.
using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Simulation;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

/// <summary>A body as it was drawn (model space, by bone handle), read back from the final palette, whichever mod posed it. Never changed once made.</summary>
public sealed class DrawnPose(SkeletonRig rig, Quaternion[] rot, Vector3[] pos, Matrix4x4 world, long frame, RigPoseSnapshot? from = null, Vector3? place = null)
{
    public readonly SkeletonRig Rig = rig;
    public readonly Quaternion[] Rot = rot;
    public readonly Vector3[] Pos = pos;
    public readonly Matrix4x4 World = world;
    public readonly long Frame = frame;
    /// <summary>The rig's pose this picture was drawn from (null: another mod drew it).</summary>
    readonly RigPoseSnapshot? _from = from;
    /// <summary>The place this pose is measured from when the body falls by itself (null: it goes with its character).</summary>
    public readonly Vector3? Place = place;

    static readonly ConcurrentDictionary<long, DrawnPose> s_last = new();
    /// <summary>A pose older than this many frames is not "on screen now" (the body was off screen).</summary>
    const int FreshFrames = 8;

    public static void Note(long key, SkeletonRig rig, in Matrix4x4 world, ReadOnlySpan<Matrix4x4> palette, long frame, RigPoseSnapshot? from = null)
    {
        int n = rig.BoneCount;
        var rot = new Quaternion[n]; var pos = new Vector3[n];
        for (int b = 0; b < n; b++) if (!Read(rig, palette, rot, pos, b)) return;
        s_last[key] = new DrawnPose(rig, rot, pos, world, frame, from);
    }

    static bool Read(SkeletonRig rig, ReadOnlySpan<Matrix4x4> palette, Quaternion[] rot, Vector3[] pos, int b)
    {
        if (b < palette.Length)
        {
            pos[b] = Vector3.Transform(rig.BindPosition[b], palette[b]);
            rot[b] = FootHoldDriver.RotationOf(palette[b], rig.BindRotationInverse[b]);
        }
        else   // a bone no mesh hangs on is not in the palette: it sits on its parent as at rest
        {
            int p = rig.Parent[b];
            var (restRot, restPos) = ReposePatch.RestOf(rig);
            if (p < 0) { rot[b] = restRot[b]; pos[b] = restPos[b]; }
            else
            {
                if (!Read(rig, palette, rot, pos, p)) return false;
                var turn = Quaternion.Normalize(rot[p] * Quaternion.Conjugate(restRot[p]));
                rot[b] = Quaternion.Normalize(turn * restRot[b]); pos[b] = pos[p] + Vector3.Transform(restPos[b] - restPos[p], turn);
            }
        }
        return float.IsFinite(pos[b].X + pos[b].Y + pos[b].Z + rot[b].X + rot[b].Y + rot[b].Z + rot[b].W);
    }

    /// <summary>
    /// 0.22.2 (issue 3): this pose moved on by what the rig has done since. The game's tick runs beside the drawing, so a knock-out in it may come
    /// before the picture now being drawn is noted, and went on from the one before: up to 43 cm back. The rig's pose for that picture is
    /// published before the tick starts. What was laid over the rig's pose (feet on the ground, the part-drawn blend) stays.
    /// </summary>
    public DrawnPose CarriedTo(RigPoseSnapshot? now)
    {
        int n = Rig.BoneCount;
        if (now is null || _from is null || now.Set.Length != n || _from.Set.Length != n) return this;
        var turn = World; turn.Translation = default;
        if (!Matrix4x4.Invert(turn, out var back)) return this;
        float w = Math.Clamp(now.Weight, 0f, 1f);
        var rot = new Quaternion[n]; var pos = new Vector3[n]; var done = new bool[n];

        int root = now.RootBone;
        bool rooted = root >= 0 && root < n && now.Set[root] && _from.Set[root];
        // What lay between the rig's root and the drawn one: the ground's hold, and the character's lag behind a body that falls by itself.
        Vector3 laid = rooted ? Pos[root] - _from.Position[root] : default;
        if (rooted && _from.FallsFrom is { } was && Vector3.TransformNormal(was - World.Translation, back) is var lag && lag.LengthSquared() < 30f * 30f) laid -= lag;
        for (int b = 0; b < n; b++) if (!Carry(b)) return this;
        return new DrawnPose(Rig, rot, pos, World, Frame, _from, rooted ? now.FallsFrom : null);

        bool Carry(int b)
        {
            if (done[b]) return true;
            int p = Rig.Parent[b];
            if (p >= 0 && !Carry(p)) return false;
            var parentTurn = p < 0 ? Quaternion.Identity : Quaternion.Normalize(rot[p] * Quaternion.Conjugate(Rot[p]));
            rot[b] = !now.Set[b] ? Quaternion.Normalize(parentTurn * Rot[b])
                : !_from.Set[b] ? Quaternion.Normalize(Quaternion.Slerp(Quaternion.Normalize(parentTurn * Rot[b]), now.Rotation[b], w))
                : Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, Quaternion.Normalize(now.Rotation[b] * Quaternion.Conjugate(_from.Rotation[b])), w) * Rot[b]);
            pos[b] = b == root && rooted ? now.Position[b] + laid : p < 0 ? Pos[b] : pos[p] + Vector3.Transform(Pos[b] - Pos[p], parentTurn);
            return done[b] = float.IsFinite(pos[b].X + pos[b].Y + pos[b].Z + rot[b].X + rot[b].Y + rot[b].Z + rot[b].W);
        }
    }

    public static DrawnPose? Of(long key, long frame) => s_last.TryGetValue(key, out var p) && frame - p.Frame <= FreshFrames ? p : null;
    public static void Forget(long key) => s_last.TryRemove(key, out _);
    public static void Clear() => s_last.Clear();
    public static void Prune(Func<long, bool> keep) { foreach (var k in s_last.Keys) if (!keep(k)) s_last.TryRemove(k, out _); }

    /// <summary>This pose for Meitou to draw again. It turns the neck and head by the look pitch after an override, so that comes off first.</summary>
    public BonePose ToBonePose(SkeletonRig rig, int neck, int head, float pitch)
    {
        var bp = new BonePose(Rot.Length) { Weight = 1f };
        for (int b = 0; b < Rot.Length; b++)
        {
            float turn = b == neck ? pitch * 0.4f : b == head ? pitch : 0f;
            bp.Set[b] = true; bp.Position[b] = Pos[b];
            bp.Rotation[b] = turn == 0f ? Rot[b] : Quaternion.Normalize(Quaternion.CreateFromAxisAngle(rig.SideAxis, -turn) * Rot[b]);
        }
        return bp;
    }
}

/// <summary>The falls under way, safe from any thread: asked for, then shown by a rig, then over.</summary>
public sealed class FallTable
{
    /// <param name="ShownAt">When a rig took it over (-1: still waiting for one).</param>
    public sealed record Entry(long Serial, CharacterId Id, string? Owner, DrawnPose? From, Vector3 Velocity, double At, double ShownAt)
    {
        public bool Shown => ShownAt >= 0;
    }

    /// <summary>A fall no rig could show within this long is dropped; the small bones let go of the drawn pose over <see cref="EaseSeconds"/>.</summary>
    public const double WaitSeconds = 1.0, EaseSeconds = 0.35;
    public const int MaxFalls = 256;

    readonly ConcurrentDictionary<long, Entry> _falls = new();
    long _serial;
    public int Count => _falls.Count;

    public long Begin(long key, CharacterId id, string? owner, DrawnPose? from, Vector3 velocity, double now)
    {
        long s = Interlocked.Increment(ref _serial);
        _falls[key] = new Entry(s, id, owner, from, velocity, now, -1);
        return s;
    }

    public Entry? Of(long key) => _falls.TryGetValue(key, out var e) ? e : null;
    /// <summary>Asked for, not on screen yet: the last drawn pose is held meanwhile.</summary>
    public bool IsWaiting(long key) => !_falls.IsEmpty && _falls.TryGetValue(key, out var e) && !e.Shown;
    public void MarkShown(long key, long serial, double now) { if (_falls.TryGetValue(key, out var e) && e.Serial == serial) _falls.TryUpdate(key, e with { ShownAt = now }, e); }
    public void End(long key) => _falls.TryRemove(key, out _);
    /// <summary>Ends this fall only (not one asked for since).</summary>
    public void End(long key, Entry e) => _falls.TryRemove(new KeyValuePair<long, Entry>(key, e));
    /// <summary>Gives a falling body back: its owner may, or anyone when nobody held it before the fall.</summary>
    public void EndBy(long key, string owner) { if (_falls.TryGetValue(key, out var e) && (e.Owner is null || e.Owner == owner)) End(key, e); }
    public KeyValuePair<long, Entry>[] ToArray() => _falls.IsEmpty ? [] : _falls.ToArray();
    /// <summary>How much of the drawn pose the small bones still keep, 1 to 0.</summary>
    public static float Keep(Entry e, double now) { float x = 1f - (float)Math.Clamp((now - e.ShownAt) / EaseSeconds, 0, 1); return x * x * (3f - 2f * x); }
    public void Clear() => _falls.Clear();

    /// <summary>Forgets falls whose rig is no longer in the air, and ones that waited too long for a rig.</summary>
    public void Prune(double now, Func<long, bool> airborne)
    {
        foreach (var (k, e) in _falls)
            if (e.Shown ? !airborne(k) : now - e.At > WaitSeconds) _falls.TryRemove(new KeyValuePair<long, Entry>(k, e));
    }
}
