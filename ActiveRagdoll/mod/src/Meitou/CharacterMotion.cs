// PZA's Active Ragdoll for Meitou: one reading of how fast each nearby character moves, for every procedural layer. Author: PZA.
// Licence: GPLv3 or later. The snapshot's positions step 30 times a second; the layers run on every drawn frame (see PZA's Motion TickMotion).
using System.Numerics;
using Meitou.Modding;
using Meitou.Simulation;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

/// <summary>Host thread only: filled once at the start of each frame step.</summary>
public static class CharacterMotion
{
    const float MaxDistance = 450f;
    const int PruneAbove = 512;
    static readonly Dictionary<long, TickMotion> s_motion = [];

    public static void Clear() => s_motion.Clear();

    public static void Update(ModFrame frame, Vector3 cameraPos)
    {
        long tick = frame.Snapshot.Tick;
        var chars = frame.Snapshot.Characters;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (!(Vector3.DistanceSquared(c.Position, cameraPos) <= MaxDistance * MaxDistance)) continue;
            Feed(HitBridge.DrawKeyOf(c.Id), tick, c.Position);
        }

        if (s_motion.Count > PruneAbove)
            foreach (long k in s_motion.Where(m => m.Value.Tick != tick).Select(m => m.Key).ToArray()) s_motion.Remove(k);
    }

    public static void Feed(long key, long tick, Vector3 position)
    {
        s_motion.TryGetValue(key, out var m);
        m.Update(tick, position);
        s_motion[key] = m;
    }

    /// <summary>The last tick's speed and acceleration of <paramref name="key"/>; standing still when it is not known.</summary>
    public static TickMotion Of(long key) => s_motion.TryGetValue(key, out var m) ? m : default;

    /// <summary>The yaw the body is drawn at on this frame: between the last two ticks, turning at the game's own rate.</summary>
    public static float DrawnYaw(ModFrame frame, int index)
    {
        var now = frame.Snapshot.Characters[index];
        float to = Yaw(now);
        var before = frame.PreviousSnapshot.Characters;
        if (index >= before.Count || before[index].Id != now.Id) return to;
        float from = Yaw(before[index]);
        return from + TurnHipRules.WrapAngle(to - from) * Math.Clamp(frame.Alpha, 0f, 1f);

        static float Yaw(CharacterSnapshot c) => float.IsNaN(c.DrawYaw) ? c.Yaw : c.DrawYaw;
    }
}
