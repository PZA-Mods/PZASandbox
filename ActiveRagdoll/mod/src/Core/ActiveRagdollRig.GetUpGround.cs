// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.14.0: getting up on a slope or stairs. The recorded and blended get-up knows a flat floor only, so on a hill the feet went up to 30 cm into
// it. Feet under the ground are lifted onto it: what both need lifts the whole body, the rest bends that leg.
using System.Numerics;
using Meitou.Data.Characters;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou.Core;

public sealed partial class ActiveRagdollRig
{
    /// <summary>The most a foot is lifted, and how fast the lift follows (world units; units/s): a stair's edge must not make it jump.</summary>
    const float GetUpMaxLift = 10f, GetUpLiftSpeed = 90f;
    /// <summary>The most FootHoldDriver moves a foot by the ground it noted.</summary>
    public const float MaxNotedOffset = 6f;
    /// <summary>How far the ground noted before the fall is back at this point of a get-up (0 to 1), shared with FootHoldDriver.</summary>
    public static float GroundBack(float getUp) => SmoothStep((getUp - 0.6f) / 0.38f);
    /// <summary>Off for the check's comparison only.</summary>
    public static bool GetUpGroundLift { get; set; } = true;

    // The animated joints this frame: pelvis, then hip / knee / ankle left and right; the soles at rest, in the foot bone's own space.
    // 7 to 11: spine, spine 1, spine 2, neck, head.
    readonly Vector3[] _jointPos = new Vector3[12];
    readonly Quaternion[] _jointRot = new Quaternion[12];
    static readonly string[] UpperChain = ["Bip01 Spine", "Bip01 Spine1", "Bip01 Spine2", "Bip01 Neck", "Bip01 Head"];
    readonly int[] _upperSeg = new int[5];
    bool _upperOk; float _bodyLift;
    readonly Vector3[] _soleHeel = new Vector3[2], _soleToe = new Vector3[2];
    readonly float[] _getUpLift = new float[2];
    bool _jointsSeen, _solesOk;
    float _getUpLiftAt;

    void FindSoles(RigBuild b)
    {
        FindLegs();
        _solesOk = _pelvisSegment >= 0 && LegOk(0) && LegOk(1);
        _upperOk = true;
        for (int k = 0; k < 5; k++) { _upperSeg[k] = _byName.GetValueOrDefault(UpperChain[k], -1); _upperOk &= _upperSeg[k] >= 0; }
        for (int side = 0; side < 2 && _solesOk; side++)
        {
            int h = _segments[_legs[side].Foot].SkeletonBoneHandle;
            Vector3 ankle = b.RestPos[h];
            var inv = Quaternion.Conjugate(Quaternion.Normalize(b.RestRot[h]));
            Vector3 toe = b.BoneMap is not null && b.BoneMap.TryGetValue(side == 0 ? "Bip01 L Toe0" : "Bip01 R Toe0", out int t) ? b.RestPos[t] : ankle + new Vector3(0f, 0f, 1.5f);
            _soleHeel[side] = Vector3.Transform(new Vector3(0f, -ankle.Y, 0f), inv);
            _soleToe[side] = Vector3.Transform(new Vector3(toe.X - ankle.X, -ankle.Y, toe.Z - ankle.Z), inv);
        }
    }

    void NoteJoints(ReadOnlySpan<Quaternion> rot, ReadOnlySpan<Vector3> pos)
    {
        if (!_solesOk) return;
        for (int j = 0; j < 7; j++)
        {
            int seg = j == 0 ? _pelvisSegment : ((j - 1) % 3) switch { 0 => _legs[(j - 1) / 3].Thigh, 1 => _legs[(j - 1) / 3].Calf, _ => _legs[(j - 1) / 3].Foot };
            int h = _segments[seg].SkeletonBoneHandle;
            if (h < 0 || h >= rot.Length || h >= pos.Length || !RigBuild.Finite(rot[h]) || !RigBuild.Finite(pos[h])) return;
            _jointPos[j] = pos[h]; _jointRot[j] = Quaternion.Normalize(rot[h]);
        }
        for (int k = 0; k < 5 && _upperOk; k++)
        {
            int h = _segments[_upperSeg[k]].SkeletonBoneHandle;
            if (h < 0 || h >= rot.Length || h >= pos.Length || !RigBuild.Finite(rot[h]) || !RigBuild.Finite(pos[h])) { _upperOk = false; break; }
            _jointPos[7 + k] = pos[h]; _jointRot[7 + k] = Quaternion.Normalize(rot[h]);
        }
        _jointsSeen = true;
    }

    /// <summary>Lifts the written get-up pose's feet out of the ground. Fades in after the fall's own pose; as the ground noted before the fall
    /// comes back (FootHoldDriver), it does only what that leaves over, which is nothing at the end.</summary>
    void LiftGetUpFeet(BonePose dst, float rawU)
    {
        // Earlier than last time: a new get-up. The same time again is a frame between two physics steps (over 60 fps): the lift stays.
        if (_getUpT < _getUpLiftAt) _getUpLift[0] = _getUpLift[1] = _bodyLift = 0f;
        float most = GetUpLiftSpeed * Math.Clamp(_getUpT - _getUpLiftAt, 0f, 0.1f);
        _getUpLiftAt = _getUpT;
        if (!GetUpGroundLift || !_solesOk || !_jointsSeen) return;
        float fade = SmoothStep(rawU / 0.15f), back = GroundBack(GetUpForGround);
        if (_backLen > 0f) fade *= 1f - SmoothStep((rawU - 0.6f) / 0.4f);   // the walk back places the feet itself

        int H(int seg) => _segments[seg].SkeletonBoneHandle;
        Vector3 root = dst.Position[_rootBoneHandle];
        Vector3 pelvis = root + (_jointPos[0] - _animRootPos);
        Span<Vector3> joints = stackalloc Vector3[6];
        for (int side = 0; side < 2; side++)
        {
            int j = 1 + side * 3;
            var leg = _legs[side];
            Vector3 hip = pelvis + Turn(dst.Rotation[H(_pelvisSegment)], 0, j), knee = hip + Turn(dst.Rotation[H(leg.Thigh)], j, j + 1), ankle = knee + Turn(dst.Rotation[H(leg.Calf)], j + 1, j + 2);
            (joints[side * 3], joints[side * 3 + 1], joints[side * 3 + 2]) = (hip, knee, ankle);
            Quaternion foot = dst.Rotation[H(leg.Foot)];
            float want = 0f, under = float.NegativeInfinity;
            foreach (var sole in (ReadOnlySpan<Vector3>)[ankle + Vector3.Transform(_soleHeel[side], foot), ankle + Vector3.Transform(_soleToe[side], foot)])
                if (RigBuild.Finite(sole) && GroundUnder(sole.X, sole.Z, out float gy)) { under = MathF.Max(under, gy - sole.Y); want = MathF.Max(0f, under); }
            // What the noted ground will move this foot by on top of this pose (up on the hill's side, down on the other): only the rest is ours.
            Vector3 stand = _jointPos[j + 2];
            if (back > 0f && GroundUnder(stand.X, stand.Z, out float standY)) want = under - back * Math.Clamp(standY, -MaxNotedOffset, MaxNotedOffset);
            want = Math.Clamp(want, 0f, GetUpMaxLift);
            _getUpLift[side] += Math.Clamp(want - _getUpLift[side], -most, most);
        }
        // 0.16.0: the rest of the body: the hips, knees and head of somebody still low on a slope stay out of it too.
        float need = Out(pelvis, 0.8f);
        need = MathF.Max(need, MathF.Max(Out(joints[1], 0.5f), Out(joints[4], 0.5f)));
        if (_upperOk && Tuning.SlopeRolls)
        {
            Vector3 p = pelvis + Turn(dst.Rotation[H(_pelvisSegment)], 0, 7);
            for (int k = 0; k < 4; k++) p += Turn(dst.Rotation[H(_upperSeg[k])], 7 + k, 8 + k);
            need = MathF.Max(need, Out(p, 1f));
        }
        if (!Tuning.SlopeRolls) need = 0f;
        _bodyLift += Math.Clamp(need - _bodyLift, -most, most);
        float both = MathF.Max(MathF.Min(_getUpLift[0], _getUpLift[1]) * fade, _bodyLift * SmoothStep(rawU / 0.15f) * (1f - SmoothStep((rawU - 0.6f) / 0.3f)));
        if (both > 1e-4f) dst.Position[_rootBoneHandle] = root + new Vector3(0f, both, 0f);
        for (int side = 0; side < 2; side++)
        {
            float rest = _getUpLift[side] * fade - both;   // below zero: the body is up already
            if (rest < 1e-3f) continue;
            var leg = _legs[side];
            Vector3 hip = joints[side * 3], knee = joints[side * 3 + 1], ankle = joints[side * 3 + 2];
            var (knee1, ankle1) = TurnHipRules.SolveTwoBoneLeg(hip, knee, ankle, ankle + new Vector3(0f, rest, 0f), knee + new Vector3(0f, 1f, 0f));
            if (!RigBuild.Finite(knee1) || !RigBuild.Finite(ankle1)) continue;
            dst.Rotation[H(leg.Thigh)] = Quaternion.Normalize(Between(knee - hip, knee1 - hip) * dst.Rotation[H(leg.Thigh)]);
            dst.Rotation[H(leg.Calf)] = Quaternion.Normalize(Between(ankle - knee, ankle1 - knee1) * dst.Rotation[H(leg.Calf)]);
        }
    }

    const float HandMaxLift = 3f, HandLiftSpeed = 40f;
    readonly float[] _handLift = new float[2];
    float _handLiftAt;

    /// <summary>0.22.2: hands the get-up takes through the ground stay on it: the arm bends (they went up to 18 cm in).</summary>
    void LiftGetUpHands(BonePose dst, float rawU)
    {
        if (_getUpT < _handLiftAt) _handLift[0] = _handLift[1] = 0f;
        float most = HandLiftSpeed * Math.Clamp(_getUpT - _handLiftAt, 0f, 0.1f);
        _handLiftAt = _getUpT;
        if (!GetUpGroundLift || !DrawnJoints(dst, dst.Position[_rootBoneHandle])) return;
        FindArms();
        float fade = SmoothStep(rawU / 0.15f);
        for (int side = 0; side < 2; side++)
        {
            var arm = _arms[side];
            if (arm.Thigh < 0 || arm.Calf < 0 || arm.Foot < 0) continue;
            Vector3 shoulder = _drawnJoint[arm.Thigh], elbow = _drawnJoint[arm.Calf], wrist = _drawnJoint[arm.Foot];
            float want = Out(wrist, 0.3f);
            if (want > HandMaxLift) want = 0f;   // over a wall or a step, not in the ground
            _handLift[side] += Math.Clamp(want - _handLift[side], -most, most);
            float up = _handLift[side] * fade;
            if (up < 1e-3f) continue;
            var (elbow1, wrist1) = TurnHipRules.SolveTwoBoneLeg(shoulder, elbow, wrist, wrist + new Vector3(0f, up, 0f), elbow + new Vector3(0f, 1f, 0f));
            if (!RigBuild.Finite(elbow1) || !RigBuild.Finite(wrist1)) continue;
            int upper = _segments[arm.Thigh].SkeletonBoneHandle, fore = _segments[arm.Calf].SkeletonBoneHandle;
            dst.Rotation[upper] = Quaternion.Normalize(Between(elbow - shoulder, elbow1 - shoulder) * dst.Rotation[upper]);
            dst.Rotation[fore] = Quaternion.Normalize(Between(wrist - elbow, wrist1 - elbow1) * dst.Rotation[fore]);
        }
    }

    /// <summary>How far a point this thick is under the ground (0 to the most a body is lifted).</summary>
    float Out(Vector3 p, float thick) => RigBuild.Finite(p) && GroundUnder(p.X, p.Z, out float g) ? Math.Clamp(g + thick - p.Y, 0f, 0.7f * GetUpMaxLift) : 0f;

    /// <summary><see cref="GroundModel"/> that starts higher the further out it looks: a foot well uphill has the ground above the hips.</summary>
    bool GroundUnder(float mx, float mz, out float gy)
    {
        gy = 0f;
        Vector3 w = _rootWorldPos + Vector3.Transform(new Vector3(mx, 0f, mz), _rootWorldRot);
        if (_wall.Found && AtWall > 0f && _wall.Inside(w) is var side && side < 0.3f && side > -_wall.Thick - 2f) w -= _wall.Out * (0.3f - side);   // the ground in front of a low wall, not its top
        float above = 6f + 0.6f * MathF.Min(20f, MathF.Sqrt(mx * mx + mz * mz));
        if (!_world.TryGroundHeight(w.X, w.Z, _rootWorldPos.Y + above, 34f + above, out float hit)) return false;
        gy = hit - _rootWorldPos.Y;
        return float.IsFinite(gy);
    }

    /// <summary>The way from joint <paramref name="from"/> to <paramref name="to"/> when the bone at <paramref name="from"/> has this rotation.</summary>
    Vector3 Turn(Quaternion rot, int from, int to) =>
        Vector3.Transform(_jointPos[to] - _jointPos[from], Quaternion.Normalize(rot * Quaternion.Conjugate(_jointRot[from])));

    static Quaternion Between(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-5f || lb < 1e-5f) return Quaternion.Identity;
        a /= la; b /= lb;
        float d = Vector3.Dot(a, b);
        if (d < -0.9999f) return Quaternion.Identity;
        var c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1f + d));
    }
}
