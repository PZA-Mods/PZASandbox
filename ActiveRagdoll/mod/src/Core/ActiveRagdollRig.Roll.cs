// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.16.0: falls on a slope and beside a drop.
//  - The drawn body may stray further from its character the steeper the ground is, and when the leash does hold it, it stays on the ground
//    there. (It used to be held at 70 cm while the body itself slid on downhill, so it was drawn up to 1.5 m inside a steep hill.)
//  - A body lying on a slope rolls down it like a log: it turns across the hill, tucks the arms in and rolls, slowing before the leash, a
//    wall or a drop. It stands up where it stopped and walks back up to its character with real steps.
//  - A fall beside a drop stays on the ledge (the game has the character standing there): only arms and lower legs may hang over.
using System.Numerics;
using Meitou.Data.Characters;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou.Core;

public sealed partial class ActiveRagdollRig
{
    // ---- the leash -------------------------------------------------------------------------------------------------------------------

    const float LeashSteep = 22f, LeashFromDeg = 14f, LeashToDeg = 34f;
    float _leash = TetherRadius;
    /// <summary>How far a fallen body may stray from its character on ground this steep (world units).</summary>
    public static float LeashFor(float deg) => TetherRadius + (LeashSteep - TetherRadius) * Math.Clamp((deg - LeashFromDeg) / (LeashToDeg - LeashFromDeg), 0f, 1f);

    /// <summary>Keeps a drawn root position (model space) within the leash, on the ground of the place it is moved to.</summary>
    Vector3 OnLeash(Vector3 rootPos)
    {
        float ox = rootPos.X - _animRootPos.X, oz = rootPos.Z - _animRootPos.Z, d = MathF.Sqrt(ox * ox + oz * oz);
        if (d <= _leash) return rootPos;
        float f = _leash / d;
        Vector3 held = new(_animRootPos.X + ox * f, rootPos.Y, _animRootPos.Z + oz * f);
        if (_leash > TetherRadius && GroundUnder(rootPos.X, rootPos.Z, out float g0) && GroundUnder(held.X, held.Z, out float g1)) held.Y += Math.Clamp(g1 - g0, -20f, 20f);
        return held;
    }

    // ---- the lip of a drop -----------------------------------------------------------------------------------------------------------

    const float LipDrop = 12f, LipStep = 2.5f;
    readonly record struct Lip(bool Found, Vector3 Out, float At, float Depth)
    {
        /// <summary>How far a world point is short of the lip (negative: over the drop).</summary>
        public float Inside(Vector3 p) => At - (p.X * Out.X + p.Z * Out.Z);
    }

    Lip _lip;

    /// <summary>
    /// The nearest edge around the character within <paramref name="reach"/>: ground that falls away by more than 1.2 m within a step. Found by
    /// looking along 16 directions; the edge's line goes through the nearest find and its neighbour.
    /// </summary>
    Lip FindLip(float reach)
    {
        Span<Vector3> at = stackalloc Vector3[16]; Span<float> dist = stackalloc float[16], depth = stackalloc float[16];
        Vector3 c = _rootWorldPos;
        if (!_world.TryGroundHeight(c.X, c.Z, c.Y + 6f, 40f, out float home)) return default;
        int best = -1;
        for (int k = 0; k < 16; k++)
        {
            dist[k] = float.MaxValue;
            float a = k * MathF.Tau / 16f, sx = MathF.Sin(a), sz = MathF.Cos(a), g = home, near = 0f;
            for (float r = LipStep; r < reach + LipStep; r += LipStep)
            {
                if (!_world.TryGroundHeight(c.X + sx * r, c.Z + sz * r, g + 5f, 200f, out float next)) break;
                if (g - next < LipDrop) { g = next; near = r; continue; }
                float far = r, below = next;
                for (int i = 0; i < 4; i++)
                {
                    float mid = 0.5f * (near + far);
                    if (_world.TryGroundHeight(c.X + sx * mid, c.Z + sz * mid, g + 5f, 200f, out float gm) && g - gm >= 0.5f * LipDrop) { far = mid; below = gm; } else near = mid;
                }
                dist[k] = near; depth[k] = g - below; at[k] = new Vector3(c.X + sx * near, 0f, c.Z + sz * near);
                if (best < 0 || near < dist[best]) best = k;
                break;
            }
        }
        if (best < 0) return default;
        float ba = best * MathF.Tau / 16f;
        Vector3 to = new(MathF.Sin(ba), 0f, MathF.Cos(ba)), normal = to;
        int l = (best + 15) % 16, rr = (best + 1) % 16, other = dist[l] <= dist[rr] ? l : rr;
        if (dist[other] < float.MaxValue)
        {
            Vector3 along = at[other] - at[best];
            if (along.LengthSquared() > 0.04f)
            {
                Vector3 n = Vector3.Normalize(new Vector3(along.Z, 0f, -along.X));
                if (Vector3.Dot(n, to) < 0f) n = -n;
                if (Vector3.Dot(n, to) > 0.7f) normal = n;   // a corner or a broken reading keeps the plain direction
            }
        }
        return new Lip(true, normal, at[best].X * normal.X + at[best].Z * normal.Z, depth[best]);
    }

    /// <summary>Falls kept from going over a ledge, all rigs.</summary>
    public static long TotalLedgeFalls;
    bool _ledgeHeld;

    /// <summary>At the start of a fall: how steep it is here, and where the ground ends.</summary>
    void PlanGround()
    {
        if (_rolling) SlickLimbs(false);
        _rolling = _rollDone = false; _rollT = 0f; _rollEnd = 0f; _rollLook = 0f; _slopeDeg = 0f; _ledgeHeld = false; _backLen = 0f;
        if (Tuning.SlopeRolls && _world.TryGroundSurface(_rootWorldPos.X, _rootWorldPos.Z, _rootWorldPos.Y + 6f, 40f, out _, out var n)) SlopeStumbleRules.MeasureSlope(n, out _slopeDeg, out _);
        _leash = LeashFor(_slopeDeg);
        _lip = Tuning.EdgeTeeter ? FindLip(_leash + 9f) : default;
    }

    const float LeashGive = 4f;

    /// <summary>The trunk, head and thighs of a falling body stay on the ledge; a body on a slope stops at its leash.</summary>
    void KeepOnGround(float dt)
    {
        var sim = _world.Simulation;
        if (_lip.Found)
        {
            Vector3 push = default;
            foreach (var seg in _segments)
            {
                if (seg.Spec.Region is BodyRegion.LeftArm or BodyRegion.RightArm || seg.Spec.BoneName.EndsWith("Calf", StringComparison.Ordinal) || seg.Spec.BoneName.EndsWith("Foot", StringComparison.Ordinal)) continue;
                var body = sim.Bodies.GetBodyReference(seg.Body);
                float inside = _lip.Inside(body.Pose.Position) - seg.Radius, v = Vector3.Dot(body.Velocity.Linear, _lip.Out);
                // Slows down on the way to the lip and comes back from over it; never faster than a shove.
                float most = inside > 0f ? inside * 7f : MathF.Max(-12f, inside * 7f);
                if (v <= most) continue;
                body.Velocity.Linear += _lip.Out * (most - v); push = _lip.Out;
            }
            if (push != default && !_ledgeHeld && _timeInState > 0.15f)
            {
                _ledgeHeld = true; TotalLedgeFalls++;
                Ev($"{Id} falls beside a drop of {_lip.Depth / 10f:0.0} m: kept on the ledge");
            }
        }
        if (_pelvisSegment < 0) return;
        var pelvis = sim.Bodies.GetBodyReference(_segments[_pelvisSegment].Body);
        Vector3 off = (pelvis.Pose.Position - _rootWorldPos) with { Y = 0f };
        float d = off.Length();
        bool flat = _leash <= TetherRadius;   // 0.22.2: on flatter ground too (a body slid 90 cm past it): slows down over the first 40 cm past it
        if (d < (flat ? 1f : 0.8f) * _leash || d < 1e-3f) return;
        off /= d;
        float outMost = flat ? MathF.Max(0f, (_leash + LeashGive - d) * 5f) : MathF.Max(-6f, (_leash - d) * 5f);
        foreach (var seg in _segments)
        {
            var body = sim.Bodies.GetBodyReference(seg.Body);
            float v = Vector3.Dot(body.Velocity.Linear, off);
            if (v > outMost) body.Velocity.Linear += off * (outMost - v);
        }
    }

    // ---- the roll --------------------------------------------------------------------------------------------------------------------

    public const float RollFromDeg = 16f;
    const float RollStopDeg = 9f, RollLeast = 4.5f, RollFastest = 26f, RollBrake = 45f, RollRadius = 2.0f, RollGrip = 11f, RollMaxSeconds = 2.2f, RollRestSeconds = 0.35f, RollStartBy = 1.0f;
    /// <summary>Rolls begun, and rolls that did not start for lack of room, all rigs.</summary>
    public static long TotalRolls, TotalRollsNoRoom;
    bool _rolling, _rollDone;
    float _slopeDeg, _rollT, _rollEnd, _rollRoom, _rollSpeed, _rollStuck, _rollLook, _rollWay;
    /// <summary>Rolling down a slope now.</summary>
    public bool Rolling => Mode == ActiveRagdollMode.BalanceLoss && _rolling;

    void UpdateRoll(float dt)
    {
        if (_rollDone || !Tuning.SlopeRolls || _pelvisSegment < 0) return;
        if (!TryGetMomentum(out Vector3 com, out Vector3 vel)) return;
        if (!_world.TryGroundSurface(com.X, com.Z, com.Y + 3f, 20f, out float gy, out Vector3 n) || !SlopeStumbleRules.MeasureSlope(n, out float deg, out Vector3 down)) { if (_rolling) EndRoll("no ground"); return; }
        Vector3 along = down - n * Vector3.Dot(down, n);   // down the hill, along its surface
        if (along.LengthSquared() < 1e-4f) return;
        along = Vector3.Normalize(along);

        if (!_rolling)
        {
            if (_slopeDeg < RollFromDeg) { _rollDone = true; return; }
            if (_timeInState < 0.35f || (_rollLook -= dt) > 0f) return;
            _rollLook = 0.05f;
            float high = (com.Y - gy) * n.Y;
            if (high > 4.2f && _timeInState < RollStartBy) return;   // still on the way down
            if (high > 4.2f || deg < RollFromDeg || _wallSlumpT > 0f) { _rollDone = true; return; }
            _rollRoom = RoomBelow(com, n, along);
            if (_rollRoom < RollLeast) { _rollDone = true; TotalRollsNoRoom++; Ev($"{Id} lies on a {deg:0} deg slope: no room to roll ({_rollRoom / 10f:0.0} m)"); return; }
            _rolling = true; _rollT = 0f; _rollWay = 0f; _rollStuck = 0f;
            _rollSpeed = Math.Clamp(Vector3.Dot(vel, along), 3f, 14f);
            _curlWanted = false; SlickLimbs(true);
            TotalRolls++;
            Ev($"{Id} rolls down a {deg:0} deg slope, {_rollRoom / 10f:0.0} m of room");
        }

        _rollT += dt;
        float gone = MathF.Max(0f, Vector3.Dot(vel, along)) * dt;
        _rollWay += gone; _rollRoom -= gone;
        _rollStuck = Vector3.Dot(vel, along) < 1.5f ? _rollStuck + dt : 0f;
        if (_rollRoom < 0.4f || _rollT > RollMaxSeconds || _rollStuck > 0.45f || deg < RollStopDeg && _rollSpeed < 4f) { EndRoll(_rollStuck > 0.45f ? "stuck" : _rollRoom < 0.4f ? "end of the room" : deg < RollStopDeg ? "flat ground" : "time"); return; }

        // A log's own acceleration on this slope (two thirds of the pull along it), slowed in time for the end of the room, and on the flat.
        float pull = -_world.GravityY * MathF.Sin(deg * MathF.PI / 180f) * 0.5f;
        _rollSpeed = MathF.Min(RollFastest, _rollSpeed + (deg < RollStopDeg ? -30f : pull) * dt);
        _rollSpeed = Math.Clamp(_rollSpeed, 0f, MathF.Sqrt(2f * RollBrake * MathF.Max(0f, _rollRoom)));

        var sim = _world.Simulation;
        Vector3 across = Vector3.Cross(n, along);
        Vector3 turn = across * (_rollSpeed / RollRadius);
        // The body turns across the hill, whichever way is nearer.
        Vector3 spine = JointWorld(_segments[_chestSegment >= 0 ? _chestSegment : 0]) - JointWorld(_segments[_pelvisSegment]);
        spine -= n * Vector3.Dot(spine, n);
        if (spine.LengthSquared() > 0.25f)
        {
            spine = Vector3.Normalize(spine);
            Vector3 goal = Vector3.Dot(spine, across) >= 0f ? across : -across;
            float off = MathF.Atan2(Vector3.Dot(Vector3.Cross(spine, goal), n), Vector3.Dot(spine, goal));
            turn += n * Math.Clamp(off * 6f, -5f, 5f);
        }
        float take = (1f - MathF.Exp(-RollGrip * dt)) * SmoothStep(_rollT / 0.25f);
        float high1 = (com.Y - gy) * n.Y;
        float normal = MathF.Min(Vector3.Dot(vel, n), 2f) - MathF.Max(0f, high1 - 2.6f) * 7f;   // it stays down: a log, not a somersault
        foreach (var seg in _segments)
        {
            var body = sim.Bodies.GetBodyReference(seg.Body);
            Vector3 want = along * _rollSpeed + n * normal + Vector3.Cross(turn, body.Pose.Position - com);
            float share = seg.Spec.Region is BodyRegion.LeftArm or BodyRegion.RightArm or BodyRegion.LeftLeg or BodyRegion.RightLeg ? 0.3f * take : take;   // limbs trail
            body.Velocity.Linear += (want - body.Velocity.Linear) * share;
            body.Velocity.Angular += (turn - body.Velocity.Angular) * (share == take ? share : 0.2f * share);   // the joints stay free to straighten
        }

        // A log: arms folded in over the chest, chin down, legs nearly together with loose knees.
        float w = SmoothStep(_rollT / 0.3f);
        FindArms(); FindLegs();
        Turn("Bip01 Spine1", 0.12f * w, 0.55f * w); Turn("Bip01 Spine2", 0.12f * w, 0.55f * w);
        Turn("Bip01 Neck", 0.22f * w, 0.6f * w); Turn("Bip01 Head", 0.22f * w, 0.6f * w);
        if (_chestSegment >= 0)
            for (int a = 0; a < 2; a++)
            {
                if (_arms[a].Thigh < 0) continue;
                float s = a == 0 ? 1f : -1f;
                Reach(_arms[a], _segments[_chestSegment].TargetModelPosition + new Vector3(-0.5f * s, 0.6f * s, 1.5f), w, new Vector3(1.2f * s, -1.5f, 1f));
                Tone(_arms[a].Thigh, 0.7f * w, 0f); Tone(_arms[a].Calf, 0.7f * w, 0f);
            }
        for (int s = 0; s < 2; s++)
        {
            if (!LegOk(s)) continue;
            Vector3 hip = _segments[_legs[s].Thigh].TargetJointPosition;
            Reach(_legs[s], hip + new Vector3(s == 0 ? -0.2f : 0.2f, -7.0f, s == 0 ? 0.6f : 1.4f), w, new Vector3(0f, 0f, 3f));
            Tone(_legs[s].Thigh, 0.9f * w, 0f); Tone(_legs[s].Calf, 0.85f * w, 0f);
        }
    }

    void SlickLimbs(bool on)
    {
        foreach (var seg in _segments)
            if (seg.Spec.Region is BodyRegion.LeftArm or BodyRegion.RightArm or BodyRegion.LeftLeg or BodyRegion.RightLeg) _world.GetTag(seg.Body).Slick = on;
    }

    void EndRoll(string why)
    {
        _rolling = false; _rollDone = true; _rollEnd = _timeInState; SlickLimbs(false);
        Ev($"{Id} stops rolling after {_rollWay / 10f:0.0} m, {_rollT:0.00} s ({why})");
    }

    /// <summary>How far a body can roll from here: to its leash, a wall, or ground that falls away.</summary>
    float RoomBelow(Vector3 com, Vector3 n, Vector3 along)
    {
        Vector2 o = new(com.X - _rootWorldPos.X, com.Z - _rootWorldPos.Z), d = new(along.X, along.Z);
        float r = _leash * 0.9f, dd = d.LengthSquared(), od = Vector2.Dot(o, d), c = o.LengthSquared() - r * r, disc = od * od - dd * c;
        if (dd < 1e-4f || disc <= 0f) return 0f;
        float room = MathF.Max(0f, (-od + MathF.Sqrt(disc)) / dd);
        if (_lip.Found && Vector3.Dot(along, _lip.Out) is > 0.05f and var toLip) room = MathF.Min(room, (_lip.Inside(com) - 2.5f) / toLip);
        if (_world.TryRaycast(com + n * 1.2f, along, room + 3f, out Vector3 hit, out Vector3 wall) && Vector3.Dot(wall, n) < 0.85f) room = MathF.Min(room, Vector3.Distance(hit, com) - 3f);
        for (float s = 2f; s < room; s += 2f)
        {
            Vector3 p = com + along * s;
            if (!_world.TryGroundHeight(p.X, p.Z, p.Y + 4f, 40f, out float g) || (p.Y - g) - (com.Y - _world.GroundOr(com, com.Y)) > 6f) return s - 2f;
        }
        return room;
    }

    // ---- the walk back ---------------------------------------------------------------------------------------------------------------

    // The get-up brings the body GetUpCarry nearer to its character while it rises; what is left of the way it walks.
    const float GetUpCarry = 5f, WalkSpeed = 13f, WalkStride = 3.2f, WalkLift = 1.1f;
    float _backLen, _walkX; Vector3 _backOut;   // world direction from the character to where the body stood up
    int _walkLead;
    /// <summary>Bodies that walked back to their character after a roll, all rigs.</summary>
    public static long TotalWalkBacks;
    /// <summary>Walking back to its character after a fall further down.</summary>
    public bool WalkingBack => Mode == ActiveRagdollMode.GettingUp && _backLen > 0f && _getUpT >= _getUpDuration;

    void PlanWalkBack()
    {
        _backLen = 0f; _walkX = 0f;
        Vector3 off = (_snapRootPos - _animRootPos) with { Y = 0f };
        float d = off.Length();
        if (d <= TetherRadius + 0.05f || !_solesOk || !_jointsSeen || !RigBuild.Finite(off)) return;
        _backLen = d - GetUpCarry;
        _backOut = Vector3.Transform(off / d, _rootWorldRot) with { Y = 0f };
        _backOut = Vector3.Normalize(_backOut);
        TotalWalkBacks++;
        Ev($"{Id} gets up {d / 10f:0.0} m from its character and walks the last {_backLen / 10f:0.0} m");
    }

    /// <summary>True once the body is back with its character.</summary>
    bool WalkedBack(float dt)
    {
        if (_backLen <= 0f) return true;
        float left = _backLen - _walkX, speed = WalkSpeed * (_ownMove ? 1.8f : 1f);
        speed = MathF.Min(speed, MathF.Min(3f + _walkX * 6f, 3f + left * 6f));
        _walkX += speed * dt;
        if (_walkX < _backLen) return false;
        _backLen = 0f;
        return true;
    }

    /// <summary>How far the noted ground is back under the pose (see <see cref="GroundBack"/>): for a body that walks back, only as it arrives.</summary>
    public float GetUpForGround => _backLen <= 0f ? GetUpProgress : MathF.Min(GetUpProgress, 0.6f) + (WalkingBack ? 0.4f * SmoothStep((_walkX - (_backLen - 5f)) / 5f) : 0f);

    Vector3 BackOffset(float walked) => Vector3.Transform(_backOut, Quaternion.Conjugate(_rootWorldRot)) * (_backLen - walked);

    /// <summary>Where each ankle is on the way back (model space): planted, or swinging to its next place; on the ground there.</summary>
    void WalkFeet(Span<Vector3> feet, out float hips)
    {
        int steps = Math.Max(2, (int)MathF.Ceiling(_backLen / WalkStride));
        float each = _backLen / steps;
        float back = GroundBack(GetUpForGround);
        Span<float> shift = stackalloc float[2];
        for (int side = 0; side < 2; side++)
        {
            float at = 0f, lift = 0f;
            for (int j = side == _walkLead ? 0 : 1; j < steps; j += 2)
            {
                float u = (_walkX - j * each) / each;
                if (u <= 0f) break;
                float to = j >= steps - 2 ? _backLen : MathF.Min(_backLen, (j + 1.5f) * each);
                if (u >= 1f) { at = to; continue; }
                at += (to - at) * SmoothStep(u); lift = WalkLift * MathF.Sin(MathF.PI * u);
            }
            Vector3 stand = _jointPos[3 + side * 3], foot = stand + BackOffset(at);
            float under = 0f, held = 0f;
            if (GroundUnder(foot.X, foot.Z, out float g)) under = g;
            if (GroundUnder(stand.X, stand.Z, out float g0)) held = Math.Clamp(g0, -MaxNotedOffset, MaxNotedOffset);
            shift[side] = under - back * held;
            feet[side] = foot + new Vector3(0f, shift[side] + lift, 0f);
        }
        hips = MathF.Min(shift[0], shift[1]);
    }

    /// <summary>The get-up's legs come over to the walk as it stands up, then take the steps.</summary>
    void WalkLegs(BonePose dst, float rawU, ReadOnlySpan<Vector3> feet)
    {
        float w = SmoothStep((rawU - 0.6f) / 0.4f);
        if (w <= 0f) return;
        int H(int seg) => _segments[seg].SkeletonBoneHandle;
        float lean = 0.16f * MathF.Sin(MathF.PI * Math.Clamp(_walkX / MathF.Max(0.1f, _backLen), 0f, 1f));
        if (lean > 1e-3f)
        {
            Vector3 way = -Vector3.Transform(_backOut, Quaternion.Conjugate(_rootWorldRot));
            var q = Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(Vector3.UnitY, way)), lean);
            foreach (var seg in _segments) if (seg.Spec.UpperBody && dst.Set[seg.SkeletonBoneHandle]) dst.Rotation[seg.SkeletonBoneHandle] = Quaternion.Normalize(q * dst.Rotation[seg.SkeletonBoneHandle]);
        }
        Vector3 pelvis = dst.Position[_rootBoneHandle] + (_jointPos[0] - _animRootPos);
        for (int side = 0; side < 2; side++)
        {
            int j = 1 + side * 3; var leg = _legs[side];
            Vector3 hip = pelvis + Turn(dst.Rotation[H(_pelvisSegment)], 0, j), knee = hip + Turn(dst.Rotation[H(leg.Thigh)], j, j + 1), ankle = knee + Turn(dst.Rotation[H(leg.Calf)], j + 1, j + 2);
            var (knee1, ankle1) = TurnHipRules.SolveTwoBoneLeg(hip, knee, ankle, Vector3.Lerp(ankle, feet[side], w), knee + new Vector3(0f, 0f, 3.5f));
            if (!RigBuild.Finite(knee1) || !RigBuild.Finite(ankle1)) continue;
            dst.Rotation[H(leg.Thigh)] = Quaternion.Normalize(Between(knee - hip, knee1 - hip) * dst.Rotation[H(leg.Thigh)]);
            dst.Rotation[H(leg.Calf)] = Quaternion.Normalize(Between(ankle - knee, ankle1 - knee1) * dst.Rotation[H(leg.Calf)]);
        }
    }

    /// <summary>A get-up that is cut short goes on from the drawn body: the physics one is already back with the character.</summary>
    void CatchUpBodies()
    {
        BodiesFromGetUp();
        if (Mode != ActiveRagdollMode.GettingUp || _backLen <= 0f || _pelvisSegment < 0) return;
        Vector3 drawn = _rootWorldPos + Vector3.Transform(_animRootPos + _drawnRootShift - _rootBoneOffsetToPelvis, _rootWorldRot);
        Vector3 move = drawn - JointWorld(_segments[_pelvisSegment]);
        if (!RigBuild.Finite(move) || move.LengthSquared() > 40f * 40f) return;
        foreach (var seg in _segments)
        {
            var body = _world.Simulation.Bodies.GetBodyReference(seg.Body);
            body.Pose.Position += move;
            body.UpdateBounds();
        }
        _backLen = 0f;
    }
}
