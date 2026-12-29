// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.11.0: finds the blows on their way, for the flinch. A read-only tick system lists every swing near the camera with the tick it lands on
// (the technique's own strike point); the frame step hands them to the rigs. Nothing in the simulation is changed. A joined multiplayer game
// has no world of its own, so no tick runs there and nobody flinches; the hit reactions work as before.

using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace PZA.ActiveRagdoll.Meitou;

/// <summary>A blow on its way.</summary>
public readonly record struct IncomingBlow(CharacterId Victim, Vector3 AttackerPosition, double ImpactTick, float TickSeconds, bool Low, long Seed);

public sealed class SwingWatch(CombatSystem? combat) : ITickSystem
{
    const float MaxDistance = 450f;
    static IncomingBlow[] s_blows = [];
    static long s_exceptions;
    readonly List<IncomingBlow> _found = [];

    /// <summary>The last tick's blows (replaced as one array, any thread may read it).</summary>
    public static IncomingBlow[] Blows => Volatile.Read(ref s_blows);
    public static long Exceptions => Interlocked.Read(ref s_exceptions);
    public static void Clear() { Volatile.Write(ref s_blows, []); Volatile.Write(ref s_busy, s_none); Volatile.Write(ref s_reacting, s_none); }

    static readonly HashSet<long> s_none = [];
    static HashSet<long> s_busy = s_none, s_reacting = s_none;
    /// <summary>Those of <see cref="Busy"/> whose move is an answer to a blow (a block, a dodge, a stagger), not a swing.</summary>
    public static HashSet<long> Reacting => Volatile.Read(ref s_reacting);
    /// <summary>0.12.0: who near the camera is in a swing, block or dodge of its own (draw keys; replaced as one set, never changed after).</summary>
    public static HashSet<long> Busy => Volatile.Read(ref s_busy);

    /// <summary>Where the camera is, written by the frame step (a torn read moves the edge of the watched circle for one tick at worst).</summary>
    public static Vector3 Camera;
    public static volatile bool Wanted;

    public void SlowWorld(World world)
    {
        if (combat is null) return;
        if (!Wanted) { if (Blows.Length > 0 || Busy.Count > 0) Clear(); return; }
        try
        {
            _found.Clear();
            HashSet<long>? busy = null, reacting = null;
            var table = world.Characters;
            var all = table.Previous;
            Vector3 cam = Camera;
            for (int slot = 0; slot < all.Length; slot++)
            {
                if (!all[slot].Alive || !(Vector3.DistanceSquared(all[slot].Position, cam) <= MaxDistance * MaxDistance)) continue;
                var s = combat.StateOf(table.IdOf(slot));
                if (s.AttackTech >= 0 || s.ReactTech >= 0) (busy ??= []).Add(HitBridge.DrawKeyOf(table.IdOf(slot)));
                if (s.AttackTech < 0 && s.ReactTech >= 0) (reacting ??= []).Add(HitBridge.DrawKeyOf(table.IdOf(slot)));
                if (s.AttackTech < 0 || s.NextBlow <= 0 || s.AttackTicks <= 0 || s.Down) continue;
                int t = s.TargetSlot;
                if (t < 0 || t >= all.Length || t == slot || all[t].Generation != s.TargetGeneration || !all[t].Alive) continue;
                // Whoever is blocking, dodging, swinging or down has the game's own animation for it.
                var victim = combat.StateOf(table.IdOf(t));
                if (victim.Down || victim.AttackTech >= 0 || victim.ReactTech >= 0) continue;
                if (combat.Playing(table.IdOf(slot), world.Tick) is not { IsAttack: true, Technique: var technique }) continue;

                double impact = ImpactTick(s.AttackStart, s.AttackTicks, technique.StrikeProgress(s.NextBlow));
                _found.Add(new IncomingBlow(table.IdOf(t), all[slot].Position, impact, world.TickSeconds, technique.LowStrike,
                    ((long)slot << 40) ^ ((long)s.AttackSeq << 4) ^ (uint)s.NextBlow));
            }
            Volatile.Write(ref s_reacting, reacting ?? s_none);
            Volatile.Write(ref s_busy, busy ?? s_none);
            if (_found.Count > 0 || Blows.Length > 0) Volatile.Write(ref s_blows, _found.ToArray());
        }
        catch (Exception)
        {
            Interlocked.Increment(ref s_exceptions);   // in the 5 s line; a watcher must never stop the game's tick
            Clear();
        }
    }

    public static double ImpactTick(int start, int ticks, float strikeProgress) => start + ticks * (double)Math.Clamp(strikeProgress, 0f, 1f);

    /// <summary>Game seconds from what is on screen (between the last two ticks, by alpha) to the blow.</summary>
    public static float SecondsToImpact(in IncomingBlow blow, long snapshotTick, float alpha) =>
        (float)((blow.ImpactTick - (snapshotTick - 1 + Math.Clamp(alpha, 0f, 1f))) * blow.TickSeconds);
}
