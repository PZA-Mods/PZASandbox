// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.15.0: a fall through the air that another mod drives (ActiveRagdollApi.Fall): it moves the character, the rig shows the body.
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Constraints;
using Meitou.Data.Characters;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou.Core;

public sealed partial class ActiveRagdollRig
{
    /// <summary>A fall nobody ended is given up after this long, or once the character has stood still in it for a moment.</summary>
    public const float MaxAirSeconds = 6f;
    const float AirStillSpeed = 5f, AirStillSeconds = 0.4f, AirReadySeconds = 0.35f, AirDropSpeed = 120f;
    public static long TotalFalls, TotalFallsGivenUp;

    /// <summary>The caller reports a landing a frame or more before the drawn character is down there: the body still goes along that long.</summary>
    const float AirCarrySeconds = 0.2f;
    /// <summary>After a touch-down no part may be under the floor it passed through (<see cref="KeepAboveGround"/>).</summary>
    const float AirGuardSeconds = 0.6f;
    float _airT, _airStillT, _airReady, _airCarry, _airGuard, _airDrop;
    /// <summary>
    /// A body that left a fall with its own speed is drawn where it is in the world this long, not where it is from its character: the character
    /// is drawn a picture further on than the one the body was reckoned from, at 16 m/s half a metre lower.
    /// </summary>
    const float AirDropSeconds = 0.5f;
    /// <summary>The character's last move before it let go is still to be made: the body was drawn there already.</summary>
    bool _airLastMove;
    /// <summary>The character's place the published pose is measured from, while the body falls by itself; null at all other times.</summary>
    public Vector3? FallsFrom => _airDrop > 0f ? _rootWorldPos : null;
    /// <summary>The bone the drawn body hangs on (-1: none).</summary>
    public int RootBoneHandle => _rootBoneHandle;
    Vector3 _airVel, _airMoved, _airFrom;
    Quaternion _airTurn = Quaternion.Identity;
    float[] _airMuscle = [];

    /// <summary>Another mod moves this character through the air.</summary>
    public bool Airborne => Mode == ActiveRagdollMode.Airborne;
    /// <summary>How fast the character moves in a fall, measured from its own position (world units/s).</summary>
    public Vector3 AirVelocity => _airVel;
    /// <summary>0..1: the legs reach for ground that is near.</summary>
    public float AirReady => Airborne ? _airReady : 0f;

    /// <summary>
    /// The body falls with its character from now on. It is simulated in the character's own moving frame: every body is carried along with the
    /// root (<see cref="CarryAirborne"/>), so nothing lags behind or shakes however fast the caller moves it, and the caller's own gravity is
    /// the only one there is. <paramref name="whole"/>: the rig was built from the drawn pose, so all of it shows at once.
    /// </summary>
    public bool StartFall(Vector3 velocity, bool whole)
    {
        if (!_world.EnterMutation()) return false;
        try
        {
            if (_disposed || _segments.Count == 0 || _pelvisSegment < 0 || !RigBuild.Finite(velocity) || Mode == ActiveRagdollMode.GuidedCollapse) return false;
            if (Airborne) return true;
            bool full = whole || Mode is ActiveRagdollMode.BalanceLoss or ActiveRagdollMode.GettingUp || Landing || Kneeling;
            if (Kneeling) EndKneel();
            StandDownReflexes();
            _landT = -1f;
            Mode = ActiveRagdollMode.Airborne;
            _timeInState = _airT = _airStillT = _airReady = 0f;
            _airVel = velocity; _airMoved = default;
            CreatePelvisSupport();
            PassThroughWalls(true);
            var sim = _world.Simulation;
            foreach (var seg in _segments) sim.Awakener.AwakenBody(seg.Body);
            var hips = sim.Bodies.GetBodyReference(_segments[_pelvisSegment].Body).Pose;
            _airFrom = hips.Position - _rootWorldPos; _airTurn = hips.Orientation;
            if (_airMuscle.Length != _segments.Count) _airMuscle = new float[_segments.Count];
            for (int i = 0; i < _segments.Count; i++) _airMuscle[i] = _segments[i].MuscleHealth;
            _blendWeight = whole ? 1f : MathF.Max(_blendWeight, 0.15f);
            _fullBodyWeight = full ? 1f : 0f;
            TotalFalls++;
            Ev($"{Id} falls through the air at {velocity.Length() / 10f:0.0} m/s ({(whole ? "from the pose on screen" : "from the animation")})");
            return true;
        }
        finally { _world.ExitMutation(); }
    }

    /// <summary>The fall is over without a landing: the body settles back into the animation.</summary>
    public bool EndFall(string why)
    {
        if (!Airborne || !_world.EnterMutation()) return false;
        try
        {
            Ev($"{Id} fall over after {_airT:0.00} s: {why}");
            ApplyLandingCore(ChosenLanding.Plan(new Vector3(0f, -1f, 0f), 1f, LandingTier.Absorb));   // the softest dip: legs and hips blend back too
            return true;
        }
        finally { _world.ExitMutation(); }
    }

    /// <summary>The fall ends flat on the ground: the body keeps (a share of) its speed and tumbles; the usual fall and get-up follow.</summary>
    public bool CrashFall()
    {
        if (!Airborne || !_world.EnterMutation()) return false;
        try { LeaveAirWithSpeed(); PassThroughWalls(false); _airGuard = AirGuardSeconds; EnterBalanceLoss(); return true; }
        finally { _world.ExitMutation(); }
    }

    /// <summary>
    /// From the character's moving frame back into the world's: the bodies get the speed they were carried at (capped, so no body passes a floor) and
    /// are carried only to where they were last drawn. (Before 0.22.1 a hard landing did both: the body came down twice as fast and was drawn up to 65 cm in the ground,
    /// and a knock-out that began there jumped: issue 3.)
    /// </summary>
    void LeaveAirWithSpeed()
    {
        float speed = _airVel.Length();
        Vector3 v = speed > AirDropSpeed ? _airVel * (AirDropSpeed / speed) : _airVel;
        if (!RigBuild.Finite(v)) return;
        _airCarry = 0f; _airDrop = AirDropSeconds; _airLastMove = true;
        foreach (var seg in _segments) _world.Simulation.Bodies.GetBodyReference(seg.Body).Velocity.Linear += v;
    }

    void PassThroughWalls(bool on)
    {
        foreach (var seg in _segments) _world.GetTag(seg.Body).NoStatic = on;
    }

    /// <summary>Touch-down: on its feet again, the pins taking hold little by little from wherever the fall left the body.</summary>
    void LandFromAir()
    {
        PassThroughWalls(false);
        _airCarry = AirCarrySeconds; _airGuard = AirGuardSeconds;
        Mode = ActiveRagdollMode.StandingHitReaction;
        _timeInState = 0f; _hipShiftW = 0f;
        foreach (var seg in _segments) seg.Pin = MathF.Min(seg.Pin, 0.15f);
    }

    /// <summary>The character moved: its body goes with it (called with the new root before any target is worked out).</summary>
    void CarryAirborne(Vector3 newRoot)
    {
        Vector3 move = newRoot - _rootWorldPos;
        if (move.LengthSquared() < 1e-12f || !_world.EnterMutation()) return;
        try
        {
            foreach (var seg in _segments)
            {
                var body = _world.Simulation.Bodies.GetBodyReference(seg.Body);
                body.Pose.Position += move;
                body.UpdateBounds();
            }
            _airMoved += move;
        }
        finally { _world.ExitMutation(); }
    }

    /// <summary>
    /// A body that came down through the floor (nothing stopped it in the air, and the last of the fall still carries it) goes back on top of it:
    /// the solver alone frees a limb too slowly from under a whole body's weight.
    /// </summary>
    void KeepAboveGround()
    {
        var sim = _world.Simulation;
        foreach (var seg in _segments)
        {
            var body = sim.Bodies.GetBodyReference(seg.Body);
            var at = body.Pose.Position;
            float half = 0.5f * MathF.Max(0f, seg.Length - 2f * seg.Radius) * MathF.Abs(Vector3.Transform(Vector3.UnitY, body.Pose.Orientation).Y);
            if (!_world.TryGroundHeight(at.X, at.Z, MathF.Max(at.Y, _rootWorldPos.Y) + 5f, 30f, out float ground)) continue;
            float under = ground + seg.Radius + half - at.Y;
            if (under < 0.15f || under > 12f) continue;
            body.Pose.Position.Y += under;
            body.Velocity.Linear.Y = MathF.Max(0f, body.Velocity.Linear.Y);
            body.UpdateBounds();
        }
    }

    Vector3[] _drawnJoint = [];

    /// <summary>
    /// How far the drawn body has to go up to stand on the ground after a hard landing. The bodies' joints give under the shock (hips 5 units up on legs
    /// of 8), the drawn bones do not: drawn at the hips' height the feet were 26 cm in the floor. As a whole, so the knees still fold as they do.
    /// </summary>
    float DrawnLift(BonePose pose, Vector3 rootPos)
    {
        if (!DrawnJoints(pose, rootPos)) return 0f;
        float lift = 0f;
        foreach (var joint in _drawnJoint)
        {
            var w = _rootWorldPos + Vector3.Transform(joint, _rootWorldRot);
            if (!RigBuild.Finite(w) || !_world.TryGroundHeight(w.X, w.Z, MathF.Max(w.Y, _rootWorldPos.Y) + 5f, 30f, out float ground)) continue;
            float under = ground + DrawnClear - w.Y;
            if (under < 12f) lift = MathF.Max(lift, under);
        }
        return lift * Math.Clamp(_airDrop / 0.2f, 0f, 1f);
    }

    /// <summary>Where every segment's joint is drawn with this pose (model space), into <see cref="_drawnJoint"/>.</summary>
    bool DrawnJoints(BonePose pose, Vector3 rootPos)
    {
        if (_pelvisSegment < 0) return false;
        if (_drawnJoint.Length != _segments.Count) _drawnJoint = new Vector3[_segments.Count];
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            if (seg.ParentIndex < 0 || i == _pelvisSegment) _drawnJoint[i] = rootPos - _rootBoneOffsetToPelvis;
            else
            {
                var parent = _segments[seg.ParentIndex];   // a parent always comes before its children
                int h = parent.SkeletonBoneHandle;
                if (h < 0 || h >= pose.Set.Length || !pose.Set[h]) return false;
                var local = Vector3.Transform(seg.AnimJoint - parent.AnimJoint, Quaternion.Conjugate(parent.AnimRotation));
                _drawnJoint[i] = _drawnJoint[seg.ParentIndex] + Vector3.Transform(local, Quaternion.Normalize(pose.Rotation[h] * parent.Cap));
            }
        }
        return true;
    }

    /// <summary>A joint's least height above the ground when drawn after a hard landing.</summary>
    const float DrawnClear = 0.2f;

    void UpdateAir(float dt)
    {
        FindArms(); FindLegs();
        var sim = _world.Simulation;
        _airT += dt;
        _airVel = Vector3.Lerp(_airVel, _airMoved / dt, 0.2f); _airMoved = default;
        float down = Math.Clamp(-_airVel.Y, 0f, 250f);

        _airStillT = _airVel.LengthSquared() < AirStillSpeed * AirStillSpeed ? _airStillT + dt : 0f;
        if (_airT > MaxAirSeconds || _airStillT > AirStillSeconds)
        {
            TotalFallsGivenUp++;
            EndFall(_airT > MaxAirSeconds ? "nobody ended it" : "the character stands still");
            return;
        }

        // Ground close below: the legs stretch for it.
        bool near = down > 1f && _world.TryGroundHeight(_rootWorldPos.X, _rootWorldPos.Z, _rootWorldPos.Y + 3f, 3f + down * AirReadySeconds, out _);
        _airReady = Math.Clamp(_airReady + (near ? dt : -dt) / 0.22f, 0f, 1f);
        float ready = SmoothStep(_airReady), air = SmoothStep(_airT / 0.35f) * (1f - ready);

        // Arms circle out to the sides, each at its own beat; legs tread; the back gives a little.
        float beat = (CharacterKey & 7L) * 0.8f;
        for (int side = 0; side < 2; side++)
        {
            float s = side == 0 ? 1f : -1f;
            var arm = _arms[side];
            if (arm.Thigh >= 0 && arm.Calf >= 0 && arm.Foot >= 0)
            {
                Vector3 shoulder = _segments[arm.Thigh].TargetJointPosition;
                float l = Vector3.Distance(shoulder, _segments[arm.Calf].TargetJointPosition) + Vector3.Distance(_segments[arm.Calf].TargetJointPosition, _segments[arm.Foot].TargetJointPosition);
                float a = beat + _airT * (side == 0 ? 8.2f : 7.4f) + side * 2.4f;
                Reach(arm, shoulder + new Vector3(s * 0.72f, 0.22f + 0.34f * MathF.Sin(a), 0.18f + 0.34f * MathF.Cos(a)) * l, 0.9f * air, new Vector3(s, -1f, -0.6f));
                if (ready > 0f) Reach(arm, shoulder + new Vector3(s * 0.55f, -0.25f, 0.45f) * l, 0.6f * ready, new Vector3(s, -1f, -0.6f));
            }
            if (!LegOk(side)) continue;
            var leg = _legs[side];
            Vector3 hip = _segments[leg.Thigh].TargetJointPosition;
            float ll = Vector3.Distance(hip, _segments[leg.Calf].TargetJointPosition) + Vector3.Distance(_segments[leg.Calf].TargetJointPosition, _segments[leg.Foot].TargetJointPosition);
            float b = beat * 1.7f + _airT * 6.6f + side * MathF.PI;
            Reach(leg, hip + new Vector3(s * 0.12f, -0.80f + 0.10f * MathF.Cos(b), 0.10f + 0.24f * MathF.Sin(b)) * ll, 0.85f * air, new Vector3(0f, 0.3f, 3f));
        }
        Turn("Bip01 Spine1", -0.10f * air, 0f);
        Turn("Bip01 Neck", 0.22f * MathF.Max(air, 0.5f * ready), 0f);   // looks down at where it is going

        // Slack enough to trail behind the fall; the legs firm up for the ground. A hit's weakness wears off as it does standing.
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            _airMuscle[i] = MathF.Min(1f, MathF.Min(_airMuscle[i], seg.MuscleHealth < 0.3f ? seg.MuscleHealth : 1f) + dt * 1.5f);
            float tone = seg.Spec.Region is BodyRegion.LeftArm or BodyRegion.RightArm ? 0.55f : seg.Spec.Region is BodyRegion.LeftLeg or BodyRegion.RightLeg ? 0.55f + 0.35f * ready : 0.7f;
            seg.MuscleHealth = MathF.Min(_airMuscle[i], tone);

            var body = sim.Bodies.GetBodyReference(seg.Body);
            float trail = seg.Spec.BoneName switch
            {
                var n when n.EndsWith("Hand", StringComparison.Ordinal) => 0.8f, var n when n.EndsWith("Forearm", StringComparison.Ordinal) => 0.6f,
                var n when n.EndsWith("UpperArm", StringComparison.Ordinal) => 0.3f, var n when n.EndsWith("Foot", StringComparison.Ordinal) => 0.35f,
                var n when n.EndsWith("Calf", StringComparison.Ordinal) => 0.25f, _ => 0f,
            };
            float slow = MathF.Exp(-2.5f * dt);
            body.Velocity.Linear = body.Velocity.Linear * slow + new Vector3(0f, (trail * down * (1f - ready) - _world.GravityY) * dt, 0f);   // no weight in a fall, only the air
            body.Velocity.Angular *= slow;
        }

        // The hips ease from where the wall had them to where the animation has them, a little on their back, and sway.
        var hips = _segments[_pelvisSegment];
        float home = SmoothStep(_airT / 0.45f);
        Vector3 at = _rootWorldPos + Vector3.Lerp(_airFrom, Vector3.Transform(hips.TargetModelPosition, _rootWorldRot), home);
        Quaternion lean = Quaternion.CreateFromAxisAngle(Vector3.UnitX, (-0.20f + 0.10f * MathF.Sin(beat + _airT * 3.1f)) * air)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.16f * MathF.Sin(beat * 2f + _airT * 2.3f) * air);
        Quaternion turn = Quaternion.Normalize(Quaternion.Slerp(_airTurn, Quaternion.Normalize(_rootWorldRot * lean * hips.TargetModelRotation), home));
        if (_pelvisLinearSupport.HasValue && _pelvisAngularSupport.HasValue && RigBuild.Finite(at) && RigBuild.Finite(turn))
        {
            sim.Solver.ApplyDescription(_pelvisLinearSupport.Value, new OneBodyLinearServo
            {
                LocalOffset = Vector3.Zero, Target = at,
                ServoSettings = new ServoSettings(maximumSpeed: 60f, baseSpeed: 0f, maximumForce: 18000f), SpringSettings = new SpringSettings(5f, 1f),
            });
            sim.Solver.ApplyDescription(_pelvisAngularSupport.Value, new OneBodyAngularServo
            {
                TargetOrientation = turn,
                ServoSettings = new ServoSettings(maximumSpeed: 30f, baseSpeed: 0f, maximumForce: 14000f), SpringSettings = new SpringSettings(3f + 3f * ready, 1f),
            });
        }
        _blendWeight = MathF.Min(1f, _blendWeight + dt * 8.5f);
        _fullBodyWeight = MathF.Min(1f, _fullBodyWeight + dt * 10f);
    }

    /// <summary>What a standing body was busy with ends (a guard, a flinch, a step).</summary>
    void StandDownReflexes()
    {
        _guardUp = false; _guardT = 0f; _flinchT = 0f;
        _slopeStumble.Active = false;
        _load = 0f; _supportScale = 1f; _excursionTime = 0f; _stepLeg = -1; _stepW = 0f; _hipShiftW = 0f; _struckLeg = -1; _seqActive = false;
    }
}
