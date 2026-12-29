// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.15.0: hits on bodies another mod holds, kept for that mod until it takes them (ActiveRagdollApi.TakeHits / TakeHit).
using System.Numerics;
using Meitou.Simulation;

namespace PZA.ActiveRagdoll.Meitou;

/// <summary>
/// A hit on a claimed body. <paramref name="Direction"/>: the way the blow travels (length 1). <paramref name="Point"/>: the struck bone's
/// joint as last drawn, in the world (the game reports no exact spot). <paramref name="Strength"/>: 0 to 1, the damage that came through armour
/// and toughness, 1 at 80 or more. <paramref name="Bone"/>: the struck bone ("Bip01 L Forearm").
/// </summary>
public readonly record struct BodyHit(CharacterId Id, Vector3 Direction, Vector3 Point, float Strength, string Bone, bool Projectile);

/// <summary>One small queue per owner. Any thread. An owner that never asks keeps no more than <see cref="MaxPerOwner"/>, and hits go stale.</summary>
public sealed class HitInbox
{
    public const int MaxPerOwner = 64, MaxOwners = 16;
    /// <summary>Older than this on the mod's own clock (it stands still while paused), a hit is not handed over any more.</summary>
    public const double StaleSeconds = 1.0;
    public const float FullStrengthDamage = 80f;

    readonly object _lock = new();
    readonly Dictionary<string, Queue<(BodyHit Hit, double At)>> _byOwner = [];
    long _given, _lost;
    public long Given => Interlocked.Read(ref _given);
    public long Lost => Interlocked.Read(ref _lost);

    public void Put(string owner, in BodyHit hit, double now)
    {
        lock (_lock)
        {
            if (!_byOwner.TryGetValue(owner, out var q))
            {
                if (_byOwner.Count >= MaxOwners) { _lost++; return; }
                _byOwner[owner] = q = new();
            }
            if (q.Count >= MaxPerOwner) { q.Dequeue(); _lost++; }
            q.Enqueue((hit, now));
        }
    }

    public bool TryTake(string? owner, double now, out BodyHit hit)
    {
        hit = default;
        if (string.IsNullOrEmpty(owner)) return false;
        lock (_lock)
        {
            if (!_byOwner.TryGetValue(owner, out var q)) return false;
            while (q.TryDequeue(out var e))
            {
                if (now - e.At > StaleSeconds) { _lost++; continue; }
                hit = e.Hit; _given++;
                return true;
            }
            return false;
        }
    }

    public void Clear() { lock (_lock) _byOwner.Clear(); }

    public static float StrengthOf(float damage) => float.IsFinite(damage) ? Math.Clamp(damage / FullStrengthDamage, 0f, 1f) : 0f;
}
