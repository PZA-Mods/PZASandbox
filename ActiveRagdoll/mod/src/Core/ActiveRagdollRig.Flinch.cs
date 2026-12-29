// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.11.0: anticipation. A character that sees a blow coming flinches before it lands: the trunk leans away and turns the free shoulder in, the chin
// tucks and the face turns off the line, and a free hand comes up between the attacker and the face (the belly for a low strike). The targets are
// turned and the muscles pull the body there, so a hit that lands meets a body already bracing. Display only, like every reaction here.

using System.Numerics;

namespace PZA.ActiveRagdoll.Meitou.Core;

public sealed partial class ActiveRagdollRig
{
    /// <summary>Seconds before the blow lands at which the flinch starts (a trained person's reaction to a seen threat is 0.2-0.3 s).</summary>
    public const float FlinchLeadSeconds = 0.30f;
    const float FlinchRiseSeconds = 0.16f, FlinchFallSeconds = 0.30f, FlinchHoldSeconds = 0.10f, ThreatFreshSeconds = 0.12f;
    /// <summary>Behind this cosine to the facing direction a threat is not seen at all (about 115 degrees); it is fully seen from 80 degrees in.</summary>
    const float ThreatUnseenCos = -0.42f, ThreatSeenCos = 0.17f;

    Vector3 _threatDir;         // world, flat, from this character to its attacker
    float _threatTti = 99f, _threatAge = 99f, _flinchAmp, _flinchT;
    bool _flinchLow, _flinchCounted;
    long _threatSeed = long.MinValue;

    /// <summary>Flinches begun, and blows from behind nobody saw coming, all rigs.</summary>
    public static long TotalFlinches, TotalUnseenBlows;

    /// <summary>How far into the flinch the body is, 0..1.</summary>
    public float FlinchWeight => _flinchT <= 0f ? 0f : SmoothStep(_flinchT) * _flinchAmp;

    /// <summary>
    /// Says a blow is on its way. Called each frame while it is; when the calls stop (it landed, was blocked or was called off) the body relaxes.
    /// </summary>
    /// <param name="toAttacker">World direction from this character to the attacker.</param>
    /// <param name="secondsToImpact">Game seconds until the blow lands.</param>
    /// <param name="low">The blow goes for the legs or belly.</param>
    /// <param name="seed">The blow's own number: one flinch, one size, per blow.</param>
    public void SetThreat(Vector3 toAttacker, float secondsToImpact, bool low, long seed)
    {
        if (_disposed || Mode != ActiveRagdollMode.StandingHitReaction || !float.IsFinite(secondsToImpact)) return;
        Vector3 flat = new(toAttacker.X, 0f, toAttacker.Z);
        if (!RigBuild.Finite(flat) || flat.LengthSquared() < 1e-4f) return;
        _threatDir = Vector3.Normalize(flat);
        _threatTti = secondsToImpact;
        _threatAge = 0f;
        if (seed == _threatSeed) return;

        _threatSeed = seed;
        _flinchLow = low;
        _flinchCounted = false;
        Vector3 local = Vector3.Transform(_threatDir, Quaternion.Conjugate(_rootWorldRot));
        float seen = SmoothStep((local.Z - ThreatUnseenCos) / (ThreatSeenCos - ThreatUnseenCos));
        // The same blow always gives the same flinch, no two blows quite the same one.
        ulong h = unchecked((ulong)seed * 0x9E3779B97F4A7C15UL ^ (ulong)CharacterKey * 0xBF58476D1CE4E5B9UL);
        h ^= h >> 31;
        _flinchAmp = seen * (0.72f + 0.28f * (h % 1000UL) / 1000f);
        if (seen < 0.05f) { TotalUnseenBlows++; _flinchCounted = true; }
    }

    void UpdateFlinch(float dt)
    {
        _threatAge += dt;
        _threatTti -= dt;
        bool coming = _threatAge < ThreatFreshSeconds && _threatTti < FlinchLeadSeconds && _threatTti > -FlinchHoldSeconds && _flinchAmp > 0.05f;
        _flinchT = coming ? MathF.Min(1f, _flinchT + dt / FlinchRiseSeconds) : MathF.Max(0f, _flinchT - dt / FlinchFallSeconds);
        if (_flinchT <= 0f) return;

        _reactionRemaining = MathF.Max(_reactionRemaining, 0.10f);   // keeps the pose blended in; the usual fade follows
        if (coming && !_flinchCounted)
        {
            _flinchCounted = true;
            TotalFlinches++;
            Ev($"{Id} flinches {(_flinchLow ? "from a low blow" : "from a blow")} {_threatTti:0.00} s before it lands (strength {_flinchAmp:0.00}, {WeaponStance})");
        }
    }

    void ApplyFlinch()
    {
        float w = FlinchWeight * Math.Clamp(1.1f - _load, 0.25f, 1f);   // a body already reeling has less left to guard with
        if (w <= 0.02f) return;
        FindArms();

        Vector3 threat = Vector3.Transform(_threatDir, Quaternion.Conjugate(_rootWorldRot));
        bool bothHands = WeaponStance == WeaponStanceKind.Unarmed;
        bool freeHand = bothHands || WeaponStance == WeaponStanceKind.OneHanded;   // the left; a two-handed or ranged grip stays on the weapon

        // Trunk: lean off the line of the blow and turn the guarding (left, +X) shoulder in; a low blow folds the body over it instead.
        Vector3 leanAxis = Vector3.Cross(Vector3.UnitY, -threat);
        float lean = (_flinchLow ? -0.10f : 0.16f) * w;
        float turn = (freeHand ? -0.13f : 0.08f) * w;
        Quaternion trunk = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(leanAxis, lean) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn));
        foreach (string name in s_flinchSpine)
            if (_byName.TryGetValue(name, out int i)) { TurnBranch(i, trunk); Tone(i, 0.8f * w, 0f); }

        // Head: chin down, face off the line (away from the attacker's side, or from the raised hand when it comes straight on).
        float away = MathF.Abs(threat.X) > 0.2f ? -MathF.Sign(threat.X) : -1f;
        Quaternion tuck = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, away * 0.20f * w) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, (_flinchLow ? 0.10f : 0.17f) * w));
        foreach (string name in s_flinchHead)
            if (_byName.TryGetValue(name, out int i)) { TurnBranch(i, tuck); Tone(i, 0.85f * w, 0f); }

        // Hands: between the attacker and what the blow is after.
        if (!freeHand || !_byName.TryGetValue(_flinchLow ? "Bip01 Spine" : "Bip01 Head", out int guarded)) return;
        Vector3 spot = _segments[guarded].TargetModelPosition;
        float reach = _flinchLow ? 3.2f : 2.6f;
        ReachWith(0, spot + threat * reach + new Vector3(0.5f, _flinchLow ? 0f : 0.5f, 0f), w);
        if (bothHands) ReachWith(1, spot + threat * (reach * 0.8f) + new Vector3(-0.7f, _flinchLow ? 0.3f : -0.6f, 0f), 0.8f * w);
    }

    static readonly string[] s_flinchSpine = ["Bip01 Spine1", "Bip01 Spine2"], s_flinchHead = ["Bip01 Neck", "Bip01 Head"];

    void Tone(int i, float muscle, float pin)
    {
        var seg = _segments[i];
        seg.MuscleHealth = MathF.Max(seg.MuscleHealth, muscle);
        if (pin > 0f) seg.Pin = MathF.Max(seg.Pin, pin);
    }

    /// <summary>Turns a segment's target and everything hanging from it about its joint, so pins and muscles ask for the same pose.</summary>
    void TurnBranch(int root, Quaternion q)
    {
        Vector3 pivot = _segments[root].TargetJointPosition;
        for (int i = root; i < _segments.Count; i++)
        {
            int p = i;
            while (p > root) p = _segments[p].ParentIndex;   // parents always come first in the list
            if (p != root) continue;
            var seg = _segments[i];
            seg.TargetModelRotation = Quaternion.Normalize(q * seg.TargetModelRotation);
            seg.TargetModelPosition = pivot + Vector3.Transform(seg.TargetModelPosition - pivot, q);
            seg.TargetJointPosition = pivot + Vector3.Transform(seg.TargetJointPosition - pivot, q);
        }
    }

    /// <summary>A guarding hand (0 left, 1 right) toward a model-space point, elbow out and down, with enough pin to hold it there.</summary>
    void ReachWith(int side, Vector3 point, float w)
    {
        var arm = _arms[side];
        Reach(arm, point, w, new Vector3(side == 0 ? 2f : -2f, -2.2f, 0.4f));
        if (arm.Thigh >= 0) Tone(arm.Thigh, 0f, 0.6f * w);
        if (arm.Calf >= 0) Tone(arm.Calf, 0f, 0.6f * w);
    }
}
