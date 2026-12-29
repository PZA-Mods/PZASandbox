// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.14.0: who holds a character's body. Another mod that poses a body itself (climbing) claims it; until the claim runs
// out or is released, every driver of this mod leaves that body alone. One holder at a time.
using System.Collections.Concurrent;

namespace PZA.ActiveRagdoll.Meitou.Core;

/// <summary>Claims on characters, safe from any thread. The clock is the mod's own (<see cref="Advance"/>): it stands still while the game is paused.</summary>
public sealed class ClaimTable
{
    readonly record struct Entry(string Owner, double Until);

    /// <summary>The shortest and longest claim, seconds. A mod that stops renewing (switched off, crashed) gives the body back by itself.</summary>
    public const float MinSeconds = 0.05f, MaxSeconds = 2f;

    readonly ConcurrentDictionary<long, Entry> _claims = new();
    readonly object _lock = new();
    double _now;

    public double Now => Volatile.Read(ref _now);
    public int Count => _claims.Count;

    /// <summary>Takes or renews a claim. False: another owner holds it, or the owner has no name.</summary>
    public bool Claim(long key, string owner, float seconds)
    {
        if (string.IsNullOrEmpty(owner)) return false;
        double until = Now + (float.IsFinite(seconds) ? Math.Clamp(seconds, MinSeconds, MaxSeconds) : 0.25f);
        lock (_lock)
        {
            if (_claims.TryGetValue(key, out var e) && e.Until > Now && e.Owner != owner) return false;
            _claims[key] = new Entry(owner, until);
            return true;
        }
    }

    /// <summary>Gives a body back. False: this owner did not hold it.</summary>
    public bool Release(long key, string owner)
    {
        lock (_lock)
        {
            if (!_claims.TryGetValue(key, out var e) || e.Owner != owner) return false;
            _claims.TryRemove(key, out _);
            return e.Until > Now;
        }
    }

    /// <summary>Ends a claim whoever holds it (a landing hands the body over).</summary>
    public void End(long key) { lock (_lock) _claims.TryRemove(key, out _); }

    public bool IsClaimed(long key) => !_claims.IsEmpty && _claims.TryGetValue(key, out var e) && e.Until > Now;

    /// <summary>Who holds this body now (null: nobody).</summary>
    public string? OwnerOf(long key) => !_claims.IsEmpty && _claims.TryGetValue(key, out var e) && e.Until > Now ? e.Owner : null;

    /// <summary>Moves the clock (one thread, once a frame, not while paused) and forgets claims that ran out.</summary>
    public void Advance(double seconds)
    {
        if (!(seconds > 0) || !double.IsFinite(seconds)) return;
        Volatile.Write(ref _now, _now + seconds);
        if (_claims.IsEmpty) return;
        lock (_lock)
            foreach (var (k, e) in _claims) if (e.Until <= _now) _claims.TryRemove(k, out _);
    }

    public void Clear() { lock (_lock) _claims.Clear(); }
}
