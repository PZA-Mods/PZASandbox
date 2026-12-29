// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.19.0: falls over a low wall, a fence, a crate or a table (30 cm to 1.2 m high).
//  - The body folds over it at the hips and hangs there: trunk and arms down the far side, legs down this side. The game has the character
//    standing on this side, so the hips never go across (they did, and the get-up then came back straight through the wall).
//  - From there it pushes itself up: hands on the top, feet back under it one after the other, the trunk last. No roll on the floor.
//  - A body that slid off on this side gets up as on open ground, kept out of the wall.
using System.Numerics;
using Meitou.Data.Characters;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou.Core;

public sealed partial class ActiveRagdollRig
{
    public const float WallLeast = 3f, WallMost = 12f;
    const float WallReach = 9f, WallHeadroom = 4f, WallUpSeconds = 1.25f, WallSitMost = 7f;
    /// <summary>Falls with a low wall in the way, bodies that hung over it, and get-ups off its top, all rigs.</summary>
    public static long TotalWallFalls, TotalWallHangs, TotalWallGetUps;

    /// <summary>A low wall in the way of a fall. Out points at it, level; Near is its near face along Out; Top a world height.</summary>
    readonly record struct LowWall(bool Found, Vector3 Out, float Near, float Top, float Thick, float Ground)
    {
        /// <summary>How far a world point is on this side of the wall's face (negative: over or behind it).</summary>
        public float Inside(Vector3 p) => Near - (p.X * Out.X + p.Z * Out.Z);
        public float High => Top - Ground;
    }

    LowWall _wall;
    /// <summary>0.22.2: the face of a wall too high to fold over. A fall leaves it alone, the get-up keeps hips and legs out of it.</summary>
    LowWall _face;
    Vector3 _wallFrom;   // where the character stood
    bool _wallUp, _wallBackward;
    float _hangT, _wallLeftHand = 1f;
    /// <summary>Hanging over a low wall now.</summary>
    public bool HangingOverWall => Mode == ActiveRagdollMode.BalanceLoss && _hangT > 0f;

    /// <summary>At the start of a fall: is there a low wall where the blow sends the body?</summary>
    void PlanWall()
    {
        // Knocked back while it still hangs over a wall: that wall is still there, whichever way the new blow goes.
        bool still = Tuning.WallFalls && AtWall > 0f && TrunkOverWall();
        _wallUp = false; _hangT = 0f;
        if (still) return;
        _wall = default; _face = default;
        if (!Tuning.WallFalls || SecondsSinceHit > 0.6f) return;
        Vector3 way = LastHitDirection with { Y = 0f };
        if (way.LengthSquared() < 1e-3f || !RigBuild.Finite(way)) return;
        _wall = FindLowWall(Vector3.Normalize(way));
        _wallFrom = _rootWorldPos;
        if (!_wall.Found) { _face = FindFace(Vector3.Normalize(way)); return; }
        _wallBackward = Vector3.Dot(Vector3.Transform(Vector3.UnitZ, _rootWorldRot), _wall.Out) < -0.3f;
        // A parapet: the trunk may hang out over the drop, the wall holds the hips.
        if (_lip.Found && Vector3.Dot(_lip.Out, _wall.Out) > 0.7f && _lip.At > _wall.Near - 1f) _lip = default;
        TotalWallFalls++;
        Ev($"{Id} falls against a low wall {_wall.Inside(_rootWorldPos) / 10f:0.0} m ahead, {_wall.High / 10f:0.0} m high, {_wall.Thick / 10f:0.0} m thick{(_wallBackward ? ", backward" : "")}");
    }

    /// <summary>A flat, upright face in the way from shin to chest height and an arm's width to both sides.</summary>
    LowWall FindFace(Vector3 way)
    {
        Vector3 c = _rootWorldPos;
        if (!_world.TryGroundHeight(c.X, c.Z, c.Y + 3f, 10f, out float ground)) return default;
        if (!_world.TryRaycast(new Vector3(c.X, ground + 2.8f, c.Z), way, WallReach, out var hit, out var n) || MathF.Abs(n.Y) > 0.2f) return default;
        Vector3 into = -Vector3.Normalize(n with { Y = 0f }), along = new(into.Z, 0f, -into.X);
        if (Vector3.Dot(into, way) < 0.5f) return default;
        float near = hit.X * into.X + hit.Z * into.Z;
        foreach (var (side, h) in (ReadOnlySpan<(float, float)>)[(-1.6f, 2.8f), (1.6f, 2.8f), (0f, 1.5f), (0f, 10f)])
            if (!_world.TryRaycast(new Vector3(c.X, ground + h, c.Z) + along * side, into, WallReach + 2f, out var p, out _) || MathF.Abs(p.X * into.X + p.Z * into.Z - near) > 0.5f) return default;
        return new LowWall(true, into, near, ground + WallMost, 1f, ground);
    }

    LowWall FindLowWall(Vector3 way)
    {
        Vector3 c = _rootWorldPos;
        if (!_world.TryGroundHeight(c.X, c.Z, c.Y + 3f, 10f, out float ground)) return default;
        float best = float.MaxValue; Vector3 at = default, face = default;
        foreach (float h in (ReadOnlySpan<float>)[1.5f, 2.8f, 5f, 8f])   // a fence may have gaps
            if (_world.TryRaycast(new Vector3(c.X, ground + h, c.Z), way, WallReach, out var hit, out var n) && MathF.Abs(n.Y) < 0.35f && Vector3.Distance(hit with { Y = 0f }, c with { Y = 0f }) is var d && d < best - 0.2f)
            { best = d; at = hit; face = n; }
        if (best == float.MaxValue) return default;
        Vector3 into = -Vector3.Normalize(face with { Y = 0f });
        if (Vector3.Dot(into, way) < 0.5f) return default;   // a glancing blow slides along it
        float near = at.X * into.X + at.Z * into.Z;

        // The top, right behind the face, at three places along it: a post is not a wall.
        Vector3 along = new(into.Z, 0f, -into.X);
        float top = float.MinValue;
        for (int k = -1; k <= 1; k++)
        {
            Vector3 p = at + into * 0.4f + along * (k * 1.6f);
            if (!_world.TryGroundHeight(p.X, p.Z, ground + WallMost + WallHeadroom, WallMost + WallHeadroom + 5f, out float y)) return default;
            if (y - ground is < WallLeast or > WallMost || k > -1 && MathF.Abs(y - top) > 1f) return default;
            top = MathF.Max(top, y);
        }
        // Room for the trunk over it, and how thick it is. Ground that goes on rising is a stair or a hill.
        if (_world.TryRaycast(new Vector3(c.X, top + 1.8f, c.Z), way, best + 6f, out _, out _)) return default;
        float thick = 0.8f;
        for (; thick < 10f; thick += 0.8f)
        {
            Vector3 p = at + into * thick;
            if (!_world.TryGroundHeight(p.X, p.Z, top + WallHeadroom, WallMost + 40f, out float y) || y < top - 1.5f) break;
            if (y > top + 1f) return default;
        }
        return new LowWall(true, into, near, top, thick, ground);
    }

    /// <summary>Holds the hips and legs of a falling body on this side of the wall.</summary>
    void KeepAtWall()
    {
        if (!_wall.Found) return;
        FindLegs();
        var sim = _world.Simulation;
        void Hold(int i, float room, float share)
        {
            if (i < 0) return;
            var body = sim.Bodies.GetBodyReference(_segments[i].Body);
            float inside = _wall.Inside(body.Pose.Position) - room, v = Vector3.Dot(body.Velocity.Linear, _wall.Out);
            float most = inside > 0f ? inside * 9f : MathF.Max(-14f, inside * 9f);
            if (v > most) body.Velocity.Linear += _wall.Out * ((most - v) * share);
        }
        bool sits = _wallBackward && _wall.High <= WallSitMost;   // backward over something seat high: the hips land on its edge
        float seat = sits ? MathF.Min(0.8f, _wall.Thick * 0.3f) : 0f;
        if (_pelvisSegment >= 0) Hold(_pelvisSegment, sits ? -seat : 0.9f, 1f);
        // 0.22.2: once the hips are over the edge the trunk goes no further either; it pulled them across a knee-high wall.
        if (_pelvisSegment >= 0 && _wall.Inside(sim.Bodies.GetBodyReference(_segments[_pelvisSegment].Body).Pose.Position) + seat is var over && over < 0f)
            foreach (var seg in _segments)
            {
                if (seg.Spec.Region is not (BodyRegion.LowerSpine or BodyRegion.UpperSpine)) continue;
                var body = sim.Bodies.GetBodyReference(seg.Body);
                float v = Vector3.Dot(body.Velocity.Linear, _wall.Out);
                float back = MathF.Max(-8f, over * 5f);   // and it comes back with them
                if (v > back) body.Velocity.Linear += _wall.Out * (back - v);
            }
        for (int s = 0; s < 2; s++)
            if (LegOk(s)) { Hold(_legs[s].Thigh, sits ? 0.2f : _segments[_legs[s].Thigh].Radius, 1f); Hold(_legs[s].Calf, _segments[_legs[s].Calf].Radius, 1f); Hold(_legs[s].Foot, _segments[_legs[s].Foot].Radius, 1f); }
    }

    bool TrunkOverWall()
    {
        if (!_wall.Found || _chestSegment < 0) return false;
        Vector3 chest = _world.Simulation.Bodies.GetBodyReference(_segments[_chestSegment].Body).Pose.Position;
        return _wall.Inside(chest) < 0.8f && chest.Y > _wall.Top - 2.5f;
    }

    /// <summary>While the trunk hangs over the wall: the legs hang down on this side instead of kicking up or curling.</summary>
    void UpdateHang(float dt)
    {
        if (!_wall.Found) return;
        if (!TrunkOverWall()) { _hangT = MathF.Max(0f, _hangT - dt * 2f); return; }
        if (_hangT <= 0f) { TotalWallHangs++; Ev($"{Id} hangs over the wall"); }
        _hangT = MathF.Min(1f, _hangT + dt);
        _curlWanted = false;
        FindLegs();
        if (_pelvisSegment < 0) return;
        float w = SmoothStep(_hangT / 0.2f);
        var sim = _world.Simulation;
        var pelvis = _segments[_pelvisSegment];
        var hips = sim.Bodies.GetBodyReference(pelvis.Body);
        // The joints only know the angle to the hips, so "down" is turned into the hips' own space.
        Quaternion back = Quaternion.Conjugate(_rootWorldRot);
        Quaternion toTarget = Quaternion.Normalize(pelvis.TargetModelRotation * Quaternion.Conjugate(Quaternion.Normalize(back * hips.Pose.Orientation)));
        for (int s = 0; s < 2; s++)
        {
            if (!LegOk(s)) continue;
            Vector3 hip = _segments[_legs[s].Thigh].TargetJointPosition;
            float down = Math.Clamp(JointWorld(_segments[_legs[s].Thigh]).Y - _wall.Ground - 0.8f, 3f, 8.2f);
            Vector3 foot = Vector3.Transform(new Vector3(0f, -down, 0f) - _wall.Out * (s == 0 ? 1.6f : 2.4f), back), knee = Vector3.Transform(_wallBackward ? new Vector3(0f, 1f, 0f) - _wall.Out : new Vector3(0f, -1f, 0f), back);
            Reach(_legs[s], hip + Vector3.Transform(foot, toTarget), w, Vector3.Transform(knee, toTarget) * 3f);
            Tone(_legs[s].Thigh, 0.75f * w, 0f); Tone(_legs[s].Calf, 0.7f * w, 0f);
            // Legs thrown up by the trunk's swing lose their speed before they are over the hips.
            foreach (int i in (ReadOnlySpan<int>)[_legs[s].Calf, _legs[s].Foot])
            {
                var b = sim.Bodies.GetBodyReference(_segments[i].Body);
                float most = MathF.Max(0f, hips.Pose.Position.Y - 1.5f - b.Pose.Position.Y) * 6f;
                if (b.Velocity.Linear.Y > most) b.Velocity.Linear.Y = most;
            }
        }
    }

    // ---- up again --------------------------------------------------------------------------------------------------------------------

    /// <summary>At the start of a get-up: off the wall's top, or from the ground beside it?</summary>
    void PlanWallGetUp(bool fromCollapse)
    {
        _wallUp = _wall.Found && _backLen <= 0f && TrunkOverWall();
        if (!_wallUp) return;
        _getUpDuration = MathF.Max(_getUpDuration, WallUpSeconds * MathF.Max(0.5f, Tuning.GetUpSeconds / 0.75f));
        TotalWallGetUps++; _wallLimbAt = -1f;
        // Which hand goes to which side, for the whole get-up.
        FindArms();
        Vector3 side = new(_wall.Out.Z, 0f, -_wall.Out.X);
        _wallLeftHand = _arms[0].Thigh < 0 || _arms[1].Thigh < 0 || Vector3.Dot(JointWorld(_segments[_arms[0].Thigh]) - JointWorld(_segments[_arms[1].Thigh]), side) >= 0f ? 1f : -1f;
        Ev($"{Id} pushes itself up off the wall");
    }

    Vector3[] _wallJoint = [];

    /// <summary>Where every body's joint is in a written pose (model space).</summary>
    void PoseJoints(BonePose dst)
    {
        if (_wallJoint.Length != _segments.Count) _wallJoint = new Vector3[_segments.Count];
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            if (seg.ParentIndex < 0)
            {
                // The hips' body begins at a thigh, the hips' bone does not: it turns about the bone.
                Vector3 bone = _animRootPos - _rootBoneOffsetToPelvis;
                _wallJoint[i] = dst.Position[_rootBoneHandle] - _rootBoneOffsetToPelvis + Vector3.Transform(seg.AnimJoint - bone, Quaternion.Normalize(dst.Rotation[seg.SkeletonBoneHandle] * seg.Cap * Quaternion.Conjugate(seg.AnimRotation)));
                continue;
            }
            var up = _segments[seg.ParentIndex];
            _wallJoint[i] = _wallJoint[seg.ParentIndex] + Vector3.Transform(seg.AnimJoint - up.AnimJoint, Quaternion.Normalize(dst.Rotation[up.SkeletonBoneHandle] * up.Cap * Quaternion.Conjugate(up.AnimRotation)));
        }
    }

    void SolveLimb(BonePose dst, Leg limb, Vector3 goal, Vector3 bend)
    {
        Vector3 a = _wallJoint[limb.Thigh], b = _wallJoint[limb.Calf], c = _wallJoint[limb.Foot];
        var (b1, c1) = TurnHipRules.SolveTwoBoneLeg(a, b, c, goal, b + bend);
        if (!RigBuild.Finite(b1) || !RigBuild.Finite(c1)) return;
        int h0 = _segments[limb.Thigh].SkeletonBoneHandle, h1 = _segments[limb.Calf].SkeletonBoneHandle;
        dst.Rotation[h0] = Quaternion.Normalize(Between(b - a, b1 - a) * dst.Rotation[h0]);
        dst.Rotation[h1] = Quaternion.Normalize(Between(c - b, c1 - b1) * dst.Rotation[h1]);
    }

    /// <summary>Moves a written pose back until hips and knees are out of the wall.</summary>
    void PushOutOfWall(BonePose dst, float rawU)
    {
        LowWall wall = _wall.Found ? _wall : _face;
        float fade = SmoothStep(rawU / 0.12f) * (1f - SmoothStep((rawU - 0.85f) / 0.15f)) * StillNear(wall);
        if (fade <= 0f || !wall.Found) return;
        PoseJoints(dst);
        float deep = 0f;
        void Look(int i, float room) { if (i >= 0) deep = MathF.Max(deep, room - wall.Inside(World(_wallJoint[i]))); }
        Look(_pelvisSegment, 0.9f);
        for (int s = 0; s < 2; s++) if (LegOk(s)) { Look(_legs[s].Thigh, 0.7f); Look(_legs[s].Calf, 0.6f); Look(_legs[s].Foot, 0.6f); }
        if (deep <= 0f) return;
        dst.Position[_rootBoneHandle] -= Vector3.Transform(wall.Out, Quaternion.Conjugate(_rootWorldRot)) * (MathF.Min(deep, 8f) * fade);
    }

    /// <summary>1 while the character stands where it fell, down to 0 once the game has moved it away from the wall.</summary>
    float AtWall => StillNear(_wall);
    float StillNear(LowWall wall) => !wall.Found ? 0f : 1f - SmoothStep((((_rootWorldPos - _wallFrom) with { Y = 0f }).Length() - 2f) / 3f);

    Vector3 World(Vector3 model) => _rootWorldPos + Vector3.Transform(model, _rootWorldRot);
    Vector3 Model(Vector3 world) => Vector3.Transform(world - _rootWorldPos, Quaternion.Conjugate(_rootWorldRot));

    /// <summary>From hanging over the wall to standing in front of it.</summary>
    void WriteWallGetUp(BonePose dst, float rawU)
    {
        if (_rootBoneHandle < 0 || _rootBoneHandle >= dst.Set.Length) return;
        FindArms(); FindLegs();
        // Where the feet were, from the pose the get-up began with.
        for (int pass = 0; pass < 2; pass++)
        {
            float hips = pass == 0 ? 0f : SmoothStep((rawU - 0.05f) / 0.85f), rise = pass == 0 ? 0f : SmoothStep((rawU - 0.02f) / 0.80f);
            for (int i = 0; i < _segments.Count; i++)
            {
                var seg = _segments[i]; int h = seg.SkeletonBoneHandle;
                if (h < 0 || h >= dst.Set.Length) return;
                Quaternion anim = _getUpAnimSeen && i < _getUpAnimPrev.Length ? _getUpAnimPrev[i] : Quaternion.Normalize(seg.AnimRotation * Quaternion.Conjugate(seg.Cap));
                Quaternion snap = i < _snapBoneRot.Length ? _snapBoneRot[i] : anim;
                float at = pass == 0 ? 0f : seg.Spec.Region switch
                {
                    BodyRegion.Head => SmoothStep((rawU - 0.10f) / 0.75f),
                    BodyRegion.UpperSpine or BodyRegion.LowerSpine => SmoothStep((rawU - 0.08f) / 0.87f),
                    BodyRegion.LeftArm or BodyRegion.RightArm => SmoothStep((rawU - 0.15f) / 0.80f),
                    BodyRegion.Pelvis => SmoothStep((rawU - 0.05f) / 0.80f),
                    _ => SmoothStep(rawU / 0.7f),
                };
                dst.Set[h] = true; dst.Rotation[h] = SlerpKept(snap, anim, at);
            }
            dst.Set[_rootBoneHandle] = true; dst.Rotation[_rootBoneHandle] = _rootBoneRot;
            dst.Position[_rootBoneHandle] = new Vector3(_snapRootPos.X + (_animRootPos.X - _snapRootPos.X) * hips, _snapRootPos.Y + (_animRootPos.Y - _snapRootPos.Y) * rise, _snapRootPos.Z + (_animRootPos.Z - _snapRootPos.Z) * hips);
            if (pass == 1) break;
            PoseJoints(dst);
            for (int s = 0; s < 2; s++) if (LegOk(s)) _wallFoot[s] = _wallJoint[_legs[s].Foot];
        }
        Quaternion[] legsAsWritten = _wallLeg;
        for (int k = 0; k < 4; k++) if (LegOk(k / 2)) legsAsWritten[k] = dst.Rotation[_segments[k % 2 == 0 ? _legs[k / 2].Thigh : _legs[k / 2].Calf].SkeletonBoneHandle];
        // The knees move as the feet are placed, and a trunk moved back may meet the wall: a few rounds, so that they are out of the wall as well.
        for (int pass = 0; pass < 3; pass++)
        {
            LiftOverWall(dst, rawU);
            PushOutOfWall(dst, rawU);
            for (int k = 0; k < 4; k++) if (LegOk(k / 2)) dst.Rotation[_segments[k % 2 == 0 ? _legs[k / 2].Thigh : _legs[k / 2].Calf].SkeletonBoneHandle] = legsAsWritten[k];
            PlaceWallFeet(dst, rawU);
        }
        PoseJoints(dst);
        // The hands press on the top while the trunk comes up.
        float handW = SmoothStep((rawU - 0.02f) / 0.2f) * (1f - SmoothStep((rawU - 0.48f) / 0.32f)) * AtWall;
        Vector3 away = -Vector3.Transform(_wall.Out, Quaternion.Conjugate(_rootWorldRot)), side = new(_wall.Out.Z, 0f, -_wall.Out.X);
        float mid = Vector3.Dot(_rootWorldPos, side);
        for (int a = 0; a < 2; a++)
        {
            if (_arms[a].Thigh < 0 || _arms[a].Calf < 0 || _arms[a].Foot < 0) continue;
            float s = a == 0 ? _wallLeftHand : -_wallLeftHand;
            Vector3 on = side * (mid + s * 2.3f) + _wall.Out * (_wall.Near + MathF.Min(1.0f, _wall.Thick * 0.5f)) + new Vector3(0f, _wall.Top + 0.5f, 0f);
            if (handW > 1e-3f) SolveLimb(dst, _arms[a], Vector3.Lerp(_wallJoint[_arms[a].Foot], Model(on), handW), (away * 1.2f + new Vector3(0f, 0.8f, 0f)) * handW);
        }
        SlowLimbs(dst);
        NoteGetUpDrawn(dst);
    }
    Quaternion[] _getUpDrawn = [];
    bool _getUpShown;

    /// <summary>Notes the get-up pose as drawn, for a get-up that is cut short.</summary>
    void NoteGetUpDrawn(BonePose dst)
    {
        foreach (var seg in _segments) if (seg.SkeletonBoneHandle < 0 || seg.SkeletonBoneHandle >= dst.Set.Length || !dst.Set[seg.SkeletonBoneHandle]) return;
        PoseJoints(dst);
        if (_getUpDrawn.Length != _segments.Count) _getUpDrawn = new Quaternion[_segments.Count];
        for (int i = 0; i < _segments.Count; i++) _getUpDrawn[i] = dst.Rotation[_segments[i].SkeletonBoneHandle];
        _getUpShown = true;
    }

    /// <summary>A get-up that is cut short goes on from the drawn body: the physics one only roughly made those moves.</summary>
    void BodiesFromGetUp()
    {
        if (!_getUpShown || Mode != ActiveRagdollMode.GettingUp || _getUpDrawn.Length != _segments.Count) return;
        _getUpShown = false;
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            Quaternion turn = Quaternion.Normalize(_getUpDrawn[i] * seg.Cap), world = Quaternion.Normalize(_rootWorldRot * turn);
            Vector3 at = World(_wallJoint[i] + Vector3.Transform(seg.AnimPosition - seg.AnimJoint, Quaternion.Normalize(turn * Quaternion.Conjugate(seg.AnimRotation))));
            if (!RigBuild.Finite(at) || !RigBuild.Finite(world)) return;
            var body = _world.Simulation.Bodies.GetBodyReference(seg.Body);
            body.Pose.Position = at; body.Pose.Orientation = world;
            body.UpdateBounds();
        }
    }
    readonly Quaternion[] _wallLeg = new Quaternion[4];

    /// <summary>A trunk that hung low behind the wall comes up over it, not through it.</summary>
    void LiftOverWall(BonePose dst, float rawU)
    {
        PoseJoints(dst);
        float lift = 0f;
        for (int i = 0; i < _segments.Count; i++)
        {
            if (!_segments[i].Spec.UpperBody || _segments[i].Spec.Region is BodyRegion.LeftArm or BodyRegion.RightArm) continue;
            Vector3 joint = World(_wallJoint[i]), parent = _segments[i].ParentIndex is >= 0 and var up ? World(_wallJoint[up]) : joint;
            for (int k = 1; k <= 4; k++)
            {
                Vector3 p = Vector3.Lerp(parent, joint, k / 4f); float behind = -_wall.Inside(p);
                if (behind > 0f) lift = MathF.Max(lift, (_wall.Top + 0.7f - p.Y) * SmoothStep(behind / 0.5f) * SmoothStep((_wall.Thick + 1.5f - behind) / 1.5f));
            }
        }
        dst.Position[_rootBoneHandle] += new Vector3(0f, MathF.Min(lift, 6f) * SmoothStep(rawU / 0.06f) * (1f - SmoothStep((rawU - 0.7f) / 0.3f)) * AtWall, 0f);
    }

    void PlaceWallFeet(BonePose dst, float rawU)
    {
        PoseJoints(dst);
        Vector3 away = -Vector3.Transform(_wall.Out, Quaternion.Conjugate(_rootWorldRot));
        float end = 1f - SmoothStep((rawU - 0.85f) / 0.15f), legW = SmoothStep(rawU / 0.12f) * end;   // the pose itself is right at the end
        for (int s = 0; s < 2; s++)
        {
            if (!LegOk(s)) continue;
            bool lead = (s == 0) == (_getUpRollSign >= 0f);
            float x = Math.Clamp((rawU - (lead ? 0.04f : 0.34f)) / 0.38f, 0f, 1f);
            Vector3 stand = _segments[_legs[s].Foot].AnimJoint, from = _wallFoot[s];
            Vector3 goal = Vector3.Lerp(from, stand, SmoothStep(x)) + new Vector3(0f, 0.9f * MathF.Sin(MathF.PI * x), 0f);
            if (World(goal) is var g && _wall.Inside(g) is var inside && inside < 0.6f) goal += away * (MathF.Min(8f, 0.6f - inside) * AtWall * end);
            SolveLimb(dst, _legs[s], Vector3.Lerp(_wallJoint[_legs[s].Foot], goal, legW), (new Vector3(s == 0 ? 0.5f : -0.5f, 0f, 1.5f) + away) * legW);
        }
    }
    readonly Vector3[] _wallFoot = new Vector3[2];

    /// <summary>A limb that has to come round does so at a limb's speed: the reach alone could throw it across in one frame.</summary>
    void SlowLimbs(BonePose dst)
    {
        const float fastest = 11f;   // radians a second
        bool first = _wallLimbAt < 0f || _getUpT < _wallLimbAt;
        float most = first ? 0f : fastest * Math.Clamp(_getUpT - _wallLimbAt, 0f, 0.1f);
        _wallLimbAt = _getUpT;
        for (int a = 0; a < 4; a++)
            for (int k = 0; k < 3; k++)
            {
                var limb = a < 2 ? _arms[a] : _legs[a - 2];
                int seg = k switch { 0 => limb.Thigh, 1 => limb.Calf, _ => limb.Foot };
                if (seg < 0) continue;
                int h = _segments[seg].SkeletonBoneHandle;
                ref var was = ref _wallLimb[a * 3 + k];
                if (first) was = _snapBoneRot[seg];
                Quaternion to = dst.Rotation[h];
                float angle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(was, to)), 0f, 1f));
                was = angle <= most || angle < 1e-4f ? to : Quaternion.Normalize(Quaternion.Slerp(was, to, most / angle));
                dst.Rotation[h] = was;
            }
    }
    readonly Quaternion[] _wallLimb = new Quaternion[12];
    float _wallLimbAt = -1f;
}
