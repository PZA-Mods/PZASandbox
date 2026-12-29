// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// Bridges Meitou's host-side CombatHitFeed into pending active-ragdoll impulses and collapse triggers.

using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

public readonly record struct PendingHitImpulse(
    long CharacterKey,
    CharacterId Victim,
    int Attempts,
    string BoneName,
    Vector3 Travel,
    float TotalDamage,
    Vector3 VictimPosition,
    bool TriggerCollapse,
    bool Projectile = false,
    double WaitStart = 0,
    bool Landing = false,
    Vector3 LandVelocity = default,
    float LandScale = 1f,
    global::PZA.Motion.Meitou.LandingTier? LandTier = null,
    bool FromGame = false,
    bool Held = false,
    bool Knockdown = false,
    float Stagger = -1f);

/// <summary>Thread-safe queue from Meitou's combat hit feed to the render-side active ragdoll step.</summary>
public sealed class HitBridge
{
    readonly ConcurrentQueue<PendingHitImpulse> _queue = new();

    public long TotalHitsReceived { get; private set; }

    /// <summary>Hits waiting.</summary>
    public int Pending => _queue.Count;

    /// <summary>Throws the waiting hits away (a new world, the mod switched off).</summary>
    public void Clear() { while (_queue.TryDequeue(out _)) { } }

    /// <summary>0.9.1 (multiplayer pass): the most hits waiting. Only a frame drains the queue, so a process that gets hits but draws no frames
    /// must not grow it without end; past the cap the new hit is dropped and counted.</summary>
    public const int MaxPending = 512;
    long _overflow;
    /// <summary>Hits dropped because the queue was full.</summary>
    public long Overflow => Interlocked.Read(ref _overflow);

    public void OnCombatHits(IReadOnlyList<CombatHit> hits)
    {
        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            float totalDamage = hit.Damage.Cut + hit.Damage.Blunt + hit.Damage.Pierce;
            if (totalDamage <= 0.1f) continue;

            // The renderer's key for the character (CharacterFeed.DrawKey without the world's epoch byte, which the prefix masks off).
            long key = DrawKeyOf(hit.Victim);
            string bone = HumanoidRigSpec.BoneForMedicalPart(hit.Part, hit.LowStrike);
            // 0.15.0: another mod holds this body: the hit is that mod's to show, at once (it may ask in its next tick).
            if (ReposePatch.Claims.OwnerOf(key) is { } owner)
            {
                ReposePatch.GiveHit(owner, hit.Victim, key, bone, hit.Travel, totalDamage, hit.VictimPosition, hit.Source == CombatHitSource.Projectile);
                TotalHitsReceived++;
                continue;
            }
            // 0.1.1: a hit only starts a standing reaction. A collapse starts when the character really goes down (the snapshot says so), see ReposePatch.FrameStep.
            bool collapse = false;
            if (_queue.Count >= MaxPending) { Interlocked.Increment(ref _overflow); continue; }

            var (stagger, knockdown) = Staggers.Of(hit.Victim, hit.Tick);
            _queue.Enqueue(new PendingHitImpulse(
                CharacterKey: key,
                Victim: hit.Victim,
                Attempts: 0,
                BoneName: bone,
                Travel: hit.Travel,
                TotalDamage: totalDamage,
                VictimPosition: hit.VictimPosition,
                TriggerCollapse: collapse,
                Projectile: hit.Source == CombatHitSource.Projectile, FromGame: true, Held: HeldHits.Was(hit.Victim, hit.Tick),
                Knockdown: knockdown, Stagger: stagger));
            TotalHitsReceived++;
        }
    }

    /// <summary>
    /// 0.9.0: a landing (ActiveRagdollApi.Land) rides the hits' queue, so its rig is built from the animated pose exactly as a hit's is. Any
    /// thread.
    /// </summary>
    public void EnqueueLanding(CharacterId id, Vector3 velocity, Vector3 position, float scale, global::PZA.Motion.Meitou.LandingTier? tier = null)
    {
        if (_queue.Count >= MaxPending) { Interlocked.Increment(ref _overflow); return; }
        _queue.Enqueue(new PendingHitImpulse(DrawKeyOf(id), id, 0, "Bip01 Pelvis", velocity, 0f, position, false,
            Landing: true, LandVelocity: velocity, LandScale: scale, LandTier: tier));
        Interlocked.Increment(ref _landings);
    }

    long _landings, _bowlingImpacts;
    /// <summary>Landings handed in (ActiveRagdollApi.Landings).</summary>
    public long TotalLandings => Interlocked.Read(ref _landings);
    /// <summary>0.12.0: bystander bowling domino impacts handed in.</summary>
    public long TotalBowlingImpacts => Interlocked.Read(ref _bowlingImpacts);

    /// <summary>0.12.0: queues a bystander bowling hit when a flying/falling ragdoll collides with a standing humanoid.</summary>
    public void EnqueueBowlingImpact(CharacterId victim, string boneName, Vector3 travelDir, float damage, Vector3 victimPos)
    {
        if (_queue.Count >= MaxPending) { Interlocked.Increment(ref _overflow); return; }
        _queue.Enqueue(new PendingHitImpulse(DrawKeyOf(victim), victim, 0, boneName, travelDir, damage, victimPos, false));
        Interlocked.Increment(ref _bowlingImpacts);
    }

    public bool TryDequeue(out PendingHitImpulse impulse) => _queue.TryDequeue(out impulse);

    /// <summary>Puts a hit back for a later frame (its tiles were not loaded yet).</summary>
    public void Requeue(PendingHitImpulse hit) => _queue.Enqueue(hit with { Attempts = hit.Attempts + 1 });

    /// <summary>The bits of a draw key that belong to the character (the draw key's top byte is the world's epoch).</summary>
    public const long KeyMask = 0x00FFFFFFFFFFFFFFL;

    /// <summary>CharacterFeed.DrawKey for a character, minus the epoch byte: ((Slot &lt;&lt; 32 | (uint)Generation) + 1).</summary>
    public static long DrawKeyOf(CharacterId id) => ((((long)id.Slot << 32) | (uint)id.Generation) + 1) & KeyMask;
}
