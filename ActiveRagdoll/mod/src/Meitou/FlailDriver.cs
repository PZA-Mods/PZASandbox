// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.18.0: who flails or wobbles now (ActiveRagdollApi.Flail / Wobble). Requests queue from any thread, the frame steps them on the host's
// thread and publishes a table the pose workers read. Drawn on top of whatever pose the character has (Meitou 0.49 and newer: FlailBridge.cs).
using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Simulation;
using PZA.ActiveRagdoll.Meitou.Core;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

public static class FlailDriver
{
    enum Kind { Flail, Push, Balance }
    readonly record struct Ask(long Key, Vector3 Way, float Strength, int Hands, Kind Kind);

    /// <summary>More than this many at once, or waiting, are turned away.</summary>
    public const int Most = 64, MostWaiting = 512;

    static readonly ConcurrentQueue<Ask> s_asks = new();
    static readonly Dictionary<long, FlailMotion> s_motions = [];
    static readonly List<long> s_over = [];
    static volatile IReadOnlyDictionary<long, FlailPose> s_shown = new Dictionary<long, FlailPose>();
    static long s_flails, s_wobbles, s_drawn;

    /// <summary>Whether this Meitou lets a mod turn single bones of the drawn pose.</summary>
    public static bool Available { get; set; }
    public static bool Any => s_shown.Count > 0;
    public static bool TryGet(long key, out FlailPose pose) => s_shown.TryGetValue(key, out pose);
    public static void NoteDrawn() => Interlocked.Increment(ref s_drawn);
    /// <summary>For the status text: characters now, flails begun, wobbles, poses drawn.</summary>
    public static string Counts => $"{s_shown.Count}/{Interlocked.Read(ref s_flails)}/{Interlocked.Read(ref s_wobbles)}/{Interlocked.Read(ref s_drawn)}";

    public static bool AskFor(CharacterId id, Vector3 way, float strength, int hands, bool push)
    {
        if (!Available || !float.IsFinite(way.X + way.Y + way.Z + strength) || strength <= 0f || (hands & 3) == 0 || s_asks.Count >= MostWaiting) return false;
        s_asks.Enqueue(new Ask(HitBridge.DrawKeyOf(id), way, MathF.Min(strength, 1f), hands, push ? Kind.Push : Kind.Flail));
        return true;
    }

    /// <summary>A balance error somebody measured, in parts of what the feet hold. An error of nothing counts too: it ends the one before.</summary>
    public static bool Tell(CharacterId id, Vector3 error, int hands)
    {
        if (!Available || !float.IsFinite(error.X + error.Y + error.Z) || (hands & 3) == 0 || s_asks.Count >= MostWaiting) return false;
        s_asks.Enqueue(new Ask(HitBridge.DrawKeyOf(id), error, 1f, hands, Kind.Balance));
        return true;
    }

    /// <summary>One frame of game time; <paramref name="dt"/> 0 while paused: everything holds still. <paramref name="busy"/>:
    /// a reaction of our own has the body (a stagger circles the arms itself, so does a fall): the flail makes way for it.</summary>
    public static void Step(float dt, Func<long, bool>? busy = null)
    {
        while (s_asks.TryDequeue(out var a))
        {
            if (busy?.Invoke(a.Key) == true) continue;
            if (!s_motions.TryGetValue(a.Key, out var m))
            {
                if (s_motions.Count >= Most || a.Kind == Kind.Balance && BalanceRules.Effort(a.Way.Length()) <= 0f) continue;      // in balance: nothing to show
                s_motions[a.Key] = m = new FlailMotion(a.Key >> 32);
                if (a.Kind != Kind.Push) Interlocked.Increment(ref s_flails);
            }
            if (a.Kind == Kind.Balance) m.Balance(a.Way, a.Hands);
            else if (a.Kind == Kind.Push) { Interlocked.Increment(ref s_wobbles); m.Wobble(a.Way, a.Strength); }
            else m.Flail(a.Way, a.Strength, a.Hands);
        }
        if (s_motions.Count == 0) { if (s_shown.Count > 0) s_shown = new Dictionary<long, FlailPose>(); return; }
        if (dt <= 0f) return;
        var shown = new Dictionary<long, FlailPose>(s_motions.Count);
        foreach (var (id, m) in s_motions)
        {
            if (busy?.Invoke(id) == true) m.Rest();
            var pose = m.Step(dt);
            if (m.Over) s_over.Add(id);
            else if (pose.Shows) shown[id] = pose;
        }
        foreach (var id in s_over) s_motions.Remove(id);
        s_over.Clear();
        s_shown = shown;
    }

    public static void Clear()
    {
        s_asks.Clear(); s_motions.Clear();
        s_shown = new Dictionary<long, FlailPose>();
    }
}
