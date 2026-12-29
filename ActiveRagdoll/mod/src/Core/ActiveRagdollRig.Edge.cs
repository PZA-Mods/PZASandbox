// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.16.0: teetering. A blow that pushes a standing character toward a drop close to its feet makes it sway over the edge and back with the
// arms circling, instead of stepping out into the air. How much comes from PZA's Motion EdgeRules (capture point against the lip).
// The feet stay where they are; the game's character never moves.
using System.Numerics;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou.Core;

public sealed partial class ActiveRagdollRig
{
    const float TeeterReach = 9f, TeeterPush = 0.22f, TeeterLeast = 0.15f, TeeterCooldownSeconds = 2.5f, TeeterHz = 0.95f, TeeterDecay = 1.3f, TeeterTooFar = 4f, StepShortOfLip = 1.5f;
    /// <summary>Teeters at an edge, and stumble steps cut short or left out because of one, all rigs.</summary>
    public static long TotalTeeters, TotalStepsAtLip;
    float _teeterT = -1f, _teeterLasts, _teeterI, _teeterCooldown;
    Vector3 _lipSeenAt;

    /// <summary>Swaying at an edge now.</summary>
    public bool Teetering => Mode == ActiveRagdollMode.StandingHitReaction && _teeterT >= 0f;
    /// <summary>How strongly it sways, 0..1, eased in and out.</summary>
    public float TeeterWeight => Teetering ? _teeterI * SmoothStep(_teeterT / 0.15f) * SmoothStep((_teeterLasts - _teeterT) / 0.35f) : 0f;

    /// <summary>The edge near a standing character still counts: it has not walked away from where it was seen.</summary>
    bool LipNear => _lip.Found && ((_rootWorldPos - _lipSeenAt) with { Y = 0f }).LengthSquared() < TeeterTooFar * TeeterTooFar;

    void TryTeeter(Vector3 dir, float damage)
    {
        if (!Tuning.EdgeTeeter || Mode != ActiveRagdollMode.StandingHitReaction || damage < 8f) return;
        if (!LipNear) { _lip = FindLip(TeeterReach); _lipSeenAt = _rootWorldPos; }
        if (!_lip.Found || Teetering || _teeterCooldown > 0f || Kneeling || Landing || _slopeStumble.Active) return;
        FindLegs();
        if (!LegOk(0) || !LegOk(1)) return;
        float toward = Vector3.Dot(dir with { Y = 0f }, _lip.Out);
        if (toward < 0.25f) return;
        Vector3 World(int seg) => _rootWorldPos + Vector3.Transform(_segments[seg].AnimJoint, _rootWorldRot);
        float inside = 0.5f * (_lip.Inside(World(_legs[0].Foot)) + _lip.Inside(World(_legs[1].Foot)));
        var plan = EdgeRules.KnockOff(inside, damage * TeeterPush * toward, _lip.Depth);
        if (!plan.Valid || plan.Outcome == EdgeOutcome.Safe || plan.Intensity < TeeterLeast) return;
        if (_ownMove) { TotalHeldBack++; return; }
        _teeterI = 0.35f + 0.65f * plan.Intensity; _teeterT = 0f; _teeterLasts = 1.0f + 0.8f * plan.Intensity;
        TotalTeeters++;
        Ev($"{Id} teeters at an edge {inside / 10f:0.0} m ahead, {_lip.Depth / 10f:0.0} m deep: {plan.Outcome}, intensity {plan.Intensity:0.00}, {_teeterLasts:0.0} s");
    }

    void UpdateTeeter(float dt)
    {
        _teeterCooldown = MathF.Max(0f, _teeterCooldown - dt);
        if (_teeterT < 0f) return;
        _teeterT += dt;
        if (_ownMove || Kneeling || !LipNear) _teeterLasts = MathF.Min(_teeterLasts, _teeterT + 0.2f);
        if (_teeterT >= _teeterLasts) { _teeterT = -1f; _teeterCooldown = TeeterCooldownSeconds; return; }
        _reactionRemaining = MathF.Max(_reactionRemaining, 0.25f);

        // Out over the drop first, then back past upright, dying away. The hips and the trunk go opposite ways, as they do in a real save.
        float w = TeeterWeight, sway = MathF.Sin(MathF.Tau * TeeterHz * _teeterT) * MathF.Exp(-TeeterDecay * _teeterT) * 1.6f;
        Vector3 to = Vector3.Transform(_lip.Out, Quaternion.Conjugate(_rootWorldRot)) with { Y = 0f };
        if (to.LengthSquared() < 1e-4f) return;
        to = Vector3.Normalize(to);
        Vector3 shift = to * (1.5f * w * sway) - new Vector3(0f, 0.7f * w, 0f);   // knees loose, the weight low
        Vector3 axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, to));
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            if (i != _pelvisSegment && !seg.Spec.UpperBody) continue;
            seg.TargetModelPosition += shift; seg.TargetJointPosition += shift;
        }
        float bend = w * (0.30f * sway + 0.10f * MathF.Sin(MathF.Tau * 2.1f * _teeterT));
        foreach (var (name, share) in TrunkShares)
            if (_byName.TryGetValue(name, out int i)) { TurnBranch(i, Quaternion.CreateFromAxisAngle(axis, bend * share)); Tone(i, 0.8f * w, 0.7f * w); }
        if (_pelvisSegment >= 0) Tone(_pelvisSegment, 0.9f * w, 0.8f * w);
    }
    static readonly (string, float)[] TrunkShares = [("Bip01 Spine", 0.4f), ("Bip01 Spine1", 0.35f), ("Bip01 Spine2", 0.25f)];

    /// <summary>A stumble step never lands over a drop: it is cut short of the lip, or not taken at all (false).</summary>
    bool StepStaysOnLedge(Vector3 from, ref Vector3 to)
    {
        if (!Tuning.EdgeTeeter || !LipNear) return true;
        Vector3 World(Vector3 m) => _rootWorldPos + Vector3.Transform(m, _rootWorldRot);
        float a = _lip.Inside(World(from)), b = _lip.Inside(World(to));
        if (b >= StepShortOfLip || b >= a) return true;
        TotalStepsAtLip++;
        float f = a - b > 1e-3f ? Math.Clamp((a - StepShortOfLip) / (a - b), 0f, 1f) : 0f;
        to = Vector3.Lerp(from, to, f);
        return Vector3.Distance(from, to) >= 1.5f;
    }
}
