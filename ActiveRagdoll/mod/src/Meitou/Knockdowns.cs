// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.21.0: falls that agree with the game. Two parts:
//   1. Always: the picture is told how long the game's own stagger holds its victim. A heavy hit from the front holds for 4.5 or 6.4 s and pushes up
//      to 1.8 m back (the clips' own movement); until now that push was taken for walking off and the drawn body got up early. Nothing changes in the
//      game for this.
//   2. Setting Real Knockdowns, off by default: a heavy stagger on a worn-down victim is a knockdown in the game: held for 2.4 s at least (a hit
//      from behind holds 1.0 to 1.4 s), and more hits on the ground never hold it past its first end.
// Two of Meitou's own doors, no patch: IBlowReactionFilter (asked about every blow's stagger, after earlier mods had their say: a hit somebody
// stands stays stood) and CombatSystem.StumbleChooser (which clip plays and how long it holds). The rule reads only the world and the blow, runs in
// the tick's serial phases and puts its state into the world's hash. A joined multiplayer game runs no tick: nothing is known of staggers there.

using System.Collections.Concurrent;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

/// <summary>What the picture may know of the game's staggers. Written on the simulation's thread, read on the host's.</summary>
public static class Staggers
{
    readonly record struct Start(long Tick, float Seconds, bool Knockdown);
    static readonly ConcurrentDictionary<long, Start> s_last = new();
    static readonly ConcurrentDictionary<long, byte> s_held = new();
    static volatile bool s_known, s_deciding;
    static long s_count, s_early, s_knockdowns;
    public static long Count => Interlocked.Read(ref s_count);
    public static long Knockdowns => Interlocked.Read(ref s_knockdowns);
    /// <summary>Holds that ended before their time: the game let its character break out, or it went down for real.</summary>
    public static long Early => Interlocked.Read(ref s_early);
    public static int HeldNow => s_held.Count;

    /// <summary>This world tells about its staggers (not in a joined multiplayer game).</summary>
    public static bool Known { get => s_known; internal set => s_known = value; }
    /// <summary>Real Knockdowns is on in this world, so the picture leaves knocking people over to it.</summary>
    public static bool Deciding { get => s_deciding; internal set => s_deciding = value; }

    /// <summary>The stagger a blow of that tick started: how long the game holds its victim (0: none, -1: not known) and whether it is a knockdown.</summary>
    public static (float Seconds, bool Knockdown) Of(CharacterId id, long tick) =>
        !s_known ? (-1f, false) : s_last.TryGetValue(HitBridge.DrawKeyOf(id), out var s) && s.Tick == tick ? (s.Seconds, s.Knockdown) : (0f, false);
    /// <summary>The game still holds this character (by its draw key).</summary>
    public static bool Holding(long key) => s_held.ContainsKey(key);

    internal static void Begin(CharacterId id, long tick, float seconds, bool knockdown)
    {
        Interlocked.Increment(ref s_count);
        if (knockdown) Interlocked.Increment(ref s_knockdowns);
        long key = HitBridge.DrawKeyOf(id);
        if (s_last.Count > 4096) s_last.Clear();
        // Two blows of one tick: the knockdown is what counts for both.
        s_last.AddOrUpdate(key, new Start(tick, seconds, knockdown), (_, was) => new Start(tick, seconds, knockdown || was.Tick == tick && was.Knockdown));
        s_held[key] = 1;
    }
    internal static void End(CharacterId id, bool early) { if (early) Interlocked.Increment(ref s_early); s_held.TryRemove(HitBridge.DrawKeyOf(id), out _); }
    /// <summary>A new world starts from nothing.</summary>
    internal static void Reset() { s_known = s_deciding = false; s_last.Clear(); s_held.Clear(); }
}

public sealed class KnockdownRule : ITickSystem, IBlowReactionFilter, IStateHashed
{
    /// <summary>The least time the game holds somebody it knocked over: the drawn fall (about 1.5 s) and the get-up.</summary>
    public const float HoldSeconds = 2.4f;
    const byte DeepWater = 3;

    /// <summary>The rule's own state of one character; hashed.</summary>
    struct Body { public int Generation; public bool Known; public float Wear; public long WearTick, CoolUntil, HoldFrom, HoldUntil; }

    readonly CombatSystem? _combat;
    readonly Func<bool> _wanted;
    Body[] _bodies = [];
    bool _on;

    // The blow being settled: Reaction is asked, then the clip is chosen in the same call of the game's.
    CharacterCold? _asked;
    CharacterId _askedId;
    long _askedTick;
    float _tickSeconds;
    bool _knock;

    /// <summary>Everybody the game holds in a stagger, for the picture only: nothing of the game reads it.</summary>
    readonly List<(CharacterId Id, long From)> _held = [];

    /// <summary>Why this world's staggers cannot be followed, or empty.</summary>
    public string Trouble { get; } = "";

    public KnockdownRule(CombatSystem? combat, Func<bool> wanted)
    {
        (_combat, _wanted) = (combat, wanted);
        Staggers.Reset();
        if (combat is null) { Trouble = "this world has no combat system"; return; }
        if (combat.StumbleChooser is not { } inner) { Trouble = "this world has no stumble clips"; return; }
        combat.StumbleChooser = (cold, part, big, side, roll) => Chosen(inner(cold, part, big, side, roll), cold);
    }

    /// <summary>The setting, read once a tick in its serial step.</summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        Staggers.Known = Trouble.Length == 0;
        _on = Trouble.Length == 0 && _wanted();
        Staggers.Deciding = _on;
    }

    ref Body Of(CharacterId id)
    {
        if (id.Slot >= _bodies.Length) Array.Resize(ref _bodies, Math.Max(id.Slot + 1, _bodies.Length * 2));
        ref var b = ref _bodies[id.Slot];
        if (!b.Known || b.Generation != id.Generation) b = new Body { Known = true, Generation = id.Generation };
        return ref b;
    }

    /// <summary>Never changes the kind of a reaction: it only makes out which heavy stagger is a knockdown.</summary>
    public BlowReactionKind Reaction(World world, in BlowReactionAsk ask)
    {
        _knock = false;
        _tickSeconds = world.TickSeconds;
        var cold = world.Characters.Cold(ask.Victim.Slot);
        (_asked, _askedId, _askedTick) = (cold, ask.Victim, ask.Tick);
        if (!_on || cold is null) return ask.Kind;

        float damage = ask.Damage.Cut + ask.Damage.Blunt + ask.Damage.Pierce;
        if (!float.IsFinite(damage)) return ask.Kind;
        ref var b = ref Of(ask.Victim);
        b.Wear = MathF.Min(1.5f, MathF.Max(0f, b.Wear - (ask.Tick - b.WearTick) * _tickSeconds * ActiveRagdollRig.WearFade) + Math.Clamp(damage, 0f, 150f) / 100f);
        b.WearTick = ask.Tick;
        // Only what is a heavy stagger already (the victim's toughness is in that), on somebody who has taken a beating.
        _knock = ask.Kind == BlowReactionKind.Heavy && ask.Tick >= b.CoolUntil && b.Wear >= ActiveRagdollRig.KnockWear && damage >= ActiveRagdollRig.KnockDamage(b.Wear)
            && cold.WaterState != DeepWater && cold.Gunning is null;
        return ask.Kind;
    }

    int Ticks(float seconds) => Math.Max(1, (int)MathF.Ceiling(seconds / _tickSeconds));

    /// <summary>
    /// The clip the game picked for a stumble and how long it holds. Only here is a stagger settled: before this a mod may still have kept the hit from
    /// staggering, and an animal or a crawler has no clip.
    /// </summary>
    (int Clip, float Seconds)? Chosen((int Clip, float Seconds)? clip, CharacterCold cold)
    {
        if (clip is not { } c || _asked is null || !ReferenceEquals(_asked, cold)) return clip;
        _asked = null;
        long now = _askedTick;
        float seconds = c.Seconds;
        if (_on)
        {
            ref var b = ref Of(_askedId);
            if (_knock)
            {
                seconds = MathF.Max(seconds, HoldSeconds);
                b.HoldFrom = now;
                b.HoldUntil = now + Ticks(seconds);
                b.CoolUntil = now + Ticks(ActiveRagdollRig.KnockCooldownSeconds);
                b.Wear *= ActiveRagdollRig.WearKeptByFall;
            }
            else if (now < b.HoldUntil)
            {
                // Hit again on the ground: as the game has it (a new stumble replaces the old one), but not up before the fall is over and never held
                // past the knockdown's first end. So nobody is kept down blow by blow.
                long end = Math.Clamp(now + Ticks(seconds), Math.Min(b.HoldFrom + Ticks(HoldSeconds), b.HoldUntil), b.HoldUntil);
                seconds = (end - now - 0.5f) * _tickSeconds;   // the game rounds up to whole ticks
                b.HoldUntil = end;
            }
        }
        Follow(_askedId, now);
        Staggers.Begin(_askedId, now, seconds, _knock);
        return (c.Clip, seconds);
    }

    void Follow(CharacterId id, long now)
    {
        for (int i = 0; i < _held.Count; i++) if (_held[i].Id == id) { _held[i] = (id, now); return; }
        _held.Add((id, now));
    }

    /// <summary>Lets go of those the game no longer holds.</summary>
    public void SlowWorld(World world)
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            var (id, from) = _held[i];
            if (world.Tick <= from + 1) continue;   // the hit's own state shows from the next tick on
            var s = _combat!.StateOf(id);
            if (!s.Down && world.Tick < s.StunUntil) continue;
            bool early = _on && id.Slot < _bodies.Length && _bodies[id.Slot] is { Known: true } b && b.Generation == id.Generation && world.Tick < b.HoldUntil;
            if (early) _bodies[id.Slot].HoldUntil = 0;
            _held.RemoveAt(i);
            Staggers.End(id, early);
        }
    }

    public void Hash(ref StateHasher hasher)
    {
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref var b = ref _bodies[i];
            if (!b.Known) continue;
            hasher.Add(i); hasher.Add(b.Generation); hasher.Add(b.Wear); hasher.Add(b.WearTick); hasher.Add(b.CoolUntil); hasher.Add(b.HoldFrom); hasher.Add(b.HoldUntil);
        }
    }
}
