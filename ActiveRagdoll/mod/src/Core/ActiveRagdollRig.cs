// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// Per-character active ragdoll inside ActiveRagdollWorld:
// - Master-Slave AngularServo pose tracking (EggyStudio/Unity.Humanoid.ActiveRagdoll pattern)
// - Hit-aware muscle weakening & exponential recovery (limbs/torso yield along blow, then recover)
// - Pelvis standing support (OneBodyLinearServo + OneBodyAngularServo) for conscious hit reactions
// - Tier-faded Guided Collapse (knees buckle -> spine slumps -> arms follow) on KO/incapacitation
// - Smooth BonePose.Weight envelope for pop-free entry and exit

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.Constraints;
using Meitou.Data.Characters;

using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou.Core;

public enum ActiveRagdollMode
{
    /// <summary>Conscious standing character: pelvis stabilized to navmesh root, upper body physically reactive.</summary>
    StandingHitReaction,
    /// <summary>KO / incapacitation: standing support released, knees buckle first, then spine/arms fade out.</summary>
    GuidedCollapse,
    /// <summary>Pushed too far from the animation (0.4.0): the muscles let go and the body falls, tethered to the real character; it gets up after <c>FallSeconds</c>.</summary>
    BalanceLoss,
    /// <summary>0.10.0: orientation-aware pose-snapshot recovery from a fall or collapse back to the live animation without root/leg snapping.</summary>
    GettingUp,
    /// <summary>0.15.0: another mod moves the character through the air and this body falls with it (see ActiveRagdollRig.Air.cs).</summary>
    Airborne,
}

/// <summary>Tuning parameters for active ragdoll reactions.</summary>
public sealed class ActiveRagdollTuning
{
    public float HitImpulseScale { get; set; } = 1.0f;
    public float MuscleStiffnessScale { get; set; } = 2.0f;
    public float RecoverySeconds { get; set; } = 0.65f;
    public float FadeOutSeconds { get; set; } = 0.30f;
    /// <summary>Per-limb muscle weight (strength toward the animation): torso (pelvis and spine), head and neck, arms, legs. 1 = as built.</summary>
    public float TorsoMuscle { get; set; } = 1f;
    public float HeadMuscle { get; set; } = 1f;
    public float ArmMuscle { get; set; } = 1f;
    public float LegMuscle { get; set; } = 1f;
    /// <summary>How hard each body is pulled to the animated POSITION (PuppetMaster's pin weight): 0 = free, 1 = as built, up to 3.</summary>
    public float PinStrengthScale { get; set; } = 1f;
    public float CollapseDurationSeconds { get; set; } = 1.40f;
    /// <summary>How far (world units, 10 = 1 m) the centre of mass may stray past the animated feet before the balance is lost, once the body has been hit hard.</summary>
    public float BalanceThreshold { get; set; } = 4f;
    /// <summary>How long a balance-loss fall lasts before the character recovers (seconds).</summary>
    public float FallSeconds { get; set; } = 1.3f;
    /// <summary>How long the pose-snapshot procedural get-up transition takes (seconds).</summary>
    public float GetUpSeconds { get; set; } = 0.75f;
    /// <summary>In a balance-loss fall the arms reach for where the body will land instead of going limp.</summary>
    public bool ArmBracing { get; set; } = true;
    /// <summary>0.11.0 (opt-in): use a loaded PZASMP01 policy at 30 Hz during BalanceLoss instead of the procedural fall/brace servos.</summary>
    public bool UseSmpPolicy { get; set; } = false;
    /// <summary>0.12.0: head guard, curling up on the ground, dropping to the knees.</summary>
    public bool SelfProtection { get; set; } = true;
    /// <summary>0.13.0: a heavy hit knocks a worn-down character over (off here so a bare rig falls by its balance alone; the mod's setting is on).</summary>
    public bool HeavyHitFalls { get; set; }
    /// <summary>0.21.0: the game decides who is knocked over (real knockdowns); the picture shows those falls and starts none of its own from a hit.</summary>
    public bool GameFalls { get; set; }
    /// <summary>0.16.0: a fallen body rolls down a slope and walks back up.</summary>
    public bool SlopeRolls { get; set; } = true;
    /// <summary>0.16.0: a character pushed toward a drop teeters at the edge, and a fall there stays on the ledge.</summary>
    public bool EdgeTeeter { get; set; } = true;
    /// <summary>0.19.0: a fall against a low wall folds over it and pushes up off it.</summary>
    public bool WallFalls { get; set; } = true;
}

/// <summary>One character's active ragdoll instance inside a shared <see cref="ActiveRagdollWorld"/>.</summary>
/// <summary>
/// What a rig is built from: the real skeleton's data and the character's animated pose now (0.2.0). Positions and rotations are model space,
/// by bone handle: <c>Rest*</c> is the skeleton's own rest pose (constant per skeleton and body shape), <c>Pose*</c> the animation this frame.
/// </summary>
public sealed class RigBuild
{
    public required IReadOnlyDictionary<string, int> BoneMap;
    public required int[] Parent;
    public required Quaternion[] RestRot;
    public required Vector3[] RestPos;
    public required Quaternion[] PoseRot;
    public required Vector3[] PosePos;
    public required Vector3 RootWorldPos;
    public required Quaternion RootWorldRot;
    /// <summary>Per-race biomechanical multipliers (mass, capsule bulk, servo force, balance threshold).</summary>
    public HumanoidRaceProfile RaceProfile = HumanoidRaceProfile.Default;
    public int BoneCount => PoseRot.Length;

    /// <summary>True when every array has the skeleton's size and every number is finite (Bepu corrupts memory on NaN).</summary>
    public bool IsValid()
    {
        int n = PoseRot.Length;
        if (n == 0 || PosePos.Length != n || RestRot.Length != n || RestPos.Length != n || Parent.Length != n) return false;
        if (!Finite(RootWorldPos) || !Finite(RootWorldRot)) return false;
        for (int i = 0; i < n; i++)
            if (!Finite(PosePos[i]) || !Finite(PoseRot[i]) || !Finite(RestPos[i]) || !Finite(RestRot[i])) return false;
        return true;
    }

    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    internal static bool Finite(Quaternion q) => float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W)
                                                  && q.LengthSquared() > 1e-6f;
}

public sealed partial class ActiveRagdollRig : IDisposable
{
    sealed class SegmentRuntime
    {
        public required RigSegmentSpec Spec;
        public int Index;
        public int ParentIndex;
        public int SkeletonBoneHandle;
        public BodyHandle Body;
        public TypedIndex Shape;
        public ConstraintHandle? BallSocket;
        public ConstraintHandle? SwingLimit;
        /// <summary>A knee's stop and hinge: it bends backward only, not to the front or a side (0.22.2).</summary>
        public ConstraintHandle? KneeStop, KneeHinge;
        public ConstraintHandle? TwistLimit;
        public ConstraintHandle? AngularServo;
        public float MuscleHealth = 1f; // 0 = limp, 1 = full base servo strength
        /// <summary>The pull to the animated position (0 = free, 1 = full), weakened by hits, recovered over time.</summary>
        public float Pin = 1f;
        public float PinBase;
        public ConstraintHandle? PinServo;
        /// <summary>The capsule's orientation in model space the animation asks for now (bone rotation x <see cref="Cap"/>).</summary>
        public Quaternion TargetModelRotation = Quaternion.Identity;
        /// <summary>The capsule centre in model space the animation asks for now.</summary>
        public Vector3 TargetModelPosition;
        /// <summary>The joint (bone origin) in model space the animation asks for now (debug ghost lines).</summary>
        public Vector3 TargetJointPosition;
        /// <summary>0.11.0: the animation's own targets, before any reflex; every fixed step starts from these.</summary>
        public Quaternion AnimRotation = Quaternion.Identity;
        public Vector3 AnimPosition, AnimJoint;
        /// <summary>Bone frame to capsule frame: the capsule's Y axis runs along the bone, joint to joint.</summary>
        public Quaternion Cap = Quaternion.Identity;
        /// <summary>The capsule's size (Kenshi units).</summary>
        public float Radius, Length;
        /// <summary>The bone this segment ends at (-1: a free end).</summary>
        public int EndHandle = -1;
        /// <summary>Capsule centre and joint, in the bone's rest pose (to turn the body's pose back into the bone's).</summary>
        public Vector3 BoneOriginInBody;
    }

    readonly ActiveRagdollWorld _world;
    readonly int _rigId;
    readonly List<SegmentRuntime> _segments = [];
    readonly Dictionary<string, int> _byName = new(StringComparer.OrdinalIgnoreCase);
    readonly int _rootHandle;
    readonly int _boneCount;
    Vector3 _rootBoneOffsetToPelvis;   // animated Bip01 position minus the pelvis joint (model space)
    Vector3 _animRootPos;              // animated Bip01 position this frame (model space)
    int _rootBoneHandle = -1, _pelvisSegment = -1, _chestSegment = -1;
    Quaternion _rootBoneRot = Quaternion.Identity;
    Vector3 _restChestFwdLocal = Vector3.UnitZ; // chest +Z (forward) in rest body frame, to detect face-up vs face-down

    // 0.10.0 / 0.12.0: smooth full-body entry blend & contact-driven roll + half-kneel push-up get-up
    float _fullBodyWeight;             // 0 = upper-body only, 1 = full-body (legs + root) physics
    float _getUpT;                     // seconds elapsed in GettingUp
    float _getUpDuration = 0.75f;
    bool _getUpFromCollapse;
    bool _getUpFaceUp;
    float _getUpRollSign = 1f;         // +1 = roll over left shoulder / left lead knee, -1 = right
    float _getUpGroundYModel;          // ground Y at settled pelvis in model space (keeps Stage 1-2 strictly grounded on slopes)
    Quaternion[] _snapBoneRot = [];    // model-space bone rotations captured when GettingUp begins
    Vector3 _snapRootPos;              // model-space Bip01 root position captured when GettingUp begins
    /// <summary>0.12.0: total mid-get-up knockdowns caused by hitting a rising character.</summary>
    public static long TotalGetUpInterrupts;

    /// <summary>0.11.0: optional shared immutable SMP policy (null when none loaded).</summary>
    public SmpPolicy? SmpPolicy { get; set; }
    /// <summary>0.12.0: optional shared immutable PD-spring mocap clip bank (prone get-up, roll recovery, pivot/strafe).</summary>
    public PdClipBank? ClipBank { get; set; }
    /// <summary>Number of PD-clip frames sampled on this rig (diagnostics &amp; offline checks).</summary>
    public long PdClipSamples { get; private set; }
    Quaternion[]? _clipSample;
    float _pivotPhase;
    /// <summary>Number of 30 Hz SMP policy evaluations run on this rig (diagnostics &amp; offline checks).</summary>
    public long SmpEvalCount { get; private set; }
    int _smpStep;
    float[]? _smpObs, _smpAct, _smpScratch;

    /// <summary>True when the current (or last) get-up started from a face-up (supine) lie; false when face-down (prone).</summary>
    public bool GetUpFaceUp => _getUpFaceUp;
    /// <summary>Roll &amp; lead-knee side (+1 left, -1 right) chosen from the settled torso tilt.</summary>
    public float GetUpRollSign => _getUpRollSign;
    /// <summary>Progress 0..1 through the current GettingUp transition (0 when not getting up).</summary>
    public float GetUpProgress => Mode == ActiveRagdollMode.GettingUp ? Math.Clamp(_getUpT / MathF.Max(0.1f, _getUpDuration), 0f, 1f) : 0f;
    /// <summary>Current contact-driven get-up stage: 0 = none, 1 = roll/plant, 2 = push-up/half-kneel, 3 = lunge rise, 4 = settle.</summary>
    public int GetUpStage => Mode != ActiveRagdollMode.GettingUp ? 0 : GetUpProgress switch { < 0.28f => 1, < 0.56f => 2, < 0.85f => 3, _ => 4 };
    /// <summary>Blend weight 0..1 of the lower-body / root entry into full-body ragdoll.</summary>
    public float FullBodyWeight => _fullBodyWeight;

    ConstraintHandle? _pelvisLinearSupport;
    ConstraintHandle? _pelvisAngularSupport;

    Vector3 _rootWorldPos;
    Quaternion _rootWorldRot = Quaternion.Identity;
    float _timeInState;
    float _reactionRemaining;
    float _blendWeight;
    bool _disposed;
    float _load;                 // recent punishment: sum of damage/100, decays
    float _supportScale = 1f;    // 1 = full pin + pelvis support, lower while loaded (lets the body be pushed)
    float _excursionTime;        // seconds the centre of mass has been past the threshold
    float _lossCooldown;         // no new balance loss for a moment after recovering
    float _excursion;            // last measured (world units), for the debug label
    int _footL = -1, _footR = -1;
    const float TetherRadius = 7f, FootMargin = 1f, LossDebounce = 0.10f;

    /// <summary>Balance losses, recoveries and frames spent staggering (soft support), all rigs; read by the 5 s log line.</summary>
    public static long TotalBalanceLosses, TotalFallRecoveries, TotalStaggerFrames;
    /// <summary>Stumble steps taken, and frames a foot spent being placed (0.5.0), all rigs; read by the 5 s log line.</summary>
    public static long TotalSteps, TotalStepFrames;
    /// <summary>0.12.0: slope-stumble footing recovery counters (entered, caught footing, spilled into fall).</summary>
    public static long TotalSlopeStumbles, TotalSlopeRecoveries, TotalSlopeSpills;
    SlopeStumbleState _slopeStumble;
    int _slopeStepsTaken;
    float _slopeStepDuration = 0.24f;
    /// <summary>True while scrambling down a 22..48 deg slope trying to catch footing instead of ragdolling.</summary>
    public bool SlopeStumbling => Mode == ActiveRagdollMode.StandingHitReaction && _slopeStumble.Active;

    /// <summary>
    /// Where rule events go (set by the mod to Meitou's log). Every rule says when it fires, with the numbers behind it: the first 150 events per session in full,
    /// then one in ten; the counters in the 5 s line count them all.
    /// </summary>
    public static Action<string>? Log;
    static long s_events;
    static void Ev(string text)
    {
        long n = Interlocked.Increment(ref s_events);
        if (n <= 150 || n % 10 == 0) Log?.Invoke("ActiveRagdoll: " + text + (n == 150 ? "  (further events: one in ten)" : ""));
    }
    /// <summary>Starts the event budget again (tests).</summary>
    public static void ResetLogBudget() => Interlocked.Exchange(ref s_events, 0);
    string Id => $"character {NameOf(CharacterKey)}";
    /// <summary>0.11.0: slot.generation, as in the game's own console (c:85.0). The log used to print the generation alone, so nearly everyone was "character 1".</summary>
    public static string NameOf(long key) => $"c:{(key - 1) >> 32}.{(key - 1) & 0xFFFFFFFFL}";

    /// <summary>Why a stagger did not produce a step (frames, all rigs): [0] support still high, [1] cooling down, [2] three steps already, [3] leg missing, [4] capture point inside the feet, [5] no mass.</summary>
    public static readonly long[] StepSkips = new long[6];
    // The current stagger's numbers, written to the log when it ends.
    bool _seqActive; float _seqMinSupport = 1f, _seqPeakExc, _seqPeakBeyond; int _seqSteps; float _seqTime;
    static long s_seqs;
    /// <summary>Steps and brace reaches whose height was changed by the ground under them (0.8.0), all rigs.</summary>
    public static long TotalGroundAdjusts, NoGround;
    const float StepGroundRange = 6f;
    /// <summary>Where the foot will land, ankle in model space (tests and the debug view).</summary>
    public Vector3 StepTarget => _stepTo;
    public Vector3 StepStart => _stepFrom;
    /// <summary>Falls that braced with the arms, wall braces, wall slams/slumps, and hands that touched the ground while bracing (0.6.0 / 0.12.0), all rigs.</summary>
    public static long TotalBraces, TotalWallBraces, TotalWallSlumps, TotalBraceContacts, BraceNoDirection;
    /// <summary>Falls by style (0 crumple, 1 topple, 2 spin) over all rigs (0.7.0).</summary>
    public static readonly long[] TotalFallStyles = new long[3];

    /// <summary>The style of the fall now (or last): 0 crumple (knees first), 1 topple (stiff legs, falls like a tree), 2 spin (crumple with a twist).</summary>
    public int FallStyle { get; private set; }
    /// <summary>The pelvis body's turning rate about the vertical axis, radians per second (tests and the debug view).</summary>
    public float PelvisYawRate => _pelvisSegment < 0 ? 0f : _world.Simulation.Bodies.GetBodyReference(_segments[_pelvisSegment].Body).Velocity.Angular.Y;
    int _fallCount;
    float _spinSign = 1f;
    float _fallPace = 1f;
    public static string FallStyleName(int style) => style switch { 0 => "crumple", 1 => "topple", _ => "spin" };

    /// <summary>A fall's look from the character, how many falls it has had and which way the blow came: same inputs, same fall (no random numbers).</summary>
    public static void ChooseFall(long key, int fallCount, Vector3 hit, out int style, out float pace, out float spinSign)
    {
        unchecked
        {
            ulong h = (ulong)key * 0x9E3779B97F4A7C15UL + (ulong)(fallCount + 1) * 0xBF58476D1CE4E5B9UL;
            h ^= h >> 31; h *= 0x94D049BB133111EBUL; h ^= h >> 29;
            style = (int)(h % 3UL);
            pace = 0.8f + 0.4f * ((h >> 8) % 1000UL) / 1000f;                 // 0.8 .. 1.2
            spinSign = ((h >> 20) & 1UL) == 0UL ? 1f : -1f;
            // A blow from the side of the body turns it that way rather than by chance.
            if (MathF.Abs(hit.X) > 0.3f) spinSign = hit.X > 0f ? 1f : -1f;
        }
    }

    // Arm bracing (0.6.0 / 0.12.0): predictive ballistic trajectory bracing against walls, stairs, and ground + spring-damper contact absorption.
    readonly Leg[] _arms = [new Leg { Thigh = -1, Calf = -1, Foot = -1 }, new Leg { Thigh = -1, Calf = -1, Foot = -1 }];   // Thigh = upper arm, Calf = forearm, Foot = hand
    bool _armsFound;
    float _braceT;
    float _braceAbsorbT;
    bool _braceContact, _braceStarted;
    Vector3 _braceTargetWorld;
    Vector3 _wallSlumpNormal;
    bool _braceHitWall;
    float _wallSlumpT;
    const float BraceSeconds = 0.9f, BraceAbsorbSeconds = 0.28f, WallSlumpSeconds = 0.45f, BraceMuscle = 0.75f;
    /// <summary>True while the arms are reaching for the predicted impact surface in a fall (debug label and tests).</summary>
    public bool Bracing => Mode == ActiveRagdollMode.BalanceLoss && _braceStarted && !_braceContact && _braceT < BraceSeconds;
    /// <summary>True when predictive bracing locked onto a vertical wall/obstacle rather than the floor.</summary>
    public bool BraceHitWall => _braceHitWall;
    /// <summary>True while a body that slammed into a wall is slumping/sliding down the wall face instead of bouncing off.</summary>
    public bool WallSlumping => Mode is ActiveRagdollMode.BalanceLoss or ActiveRagdollMode.GuidedCollapse && _wallSlumpT > 0f && _wallSlumpT < WallSlumpSeconds;
    /// <summary>World-space impact point the arms are currently bracing toward.</summary>
    public Vector3 BraceTargetWorld => _braceTargetWorld;

    // Stumble steps (capture point + two-bone foot IK, 0.5.0). Model space, X lateral, Y up, Z forward.
    struct Leg { public int Thigh, Calf, Foot; }
    readonly Leg[] _legs = [new Leg { Thigh = -1, Calf = -1, Foot = -1 }, new Leg { Thigh = -1, Calf = -1, Foot = -1 }];   // 0 = left, 1 = right
    bool _legsFound;
    int _stepLeg = -1;           // the leg now stepping or settling (-1 none)
    /// <summary>0.8.3: a hit on a leg loosens its calf to this pin and muscle and pushes it by this share of the struck body's push.</summary>
    /// <summary>0.8.3: a projectile hit's push on the struck part relative to a melee blow's (head / every other part).</summary>
    public static float ProjectileHeadKick = 0.1f, ProjectileKick = 2.0f;
    public static float LegHitCalfPin = 0.1f, LegHitCalfMuscle = 0.3f, LegHitCalfShare = 0.6f;
    int _struckLeg = -1;         // 0.8.3: the leg a standing reaction's hit landed on (-1 none): written from the physics until the reaction fades
    public static long TotalLegHitsShown;
    float _stepT;                // seconds since the step began
    float _hipShiftW;            // how much of the hips' own movement a standing reaction draws, eased (0.13.1)
    /// <summary>The last pose written left the legs to the animation, except a stepping or struck one.</summary>
    public bool LegsAnimated { get; private set; }
    float _stepW;                // IK weight: 1 while stepping, then eases back to the animation
    Vector3 _stepFrom, _stepTo;  // ankle, model space
    int _stepsInSequence;
    float _stepCooldown;
    /// <summary>0.12.0: hit-location wound reaction kind (clutch, leg buckle, ground writhe).</summary>
    public enum WoundKind { None, Stomach, Chest, Head, LeftArm, RightArm, LeftLeg, RightLeg }

    // Wound-specific reactions (0.12.0): leg buckle, wound-clutching IK, abdominal curl, ground writhe.
    WoundKind _woundKind = WoundKind.None;
    float _woundT, _woundDuration, _woundSeverity;
    int _woundArm = -1;            // 0 = left arm clutching, 1 = right arm clutching, -1 = none
    int _legBuckleSide = -1;       // 0 = left leg buckled, 1 = right leg buckled
    float _legBuckleT, _legBuckleDuration, _legBuckleMaxDip;
    float _windmillPhase;
    float _writheT, _writheDuration;
    WoundKind _writheKind = WoundKind.None;

    /// <summary>Active wound reaction kind while standing (or <see cref="WoundKind.None"/>).</summary>
    public WoundKind ActiveWound => Mode == ActiveRagdollMode.StandingHitReaction && _woundKind != WoundKind.None && _woundT < _woundDuration ? _woundKind : WoundKind.None;
    /// <summary>Current leg-buckle pelvis dip in world units (0 when not buckling).</summary>
    public float LegBuckleDip => Mode == ActiveRagdollMode.StandingHitReaction && _legBuckleSide >= 0 && _legBuckleDuration > 0f && _legBuckleT < _legBuckleDuration
        ? _legBuckleMaxDip * MathF.Sin(MathF.PI * Math.Clamp(_legBuckleT / _legBuckleDuration, 0f, 1f))
        : 0f;
    /// <summary>True while a downed/collapsed character is briefly writhing/flinching from a new hit.</summary>
    public bool GroundWrithing => Mode is ActiveRagdollMode.GuidedCollapse or ActiveRagdollMode.BalanceLoss && _writheDuration > 0f && _writheT < _writheDuration;
    /// <summary>Totals across all rigs (diagnostics &amp; tests).</summary>
    public static long TotalWoundReactions, TotalLegBuckles, TotalGroundWrithes;

    const float StepSeconds = 0.28f, StepSettleSeconds = 0.28f, StepMax = 7.5f, StepLift = 1.6f, StepNeed = 0.65f, MaxStepsPerSequence = 4;
    /// <summary>How far the capture point lies beyond the animated feet at the last measurement (world units; debug view and tests).</summary>
    public float CaptureBeyond { get; private set; }
    public int SteppingLeg => _stepW > 0.01f ? _stepLeg : -1;

    public long CharacterKey { get; }
    public ActiveRagdollMode Mode { get; private set; } = ActiveRagdollMode.StandingHitReaction;
    public ActiveRagdollTuning Tuning { get; set; } = new();
    public float BlendWeight => _blendWeight;
    public Vector3 RootWorldPosition => _rootWorldPos;
    public int SegmentCount => _segments.Count;

    // Debug view (read by the driver on the world-changing thread only).
    public Vector3 LastHitDirection { get; private set; }
    public float LastHitStrength { get; private set; }
    public string LastHitBone { get; private set; } = "";
    public float SecondsSinceHit { get; private set; } = 999f;
    public bool Reacting => _reactionRemaining > 0f;
    /// <summary>An upright standing reaction that is really writing a pose (what LEAF asks through <c>ActiveRagdollApi.IsActivePose</c>).</summary>
    public bool IsUprightActive => Mode == ActiveRagdollMode.StandingHitReaction && _blendWeight > 0.005f && !_disposed;
    public float Load => _load;
    public float SupportScale => _supportScale;
    public float Excursion => _excursion;
    /// <summary>Per-race biomechanical profile used when this rig was built.</summary>
    public HumanoidRaceProfile RaceProfile { get; }
    /// <summary>Total simulated body mass in kg (sum of all scaled segments).</summary>
    public float TotalMassKg { get; private set; }
    /// <summary>Active weapon grip state (shapes arm windmilling & grip retention during standing staggers).</summary>
    public WeaponStanceKind WeaponStance { get; private set; }
    public void SetWeaponStance(WeaponStanceKind stance) => WeaponStance = stance;

    /// <summary>True when a standing hit reaction has fully recovered and faded out.</summary>
    public bool IsFinished => Mode == ActiveRagdollMode.StandingHitReaction
                              && _reactionRemaining <= 0f && _holdRemaining <= 0f
                              && _blendWeight <= 0.005f;

    public ActiveRagdollRig(ActiveRagdollWorld world, long characterKey, RigBuild build)
    {
        _world = world;
        CharacterKey = characterKey;
        RecallFight();
        _rigId = world.AllocateRigId();
        _rootWorldPos = build.RootWorldPos;
        _rootWorldRot = Quaternion.Normalize(build.RootWorldRot);
        _boneCount = build.BoneCount;
        _rootHandle = Array.IndexOf(build.Parent, -1);
        RaceProfile = build.RaceProfile.MassScale > 0f ? build.RaceProfile : HumanoidRaceProfile.Default;

        BuildRig(build);
        CreatePelvisSupport();
    }

    /// <summary>The rotation that turns +Y onto <paramref name="direction"/> by the shortest way.</summary>
    internal static Quaternion YTo(Vector3 direction)
    {
        float len = direction.Length();
        if (!(len > 1e-5f)) return Quaternion.Identity;
        var d = direction / len;
        float dot = Vector3.Dot(Vector3.UnitY, d);
        if (dot < -0.9999f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        var axis = Vector3.Cross(Vector3.UnitY, d);
        return Quaternion.Normalize(new Quaternion(axis.X, axis.Y, axis.Z, 1f + dot));
    }

    /// <summary>The rotation that turns +Z onto <paramref name="direction"/> (the twist basis: its Z axis is the joint's axis).</summary>
    internal static Quaternion ZTo(Vector3 direction)
    {
        float len = direction.Length();
        if (!(len > 1e-5f)) return Quaternion.Identity;
        var d = direction / len;
        float dot = Vector3.Dot(Vector3.UnitZ, d);
        if (dot < -0.9999f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        var axis = Vector3.Cross(Vector3.UnitZ, d);
        return Quaternion.Normalize(new Quaternion(axis.X, axis.Y, axis.Z, 1f + dot));
    }

    /// <summary>
    /// Builds the bodies from the real skeleton. Each capsule runs from its bone's origin (the joint) to the next bone's origin, its Y axis
    /// along that line, its orientation the bone's own rotation times a fixed bone-to-capsule turn taken from the rest pose, so the servos can
    /// target "bone rotation x turn" in any animated pose. Spawned at the ANIMATED pose, so nothing starts inside the ground or another body.
    /// Joints sit at the child's origin; swing and twist limits are about the rest pose's own directions. Pairs of bodies that overlap in the
    /// rest pose (hips and spine, arms and chest) do not collide with each other.
    /// </summary>
    void BuildRig(RigBuild b)
    {
        var sim = _world.Simulation;
        var map = b.BoneMap;
        int Handle(string name) => ResolveBoneHandle(name, map);

        // Size of this body: thigh length against the nominal human's 4.4 units (races and the height / leg sliders scale it).
        int hThigh = Handle("Bip01 L Thigh"), hCalf = Handle("Bip01 L Calf");
        float size = 1f;
        if (hThigh >= 0 && hCalf >= 0)
            size = Math.Clamp(Vector3.Distance(b.RestPos[hThigh], b.RestPos[hCalf]) / 4.4f, 0.5f, 2f);

        var restDir = new List<Vector3>();   // capsule axis in the rest pose, by segment
        var restCentre = new List<Vector3>();
        var restOrient = new List<Quaternion>();

        foreach (var spec in HumanoidRigSpec.Humanoid)
        {
            int h = Handle(spec.BoneName);
            if (h < 0) continue;
            int parentIdx = -1;
            if (spec.ParentBoneName is not null && !_byName.TryGetValue(spec.ParentBoneName, out parentIdx))
                continue;   // its parent is missing from this skeleton

            // The two ends: pose (now) and rest.
            Vector3 jPose, ePose, jRest, eRest;
            int endH = -1;
            if (spec.BoneName.EndsWith("Pelvis", StringComparison.Ordinal))
            {
                // The pelvis spans the hips: from the right thigh's origin to the left one's.
                int hl = Handle("Bip01 L Thigh"), hr = Handle("Bip01 R Thigh");
                if (hl < 0 || hr < 0) continue;
                jPose = b.PosePos[hr]; ePose = b.PosePos[hl]; jRest = b.RestPos[hr]; eRest = b.RestPos[hl];
            }
            else
            {
                jPose = b.PosePos[h]; jRest = b.RestPos[h];
                endH = spec.EndBoneName is null ? -1 : Handle(spec.EndBoneName);
                if (endH >= 0) { ePose = b.PosePos[endH]; eRest = b.RestPos[endH]; }
                else
                {
                    // A free end (the hand): along the parent's direction.
                    Vector3 dirPose = parentIdx >= 0 ? Vector3.Normalize(jPose - b.PosePos[_segments[parentIdx].SkeletonBoneHandle] + new Vector3(0f, -1e-4f, 0f)) : -Vector3.UnitY;
                    Vector3 dirRest = parentIdx >= 0 ? Vector3.Normalize(jRest - b.RestPos[_segments[parentIdx].SkeletonBoneHandle] + new Vector3(0f, -1e-4f, 0f)) : -Vector3.UnitY;
                    ePose = jPose + dirPose * spec.FixedLength * size; eRest = jRest + dirRest * spec.FixedLength * size;
                }
            }

            float radius = MathF.Max(0.2f, spec.Radius * size * RaceProfile.RadiusScale);
            float spanPose = Vector3.Distance(jPose, ePose);
            float spanRest = Vector3.Distance(jRest, eRest);
            if (!(spanRest > 0.05f) || !(spanPose > 0.05f)) continue;   // a bone on top of its end: nothing to build

            var scaledSpec = spec with
            {
                MassKg = spec.MassKg * RaceProfile.MassScale,
                BaseMaxForce = spec.BaseMaxForce * RaceProfile.ServoForceScale,
            };

            // The capsule's whole extent is joint to joint (the cylinder is shorter by the two end caps).
            float cylinder = MathF.Max(0.05f, spanRest - 2f * radius);
            var capsule = new Capsule(radius, cylinder);
            var inertia = capsule.ComputeInertia(scaledSpec.MassKg);
            var shapeIndex = sim.Shapes.Add(capsule);
            TotalMassKg += scaledSpec.MassKg;

            var qDirRest = YTo(eRest - jRest);
            Quaternion cap = Quaternion.Normalize(Quaternion.Conjugate(b.RestRot[h]) * qDirRest);
            Quaternion qModel = Quaternion.Normalize(b.PoseRot[h] * cap);
            Vector3 centreModel = (jPose + ePose) * 0.5f;

            var worldPose = new RigidPose(_rootWorldPos + Vector3.Transform(centreModel, _rootWorldRot),
                Quaternion.Normalize(_rootWorldRot * qModel));
            var bodyHandle = sim.Bodies.Add(BodyDescription.CreateDynamic(worldPose, inertia,
                new CollidableDescription(shapeIndex, 0.4f), new BodyActivityDescription(sleepThreshold: 0.15f)));

            int idx = _segments.Count;
            ref var tag = ref _world.GetTag(bodyHandle);
            tag.RigId = _rigId;
            tag.SegmentIndex = idx;
            tag.JoinedMask = 0;
            tag.NoStatic = false; tag.Slick = false;   // the memory comes as it is

            _segments.Add(new SegmentRuntime
            {
                Spec = scaledSpec, Index = idx, ParentIndex = parentIdx, SkeletonBoneHandle = h, Body = bodyHandle, Shape = shapeIndex,
                TargetModelPosition = centreModel, TargetModelRotation = qModel, TargetJointPosition = jPose, Cap = cap,
                AnimPosition = centreModel, AnimRotation = qModel, AnimJoint = jPose,
                Radius = radius, Length = spanRest, EndHandle = endH,
                BoneOriginInBody = Vector3.Transform(b.PosePos[h] - centreModel, Quaternion.Conjugate(qModel)),
            });
            _byName[spec.BoneName] = idx;
            restDir.Add(Vector3.Normalize(eRest - jRest));
            restCentre.Add((jRest + eRest) * 0.5f);
            restOrient.Add(qDirRest);
            if (spec.BoneName.EndsWith("Pelvis", StringComparison.Ordinal)) _pelvisSegment = idx;
            if (spec.BoneName.EndsWith("Spine2", StringComparison.Ordinal)) _chestSegment = idx;
        }
        int orientSeg = _chestSegment >= 0 ? _chestSegment : _pelvisSegment;
        if (orientSeg >= 0 && orientSeg < restOrient.Count)
            _restChestFwdLocal = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, Quaternion.Conjugate(restOrient[orientSeg])));

        // Pass 2: the joints, at the child's origin, limits about the rest pose.
        var limitSpring = new SpringSettings(20f, 1f);
        var ballSpring = new SpringSettings(30f, 1f);
        for (int i = 0; i < _segments.Count; i++)
        {
            var child = _segments[i];
            if (child.ParentIndex < 0) continue;
            var parent = _segments[child.ParentIndex];
            if (parent.Index < 64 && child.Index < 64)
            {
                _world.GetTag(parent.Body).JoinedMask |= 1UL << child.Index;
                _world.GetTag(child.Body).JoinedMask |= 1UL << parent.Index;
            }

            Vector3 pivot = b.PosePos[child.SkeletonBoneHandle];                    // the child's joint, model space, now
            var qp = parent.TargetModelRotation; var qc = child.TargetModelRotation;
            child.BallSocket = sim.Solver.Add(parent.Body, child.Body, new BallSocket
            {
                LocalOffsetA = Vector3.Transform(pivot - parent.TargetModelPosition, Quaternion.Conjugate(qp)),
                LocalOffsetB = Vector3.Transform(pivot - child.TargetModelPosition, Quaternion.Conjugate(qc)),
                SpringSettings = ballSpring,
            });

            // Limits about the rest pose: the axis is the child's own direction at rest, seen from each body's rest frame.
            Vector3 axisRest = restDir[i];
            Vector3 axisA = Vector3.Transform(axisRest, Quaternion.Conjugate(restOrient[child.ParentIndex]));
            Vector3 axisB = Vector3.Transform(axisRest, Quaternion.Conjugate(restOrient[i]));
            // One shared basis in model space (Z along the joint's axis), seen from each body's rest frame, so both bases coincide at rest.
            Quaternion worldBasis = ZTo(axisRest);
            Quaternion basisA = Quaternion.Normalize(Quaternion.Conjugate(restOrient[child.ParentIndex]) * worldBasis);
            Quaternion basisB = Quaternion.Normalize(Quaternion.Conjugate(restOrient[i]) * worldBasis);
            child.SwingLimit = sim.Solver.Add(parent.Body, child.Body, new SwingLimit
            {
                AxisLocalA = axisA, AxisLocalB = axisB,
                MaximumSwingAngle = child.Spec.MaxSwingRadians,
                SpringSettings = limitSpring,
            });
            // 0.22.2: the swing limit above holds how far a knee bends, not which way: in a landing or a fall it could fold forward, up to 110 degrees, and a
            // knock-out from there sprang up to 1.7 m high (Meitou's knees have the limit). The shin stays behind the line of the thigh.
            if (child.Spec.BoneName.EndsWith("Calf", StringComparison.Ordinal) && KneeBack(restDir[child.ParentIndex]) is { } behind)
            {
                Vector3 side = Vector3.Normalize(Vector3.Cross(behind, restDir[child.ParentIndex]));
                child.KneeHinge = sim.Solver.Add(parent.Body, child.Body, new SwingLimit
                {
                    AxisLocalA = Vector3.Transform(side, Quaternion.Conjugate(restOrient[child.ParentIndex])), AxisLocalB = Vector3.Transform(side, Quaternion.Conjugate(restOrient[i])),
                    MaximumSwingAngle = KneeSideways,
                    SpringSettings = limitSpring,
                });
                child.KneeStop = sim.Solver.Add(parent.Body, child.Body, new SwingLimit
                {
                    AxisLocalA = Vector3.Transform(behind, Quaternion.Conjugate(restOrient[child.ParentIndex])), AxisLocalB = axisB,
                    MaximumSwingAngle = MathF.PI * 0.5f + KneeStraight,
                    SpringSettings = limitSpring,
                });
            }
            child.TwistLimit = sim.Solver.Add(parent.Body, child.Body, new TwistLimit
            {
                LocalBasisA = basisA, LocalBasisB = basisB,
                MinimumAngle = child.Spec.MinTwistRadians,
                MaximumAngle = child.Spec.MaxTwistRadians,
                SpringSettings = limitSpring,
            });
            // The servo target at rest equals the rest relative orientation, so it is computed from the animated pose each step (PreStep).
            child.AngularServo = sim.Solver.Add(parent.Body, child.Body, new AngularServo
            {
                TargetRelativeRotationLocalA = RelTarget(qp, qc),
                ServoSettings = new ServoSettings(maximumSpeed: 40f, baseSpeed: 10f,
                    maximumForce: child.Spec.BaseMaxForce * Tuning.MuscleStiffnessScale),
                SpringSettings = new SpringSettings(child.Spec.BaseServoHz * Tuning.MuscleStiffnessScale, 1f),
            });
        }

        // The position pins (PuppetMaster's "pin weight"): every body but the pelvis (which has its own support) is pulled to where the animation has it.
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            seg.PinBase = HumanoidRigSpec.PinBaseOf(seg.Spec.BoneName);
            if (i == _pelvisSegment || seg.PinBase <= 0f) continue;
            var at = sim.Bodies.GetBodyReference(seg.Body).Pose.Position;
            seg.PinServo = sim.Solver.Add(seg.Body, new OneBodyLinearServo
            {
                LocalOffset = Vector3.Zero,
                Target = at,
                ServoSettings = new ServoSettings(maximumSpeed: 50f, baseSpeed: 0f, maximumForce: PinForce(seg)),
                SpringSettings = new SpringSettings(PinHz, 1f),
            });
        }

        // Pairs that overlap in the rest pose and are not jointed neighbours never collide (hips and spine, arms and chest, thigh and spine ...).
        for (int i = 0; i < _segments.Count; i++)
            for (int j = i + 1; j < _segments.Count; j++)
            {
                if (i >= 64 || j >= 64) continue;
                var si = _segments[i]; var sj = _segments[j];
                if ((_world.GetTag(si.Body).JoinedMask & (1UL << j)) != 0) continue;
                float gap = SegmentDistance(restCentre[i], restDir[i], si.Length, restCentre[j], restDir[j], sj.Length);
                if (gap < si.Radius + sj.Radius + 0.15f)
                {
                    _world.GetTag(si.Body).JoinedMask |= 1UL << j;
                    _world.GetTag(sj.Body).JoinedMask |= 1UL << i;
                    OverlapPairs++;
                }
            }

        // The root bone (Bip01, no parent): the only bone Meitou lets a pose move. Its offset from the pelvis joint is kept to place it.
        _rootBoneHandle = _rootHandle;
        if (_rootBoneHandle >= 0 && _pelvisSegment >= 0)
        {
            _rootBoneRot = b.PoseRot[_rootBoneHandle];
            _animRootPos = b.PosePos[_rootBoneHandle];
            _rootBoneOffsetToPelvis = b.PosePos[_rootBoneHandle] - (b.PosePos[_segments[_pelvisSegment].SkeletonBoneHandle]);
        }
        FindSoles(b);
    }

    /// <summary>How far a knee may be drawn past straight (radians).</summary>
    const float KneeStraight = 0.06f;
    /// <summary>How far a knee gives to a side or turns (radians).</summary>
    const float KneeSideways = 0.25f;
    /// <summary>Straight back from a thigh that points along <paramref name="thigh"/> in the rest pose (the character faces +Z).</summary>
    static Vector3? KneeBack(Vector3 thigh)
    {
        Vector3 back = -Vector3.UnitZ + thigh * thigh.Z;
        return back.LengthSquared() > 0.1f ? Vector3.Normalize(back) : null;
    }

    /// <summary>
    /// 0.22.2: a landing's dip lowers the whole target pose and folds the legs under it, knees forward, the feet where they are. (Before, only the hips were
    /// pressed down on straight legs: the knees gave way to whichever side.)
    /// </summary>
    void FoldForLanding()
    {
        float dip = LandingDip;
        if (dip <= 0.001f || _pelvisSegment < 0) return;
        FindLegs();
        Span<Vector3> ankle = stackalloc Vector3[2];
        for (int s = 0; s < 2; s++) if (LegOk(s)) ankle[s] = _segments[_legs[s].Foot].TargetJointPosition;
        foreach (var seg in _segments) { seg.TargetModelPosition.Y -= dip; seg.TargetJointPosition.Y -= dip; }
        for (int s = 0; s < 2; s++)
        {
            if (!LegOk(s)) continue;
            var l = _legs[s];
            float thigh = _segments[l.Thigh].MuscleHealth, calf = _segments[l.Calf].MuscleHealth;
            Quaternion sole = _segments[l.Foot].TargetModelRotation;
            Reach(l, ankle[s], 1f, new Vector3(s == 0 ? 0.4f : -0.4f, 0f, 3f));
            TurnBranch(l.Foot, Quaternion.Normalize(sole * Quaternion.Conjugate(_segments[l.Foot].TargetModelRotation)));   // the sole stays flat
            (_segments[l.Thigh].MuscleHealth, _segments[l.Calf].MuscleHealth) = (thigh, calf);   // as soft as the landing made them
        }
    }

    /// <summary>Whether segments <paramref name="i"/> and <paramref name="j"/> never collide with each other (jointed, or overlapping at rest).</summary>
    public bool CollisionIgnored(int i, int j) =>
        i < 64 && j < 64 && (_world.GetTag(_segments[i].Body).JoinedMask & (1UL << j)) != 0;

    /// <summary>How many times a hit let go of a body's pin (the pin rule's counter; the log line sums it).</summary>
    public int PinReleases { get; private set; }

    /// <summary>Pin releases by every rig since the game started (host thread; the 5 s log line).</summary>
    public static long TotalPinReleases;

    /// <summary>The average muscle and pin weight of the bodies now (the log line and the debug label).</summary>
    public (float Muscle, float Pin) AverageWeights()
    {
        float m = 0, p = 0; int n = 0, np = 0;
        foreach (var seg in _segments) { m += seg.MuscleHealth; n++; if (seg.PinServo.HasValue) { p += seg.Pin; np++; } }
        return (n > 0 ? m / n : 1f, np > 0 ? p / np : 1f);
    }

    /// <summary>How many body pairs were left out of collision because they overlap at rest (debug / tests).</summary>
    public int OverlapPairs { get; private set; }

    /// <summary>The shortest distance between two segments (centre, direction, full length each).</summary>
    public static float SegmentDistance(Vector3 c1, Vector3 d1, float len1, Vector3 c2, Vector3 d2, float len2)
    {
        Vector3 p1 = c1 - d1 * (len1 * 0.5f), q1 = c1 + d1 * (len1 * 0.5f);
        Vector3 p2 = c2 - d2 * (len2 * 0.5f), q2 = c2 + d2 * (len2 * 0.5f);
        Vector3 d1v = q1 - p1, d2v = q2 - p2, r = p1 - p2;
        float a = Vector3.Dot(d1v, d1v), e = Vector3.Dot(d2v, d2v), f = Vector3.Dot(d2v, r);
        float s, t;
        const float eps = 1e-6f;
        if (a <= eps && e <= eps) return r.Length();
        if (a <= eps) { s = 0; t = Math.Clamp(f / e, 0, 1); }
        else
        {
            float c = Vector3.Dot(d1v, r);
            if (e <= eps) { t = 0; s = Math.Clamp(-c / a, 0, 1); }
            else
            {
                float bb = Vector3.Dot(d1v, d2v), denom = a * e - bb * bb;
                s = denom > eps ? Math.Clamp((bb * f - c * e) / denom, 0, 1) : 0;
                t = (bb * s + f) / e;
                if (t < 0) { t = 0; s = Math.Clamp(-c / a, 0, 1); }
                else if (t > 1) { t = 1; s = Math.Clamp((bb - c) / a, 0, 1); }
            }
        }
        return (p1 + d1v * s - (p2 + d2v * t)).Length();
    }

    static int ResolveBoneHandle(string boneName, IReadOnlyDictionary<string, int>? map)
    {
        if (map is null) return -1;
        if (map.TryGetValue(boneName, out int h)) return h;
        if (HumanoidRigSpec.BoneAliases.TryGetValue(boneName, out var aliases))
        {
            foreach (var alias in aliases)
                if (map.TryGetValue(alias, out h)) return h;
        }
        return -1;
    }

    void CreatePelvisSupport()
    {
        if (_segments.Count == 0 || _pelvisLinearSupport.HasValue) return;
        var sim = _world.Simulation;
        var pelvis = _segments[0];
        var pelvisPose = sim.Bodies.GetBodyReference(pelvis.Body).Pose;

        _pelvisLinearSupport = sim.Solver.Add(pelvis.Body, new OneBodyLinearServo
        {
            LocalOffset = Vector3.Zero,
            Target = pelvisPose.Position,
            ServoSettings = new ServoSettings(maximumSpeed: 60f, baseSpeed: 15f, maximumForce: 18000f),
            SpringSettings = new SpringSettings(16f, 1f),
        });

        _pelvisAngularSupport = sim.Solver.Add(pelvis.Body, new OneBodyAngularServo
        {
            TargetOrientation = pelvisPose.Orientation,
            ServoSettings = new ServoSettings(maximumSpeed: 30f, baseSpeed: 8f, maximumForce: 14000f),
            SpringSettings = new SpringSettings(14f, 1f),
        });
    }

    void RemovePelvisSupport()
    {
        var sim = _world.Simulation;
        if (_pelvisLinearSupport.HasValue)
        {
            sim.Solver.Remove(_pelvisLinearSupport.Value);
            _pelvisLinearSupport = null;
        }
        if (_pelvisAngularSupport.HasValue)
        {
            sim.Solver.Remove(_pelvisAngularSupport.Value);
            _pelvisAngularSupport = null;
        }
    }

    /// <summary>Updates the animated "master" root and body targets from Meitou's current frame (model-space bone rotations and positions by handle).</summary>
    public void SetMasterPose(Vector3 rootWorldPos, Quaternion rootWorldRot,
        ReadOnlySpan<Quaternion> modelRotations = default, ReadOnlySpan<Vector3> modelPositions = default)
    {
        if (_disposed || !RigBuild.Finite(rootWorldPos) || !RigBuild.Finite(rootWorldRot)) return;
        if (Airborne || _airCarry > 0f || _airLastMove && _airDrop > 0f) CarryAirborne(rootWorldPos);
        _airLastMove = false;
        _rootWorldPos = rootWorldPos;
        _rootWorldRot = Quaternion.Normalize(rootWorldRot);

        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            int h = seg.SkeletonBoneHandle;
            if (h < 0 || h >= modelRotations.Length || h >= modelPositions.Length) continue;
            if (!RigBuild.Finite(modelRotations[h]) || !RigBuild.Finite(modelPositions[h])) continue;
            seg.TargetModelRotation = Quaternion.Normalize(modelRotations[h] * seg.Cap);
            seg.TargetJointPosition = modelPositions[h];
            Vector3 end = seg.EndHandle >= 0 && seg.EndHandle < modelPositions.Length
                ? modelPositions[seg.EndHandle]
                : seg.TargetJointPosition + Vector3.Transform(Vector3.UnitY, seg.TargetModelRotation) * seg.Length;
            if (seg.Spec.BoneName.EndsWith("Pelvis", StringComparison.Ordinal))
            {
                int hl = _byName.ContainsKey("Bip01 L Thigh") ? _segments[_byName["Bip01 L Thigh"]].SkeletonBoneHandle : -1;
                int hr = _byName.ContainsKey("Bip01 R Thigh") ? _segments[_byName["Bip01 R Thigh"]].SkeletonBoneHandle : -1;
                if (hl >= 0 && hr >= 0 && hl < modelPositions.Length && hr < modelPositions.Length)
                { seg.TargetJointPosition = modelPositions[hr]; end = modelPositions[hl]; }
            }
            seg.TargetModelPosition = (seg.TargetJointPosition + end) * 0.5f;
            seg.AnimRotation = seg.TargetModelRotation; seg.AnimPosition = seg.TargetModelPosition; seg.AnimJoint = seg.TargetJointPosition;
        }
        NoteJoints(modelRotations, modelPositions);
        if (_rootBoneHandle >= 0 && _rootBoneHandle < modelRotations.Length && _rootBoneHandle < modelPositions.Length
            && RigBuild.Finite(modelRotations[_rootBoneHandle]))
        {
            _rootBoneRot = modelRotations[_rootBoneHandle];
            if (RigBuild.Finite(modelPositions[_rootBoneHandle])) _animRootPos = modelPositions[_rootBoneHandle];
            if (_pelvisSegment >= 0)
            {
                int ph = _segments[_pelvisSegment].SkeletonBoneHandle;
                if (ph >= 0 && ph < modelPositions.Length) _rootBoneOffsetToPelvis = modelPositions[_rootBoneHandle] - modelPositions[ph];
            }
        }
    }

    /// <summary>
    /// Applies a directional combat hit impulse to the struck bone, weakening local muscle servos
    /// so the struck region whips naturally along <paramref name="travelDirection"/> and recovers smoothly.
    /// </summary>
    public void ApplyHitImpulse(string boneName, Vector3 travelDirection, float totalDamage, float durationSeconds = 0.65f, bool projectile = false, bool held = false, float stagger = -1f, bool knockdown = false)
    {
        if (!_world.EnterMutation()) return;
        try { ApplyHitImpulseCore(boneName, travelDirection, held ? totalDamage * HeldShare : totalDamage, durationSeconds, projectile, held && !knockdown, stagger, knockdown); }
        finally { _world.ExitMutation(); }
    }

    /// <summary>0.20.0: a hit the character stood (a mod kept it from staggering) shows with this share of its force, and never as a fall, a kneel or
    /// a teeter; the struck part keeps most of its muscle and hold.</summary>
    const float HeldShare = 0.55f, HeldMuscle = 0.3f, HeldPin = 0.1f;
    /// <summary>Hits shown as stood, all rigs; read by the 5 s log line.</summary>
    public static long TotalHeldHits;
    /// <summary>A step takes longer in a heavy suit.</summary>
    float StepTime => StepSeconds * (1f + HumanoidRaceProfile.SuitStepTime * RaceProfile.Suit);

    void ApplyHitImpulseCore(string boneName, Vector3 travelDirection, float totalDamage, float durationSeconds, bool projectile, bool held, float stagger, bool knockdown)
    {
        if (_segments.Count == 0) return;
        held &= Mode == ActiveRagdollMode.StandingHitReaction;
        if (held) TotalHeldHits++;

        Vector3 dir = travelDirection.LengthSquared() > 1e-4f
            ? Vector3.Normalize(travelDirection)
            : Vector3.UnitZ;

        // Scale damage (typical Kenshi hit 10..80) to a punchy world-unit impulse (10 units = 1 m).
        float magnitude = Math.Clamp(totalDamage, 5f, 120f) * 3.2f * Tuning.HitImpulseScale;
        LastHitDirection = dir;
        LastHitStrength = Math.Clamp(totalDamage / 80f, 0.1f, 1.5f);
        LastHitBone = boneName;
        SecondsSinceHit = 0f;

        int struckIdx = _byName.TryGetValue(boneName, out int found) ? found : Math.Min(2, _segments.Count - 1);
        var sim = _world.Simulation;

        // Wake all bodies in this rig.
        for (int i = 0; i < _segments.Count; i++)
            sim.Awakener.AwakenBody(_segments[i].Body);

        var struck = _segments[struckIdx];
        var struckRef = sim.Bodies.GetBodyReference(struck.Body);
        FindLegs();
        for (int side = 0; side < 2; side++)
            if (LegOk(side) && (struckIdx == _legs[side].Thigh || struckIdx == _legs[side].Calf || struckIdx == _legs[side].Foot))
            {
                if (Mode == ActiveRagdollMode.StandingHitReaction) { _struckLeg = side; TotalLegHitsShown++; }
                // The leg hangs between the held pelvis and the planted foot: loosen the knee too, so the leg gives at the knee instead of the
                // struck body pressing against its neighbours' pins.
                var calf = _segments[_legs[side].Calf];
                calf.Pin = MathF.Min(calf.Pin, held ? MathF.Max(0.5f, LegHitCalfPin) : LegHitCalfPin);
                calf.MuscleHealth = MathF.Min(calf.MuscleHealth, held ? MathF.Max(HeldMuscle, LegHitCalfMuscle) : LegHitCalfMuscle);
                if (struckIdx != _legs[side].Calf)
                    sim.Bodies.GetBodyReference(calf.Body).ApplyLinearImpulse(dir * (magnitude * calf.Spec.MassKg * 0.16f * LegHitCalfShare));
                break;
            }
        // 0.8.3: a projectile's push by the part it hits (the offline check measures the turn it shows): the head is light and swung far, the rest
        // of the body is held by its neighbours' pins and needs more.
        // 0.12.0: keep delivered hit momentum race-independent (base mass, not RaceProfile.MassScale) so light Hivers fly farther than heavy Skeletons.
        float invMassScale = 1f / MathF.Max(0.4f, RaceProfile.MassScale);
        float kick = !projectile ? 1f : boneName.EndsWith("Head", StringComparison.Ordinal) ? ProjectileHeadKick : ProjectileKick;
        struckRef.ApplyLinearImpulse(dir * (magnitude * struck.Spec.MassKg * invMassScale * 0.16f * kick));

        // Add realistic rotational whip perpendicular to blow + up axis.
        Vector3 whipAxis = Vector3.Cross(Vector3.UnitY, dir);
        // 0.8.3: not for a projectile: this fixed impulse, not scaled to the part, spun a light head over 100 degrees and barely turned a thigh;
        // a projectile's push alone, set per part (ProjectileKick), gives every part a similar visible turn.
        if (!projectile && whipAxis.LengthSquared() > 1e-4f)
            struckRef.ApplyAngularImpulse(Vector3.Normalize(whipAxis) * (magnitude * 0.45f));

        // Weaken muscle servos around the impact (struck bone drops sharpest, neighbours partially).
        struck.MuscleHealth = MathF.Min(struck.MuscleHealth, held ? HeldMuscle : 0.12f);
        // The pins let go where the blow lands: the struck body fully, its neighbours partly, the head a little (PuppetMaster's unpinning).
        if (struck.Pin > 0.05f) { PinReleases++; TotalPinReleases++; }
        struck.Pin = held ? MathF.Min(struck.Pin, HeldPin) : 0f;
        foreach (var other in _segments)
            if (other.ParentIndex == struck.Index || other.Index == struck.ParentIndex) other.Pin = MathF.Min(other.Pin, held ? 0.5f : 0.35f);
        if (struck.ParentIndex >= 0)
        {
            var parent = _segments[struck.ParentIndex];
            parent.MuscleHealth = MathF.Min(parent.MuscleHealth, held ? 0.75f : 0.35f);
            sim.Bodies.GetBodyReference(parent.Body).ApplyLinearImpulse(dir * (magnitude * parent.Spec.MassKg * invMassScale * 0.06f));
        }
        // Head always lags/whips slightly on upper-body hits.
        if (_byName.TryGetValue("Bip01 Head", out int headIdx) && headIdx != struckIdx)
            _segments[headIdx].MuscleHealth = MathF.Min(_segments[headIdx].MuscleHealth, held ? 0.6f : 0.30f);

        _reactionRemaining = MathF.Max(_reactionRemaining, MathF.Max(0.25f, durationSeconds));
        _blendWeight = MathF.Max(_blendWeight, 0.35f);
        if (stagger >= 0f) _holdKnown = true;
        if (stagger > 0f) _gameHeld = true;
        if (knockdown && stagger > 0f && Mode is ActiveRagdollMode.StandingHitReaction or ActiveRagdollMode.GettingUp or ActiveRagdollMode.BalanceLoss && !Airborne)
        {
            HeldFall(boneName, totalDamage, dir, stagger, byRule: true);
            return;
        }
        if (Mode == ActiveRagdollMode.GettingUp)
        {
            float u = GetUpProgress;
            // 0.12.0: vulnerable during roll/push-up (Stage 1-2: >=18 dmg knocks right back down; Stage 3: >=32 dmg knocks back down).
            // 0.11.0: once per fall. The game has this character on its feet and fighting all along, so a second, third, fourth knock-back
            // (seen in play) only kept the drawn body on the floor.
            bool hard = (u <= 0.55f && totalDamage >= 18f) || (u <= 0.85f && totalDamage >= 32f);
            if (hard && _getUpKnockbacks < MaxGetUpKnockbacks)
            {
                _getUpKnockbacks++;
                TotalGetUpInterrupts++;
                Ev($"{Id} hit on '{boneName}', damage {totalDamage:0.0}: knocked back down at {u * 100f:0}% of the get-up ({_getUpKnockbacks} of {MaxGetUpKnockbacks} this fall)");
                EnterBalanceLoss(knockedBack: true);
                return;
            }
            // Any other hit: the rise goes on. (Leaving it for the standing pose half way up drew the body upright in one frame.)
            TotalGetUpHitsRidden++;
            Ev($"{Id} hit on '{boneName}', damage {totalDamage:0.0}: keeps getting up ({u * 100f:0}%)");
            return;
        }
        if (held)
        {
            Ev($"{Id} hit on '{boneName}' stood: shown with the force of damage {totalDamage:0.0}");
            return;
        }
        if (Mode == ActiveRagdollMode.StandingHitReaction && float.IsFinite(totalDamage))
        {
            _load = MathF.Min(3f, _load + (Math.Clamp(totalDamage, 0f, 150f) / 100f) / MathF.Max(0.5f, RaceProfile.BalanceThresholdScale));
            if (Kneeling && totalDamage >= KneelToppleDamage && !Tuning.GameFalls)
            {
                TotalKneelsToppled++;
                Ev($"{Id} hit on '{boneName}', damage {totalDamage:0.0}: toppled off its knees");
                EnterBalanceLoss();
                return;
            }
            TriggerWoundReaction(boneName, totalDamage);
            var where = ClassifyWound(boneName);
            NoteHeadPressure(where, totalDamage);
            if (TryKnockOver(boneName, totalDamage, dir, stagger)) return;
            TryKneel(where, totalDamage, stagger);
            TryTeeter(dir, totalDamage);
        }
        else if (Mode is ActiveRagdollMode.GuidedCollapse or ActiveRagdollMode.BalanceLoss && _timeInState > 0.30f && totalDamage >= 8f)
        {
            _writheKind = ClassifyWound(boneName);
            _writheT = 0f;
            _writheDuration = Math.Clamp(0.45f + totalDamage * 0.005f, 0.45f, 0.75f);
            if (Mode == ActiveRagdollMode.BalanceLoss) _curlWanted = true;   // 0.12.0: awake and hit on the ground: curl up
            TotalGroundWrithes++;
            Ev($"{Id} ground writhe ({_writheKind}, dmg {totalDamage:0.0})");
        }
        Ev($"{Id} hit on '{boneName}', damage {totalDamage:0.0}: " + (Mode == ActiveRagdollMode.StandingHitReaction
            ? $"load now {_load:0.00}, support {Math.Clamp(1.12f - _load, 0.15f, 1f):0.00}"
            : $"in {Mode}, load unchanged"));
    }

    static WoundKind ClassifyWound(string boneName)
    {
        if (string.IsNullOrEmpty(boneName)) return WoundKind.Chest;
        if (boneName.Contains("Head", StringComparison.OrdinalIgnoreCase) || boneName.Contains("Neck", StringComparison.OrdinalIgnoreCase)) return WoundKind.Head;
        if (boneName.Contains("Spine2", StringComparison.OrdinalIgnoreCase)) return WoundKind.Chest;
        if (boneName.Contains("Spine", StringComparison.OrdinalIgnoreCase) || boneName.Contains("Pelvis", StringComparison.OrdinalIgnoreCase)) return WoundKind.Stomach;
        if (boneName.Contains(" L ", StringComparison.Ordinal))
        {
            if (boneName.Contains("Arm", StringComparison.OrdinalIgnoreCase) || boneName.Contains("Hand", StringComparison.OrdinalIgnoreCase)) return WoundKind.LeftArm;
            if (boneName.Contains("Thigh", StringComparison.OrdinalIgnoreCase) || boneName.Contains("Calf", StringComparison.OrdinalIgnoreCase) || boneName.Contains("Foot", StringComparison.OrdinalIgnoreCase)) return WoundKind.LeftLeg;
        }
        if (boneName.Contains(" R ", StringComparison.Ordinal))
        {
            if (boneName.Contains("Arm", StringComparison.OrdinalIgnoreCase) || boneName.Contains("Hand", StringComparison.OrdinalIgnoreCase)) return WoundKind.RightArm;
            if (boneName.Contains("Thigh", StringComparison.OrdinalIgnoreCase) || boneName.Contains("Calf", StringComparison.OrdinalIgnoreCase) || boneName.Contains("Foot", StringComparison.OrdinalIgnoreCase)) return WoundKind.RightLeg;
        }
        return WoundKind.Chest;
    }

    void TriggerWoundReaction(string boneName, float totalDamage)
    {
        if (totalDamage < 12f) return;
        WoundKind kind = ClassifyWound(boneName);
        if (kind == WoundKind.None) return;

        _woundKind = kind;
        _woundT = 0f;
        _woundDuration = Math.Clamp(0.65f + totalDamage * 0.008f, 0.70f, 1.35f);
        _woundSeverity = Math.Clamp(totalDamage / 55f, 0.30f, 1f);
        _woundArm = kind switch
        {
            WoundKind.LeftArm => 1,      // right hand clutches struck left arm
            WoundKind.RightArm => 0,     // left hand clutches struck right arm
            WoundKind.Stomach or WoundKind.Chest or WoundKind.Head => (CharacterKey & 1L) == 0L ? 0 : 1,
            _ => -1,
        };
        _reactionRemaining = MathF.Max(_reactionRemaining, _woundDuration);
        TotalWoundReactions++;

        if (kind is WoundKind.LeftLeg or WoundKind.RightLeg)
        {
            int side = kind == WoundKind.LeftLeg ? 0 : 1;
            int other = 1 - side;
            _legBuckleSide = side;
            _legBuckleT = 0f;
            _legBuckleDuration = Math.Clamp(0.45f + totalDamage * 0.004f, 0.48f, 0.70f);
            _legBuckleMaxDip = Math.Clamp(totalDamage * 0.035f, 0.8f, 2.2f);
            FindLegs();
            if (LegOk(side))
            {
                _segments[_legs[side].Thigh].Pin = MathF.Min(_segments[_legs[side].Thigh].Pin, 0.08f);
                _segments[_legs[side].Thigh].MuscleHealth = MathF.Min(_segments[_legs[side].Thigh].MuscleHealth, 0.18f);
                _segments[_legs[side].Calf].Pin = MathF.Min(_segments[_legs[side].Calf].Pin, 0.08f);
                _segments[_legs[side].Calf].MuscleHealth = MathF.Min(_segments[_legs[side].Calf].MuscleHealth, 0.15f);
            }
            if (LegOk(other))
            {
                // Opposite stance leg braces to catch weight.
                _segments[_legs[other].Thigh].MuscleHealth = MathF.Max(_segments[_legs[other].Thigh].MuscleHealth, 0.85f);
                _segments[_legs[other].Calf].MuscleHealth = MathF.Max(_segments[_legs[other].Calf].MuscleHealth, 0.85f);
            }
            TotalLegBuckles++;
            Ev($"{Id} leg buckle ({(side == 0 ? "L" : "R")}, dip {_legBuckleMaxDip * 10f:0} cm, dmg {totalDamage:0.0})");
        }
        else
        {
            Ev($"{Id} wound reaction ({kind}, severity {_woundSeverity:0.00}, dmg {totalDamage:0.0})");
        }
    }

    // ---- 0.9.0: landings by impact speed (PZA's Motion LandingRules; ActiveRagdollApi.Land) ----------------------------------------------

    LandingPlan _land;
    float _landT = -1f;
    /// <summary>Landings shown, by tier (absorb / stumble / brace), and ones refused because the rig was falling or collapsing; read by the
    /// 5 s log line.</summary>
    public static readonly long[] TotalLandings = new long[3];
    public static long LandingsBusy;
    /// <summary>How much a landing weakens the legs at its hardest (share of full muscle), and the pins of thigh and calf meanwhile.</summary>
    public static float LandLegGive = 0.95f, LandLegPin = 0.05f;
    /// <summary>The knees stay soft until this many spring periods (1 / w) after touch-down, past the dip's bottom at 1 / w; then they recover.</summary>
    public static float LandSoftPeriods = 1.5f;
    float _landGive;
    /// <summary>The run-out's push: a share of the ground speed given to the torso (world units/s per unit/s), and a brace's.</summary>
    public static float LandRunShare = 1.0f, LandBraceShare = 0.6f;

    /// <summary>A landing's dip is under way (the legs and the root are written from the physics meanwhile).</summary>
    public bool Landing => _landT >= 0f;
    /// <summary>The pelvis dip now (world units), for the support target and the debug view.</summary>
    public float LandingDip => _landT >= 0f ? _land.DipAt(_landT) : 0f;
    /// <summary>The landing under way (for the debug label).</summary>
    public LandingTier LandingTier => _landT >= 0f ? _land.Tier : LandingTier.None;

    /// <summary>
    /// Shows a landing on the rig: false (counted as busy) while it falls or collapses. Absorb: the pelvis support's target follows the knee's dip
    /// curve and the knees go soft (the feet keep their pins, so the legs fold under the pelvis). Stumble: also a push along the travel and a load,
    /// so the capture-point steps run it out. Brace: a push along the travel and a balance loss: arms brace, then the usual get-up.
    /// </summary>
    public bool ApplyLanding(LandingPlan plan)
    {
        if (!_world.EnterMutation()) return false;
        try { return ApplyLandingCore(plan); }
        finally { _world.ExitMutation(); }
    }

    bool ApplyLandingCore(LandingPlan plan)
    {
        if (_segments.Count == 0 || !plan.Valid || plan.Tier is LandingTier.None or LandingTier.Knockdown) return false;
        if (Airborne) LandFromAir();
        if (Mode != ActiveRagdollMode.StandingHitReaction)
        {
            LandingsBusy++;
            Ev($"{Id} landing ({plan.Tier}) ignored: the rig is in {Mode}");
            return false;
        }
        var sim = _world.Simulation;
        for (int i = 0; i < _segments.Count; i++) sim.Awakener.AwakenBody(_segments[i].Body);
        _land = plan;
        _landT = 0f;

        // the knees give with the vertical demand; the feet keep their pins
        float give = Math.Clamp(plan.VerticalSeverity / 2f, 0.3f, 1f) * LandLegGive;
        _landGive = give;
        FindLegs();
        for (int side = 0; side < 2; side++)
        {
            if (!LegOk(side)) continue;
            foreach (int i in new[] { _legs[side].Thigh, _legs[side].Calf })
            {
                _segments[i].MuscleHealth = MathF.Min(_segments[i].MuscleHealth, 1f - give);
                _segments[i].Pin = MathF.Min(_segments[i].Pin, LandLegPin);
            }
        }
        foreach (var name in new[] { "Bip01 Spine", "Bip01 Spine1", "Bip01 Spine2" })
            if (_byName.TryGetValue(name, out int si)) _segments[si].MuscleHealth = MathF.Min(_segments[si].MuscleHealth, 0.6f);

        var travel = new Vector3(plan.Direction.X, 0f, plan.Direction.Y);
        if (travel.LengthSquared() < 1e-4f) travel = Vector3.Transform(Vector3.UnitZ, _rootWorldRot) with { Y = 0f };
        if (travel.LengthSquared() > 1e-4f) travel = Vector3.Normalize(travel);
        LastHitDirection = travel;
        LastHitStrength = Math.Clamp(plan.Severity / 3f, 0.1f, 1.5f);
        LastHitBone = "landing";
        SecondsSinceHit = 0f;

        if (plan.Tier >= LandingTier.Stumble && plan.GroundSpeed > 0f)
        {
            float share = plan.Tier == LandingTier.Brace ? LandBraceShare : LandRunShare;
            foreach (var name in new[] { "Bip01 Pelvis", "Bip01 Spine1", "Bip01 Spine2" })
                if (_byName.TryGetValue(name, out int ti))
                {
                    var seg = _segments[ti];
                    sim.Bodies.GetBodyReference(seg.Body).ApplyLinearImpulse(travel * (plan.GroundSpeed * share * seg.Spec.MassKg));
                }
        }
        _reactionRemaining = MathF.Max(_reactionRemaining, plan.SettleSeconds + 0.15f);
        _blendWeight = MathF.Max(_blendWeight, 0.35f);
        if (plan.Tier == LandingTier.Stumble) _load = MathF.Max(_load, 0.55f + 0.15f * plan.Steps);   // support 0.25-0.55: the steps take over
        TotalLandings[(int)plan.Tier - 1]++;
        Ev($"{Id} landing: {plan.DownSpeed / 10f:0.0} m/s down, {plan.GroundSpeed / 10f:0.0} m/s along -> {plan.Tier} (severity {plan.Severity:0.00}: " +
           $"down {plan.VerticalSeverity:0.00}, along {plan.HorizontalSeverity:0.00}), dip {plan.DipDepth * 10f:0} cm over {plan.SettleSeconds:0.00} s, " +
           $"steps asked {plan.Steps}, knees at {1f - give:0.00}");
        if (plan.Tier == LandingTier.Brace)
        {
            // 0.12.0: on a moderate-to-steep hillside (22..48 deg), scramble downhill with braking back-lean and rapid capture-point
            // steps to catch footing instead of immediately ragdolling; flat ground (<22 deg) and cliffs (>48 deg) keep the braced fall.
            if (_world.TryGroundSurface(_rootWorldPos.X, _rootWorldPos.Z, _rootWorldPos.Y + 8f, 30f, out _, out Vector3 slopeN)
                && SlopeStumbleRules.CanCatchOnSlope(slopeN, plan.DownSpeed, plan.GroundSpeed, out float slopeDeg, out var downDir))
            {
                SlopeStumbleRules.Begin(ref _slopeStumble, slopeN, MathF.Max(plan.GroundSpeed, plan.DownSpeed * 0.55f));
                _slopeStepsTaken = 0;
                _slopeStepDuration = 0.22f;
                _load = MathF.Max(_load, 0.72f);
                _reactionRemaining = MathF.Max(_reactionRemaining, SlopeStumbleRules.MaxScrambleSeconds);
                TotalSlopeStumbles++;
                Ev($"{Id} slope stumble on {slopeDeg:0.0} deg hill: scrambling downhill ({downDir.X:0.00}, {downDir.Z:0.00}) to catch footing");
                return true;
            }
            EnterBalanceLoss();
        }
        return true;
    }

    /// <summary>
    /// Enters Guided Collapse mode (KO / incapacitation): releases pelvis standing support and
    /// fades joint muscle servos per anatomical tier so knees buckle first, then spine and arms slump.
    /// </summary>
    public void TriggerGuidedCollapse(Vector3? finalBlowDirection = null, float damage = 30f)
    {
        if (!_world.EnterMutation()) return;
        try { TriggerGuidedCollapseCore(finalBlowDirection, damage); }
        finally { _world.ExitMutation(); }
    }

    void TriggerGuidedCollapseCore(Vector3? finalBlowDirection, float damage)
    {
        if (Mode == ActiveRagdollMode.GuidedCollapse) return;
        bool alreadyFull = Mode is ActiveRagdollMode.BalanceLoss or ActiveRagdollMode.GettingUp or ActiveRagdollMode.Airborne || Landing || Kneeling;
        if (Airborne) { LeaveAirWithSpeed(); PassThroughWalls(false); }
        CatchUpBodies();
        if (_rolling) EndRoll("knocked out");
        Mode = ActiveRagdollMode.GuidedCollapse;
        if (Kneeling) EndKneel();
        _guardUp = false; _guardT = 0f; _flinchT = 0f;
        _slopeStumble.Active = false;
        _load = 0f; _supportScale = 1f; _excursionTime = 0f; _stepLeg = -1; _stepW = 0f; _hipShiftW = 0f; _struckLeg = -1; _seqActive = false;
        Ev($"{Id} guided collapse (knocked out), damage {damage:0.0}, steps in the stagger before it {_seqSteps}");
        _timeInState = 0f;
        // 0.10.0: smooth blend-in instead of snapping straight to 0.65 (lower body ramps over ~0.15 s if coming from upper-body-only).
        _blendWeight = MathF.Max(_blendWeight, 0.15f);
        _fullBodyWeight = alreadyFull ? 1f : 0f;
        RemovePelvisSupport();

        if (finalBlowDirection is { } dir && dir.LengthSquared() > 1e-4f)
            ApplyHitImpulse("Bip01 Spine2", dir, damage, durationSeconds: Tuning.CollapseDurationSeconds);
    }

    /// <summary>
    /// The character got up (it is no longer down): enter orientation-aware pose-snapshot recovery back to the animation (0.10.0).
    /// </summary>
    public void ExitCollapse()
    {
        if (!_world.EnterMutation()) return;
        try
        {
            if (Mode != ActiveRagdollMode.GuidedCollapse) return;
            EnterGettingUp(fromCollapse: true);
        }
        finally { _world.ExitMutation(); }
    }

    /// <summary>Pin spring frequency (Hz) and the force per kilogram at full pin (about 12 g: stiff, but the muscles do most of the holding).</summary>
    const float PinHz = 5f, PinForcePerKg = 1200f;

    float PinForce(SegmentRuntime seg) => PinForcePerKg * seg.Spec.MassKg * seg.PinBase * Tuning.PinStrengthScale * Math.Clamp(seg.Pin, 0f, 1f) * PinFade;

    /// <summary>In a collapse or fall the pins let go; during GettingUp they ramp back in smoothly.</summary>
    float PinFade => Mode switch
    {
        ActiveRagdollMode.StandingHitReaction => _supportScale,
        ActiveRagdollMode.GettingUp => GetUpProgress * GetUpProgress,
        _ => 0f,
    };

    float LimbMuscle(SegmentRuntime seg) => seg.Spec.Region switch
    {
        BodyRegion.LeftArm or BodyRegion.RightArm => Tuning.ArmMuscle,
        BodyRegion.LeftLeg or BodyRegion.RightLeg => Tuning.LegMuscle,
        BodyRegion.Head => Tuning.HeadMuscle,
        _ => Tuning.TorsoMuscle,
    };

    internal static Quaternion RelTarget(Quaternion qp, Quaternion qc) => Quaternion.Normalize(Quaternion.Conjugate(qp) * qc);

    /// <summary>Keeps a standing rig from being pruned for <paramref name="seconds"/> without a hit (tests and tuning).</summary>
    public void KeepAlive(float seconds) { _reactionRemaining = MathF.Max(_reactionRemaining, seconds); _blendWeight = MathF.Max(_blendWeight, 0.35f); }

    /// <summary>0.11.0: keeps a rig built ahead of a blow from being pruned until it comes.</summary>
    public void HoldFor(float seconds) => _holdRemaining = MathF.Max(_holdRemaining, seconds);
    float _holdRemaining;

    /// <summary>Seconds in the current mode.</summary>
    public float TimeInState => _timeInState;

    /// <summary>Gets the current world-space pose of a named segment (for diagnostics/tests).</summary>
    public bool TryGetBodyPose(string boneName, out RigidPose pose)
    {
        if (_byName.TryGetValue(boneName, out int idx))
        {
            pose = _world.Simulation.Bodies.GetBodyReference(_segments[idx].Body).Pose;
            return true;
        }
        pose = default;
        return false;
    }

    /// <summary>0.11.0 (SMP): reads world-space pose, linear/angular velocity, and parent segment index for segment <paramref name="segmentIndex"/> (zero allocations).</summary>
    public bool TryGetSegmentKinematics(int segmentIndex, out RigidPose pose, out Vector3 linearVel, out Vector3 angularVel, out int parentIndex)
    {
        if ((uint)segmentIndex < (uint)_segments.Count && !_disposed)
        {
            var seg = _segments[segmentIndex];
            var body = _world.Simulation.Bodies.GetBodyReference(seg.Body);
            pose = body.Pose;
            linearVel = body.Velocity.Linear;
            angularVel = body.Velocity.Angular;
            parentIndex = seg.ParentIndex;
            return true;
        }
        pose = default; linearVel = default; angularVel = default; parentIndex = -1;
        return false;
    }

    /// <summary>0.11.0 (SMP): applies a relative target rotation delta to segment <paramref name="segmentIndex"/>'s AngularServo target.</summary>
    public void SetSegmentTargetDelta(int segmentIndex, Quaternion deltaRelative)
    {
        if ((uint)segmentIndex >= (uint)_segments.Count || _disposed || !RigBuild.Finite(deltaRelative)) return;
        var seg = _segments[segmentIndex];
        if (seg.ParentIndex < 0) return;
        var parent = _segments[seg.ParentIndex];
        seg.TargetModelRotation = Quaternion.Normalize(parent.TargetModelRotation * deltaRelative);
    }

    /// <summary>
    /// 0.11.0 (opt-in): evaluates the loaded PZASMP01 policy at 30 Hz (every 2nd 60 Hz step) during BalanceLoss with zero GC allocations.
    /// Returns true while the SMP policy is actively controlling the rig; false falls back to the 0.10.0 procedural controller.
    /// </summary>
    bool TryStepSmpPolicy()
    {
        if (!Tuning.UseSmpPolicy || SmpPolicy is not { } pol) return false;
        if (pol.ObsDim != SmpObservation.CanonicalObsDim || pol.ActionDim != SmpObservation.CanonicalActionDim) return false;

        if (_smpObs is null || _smpObs.Length < pol.ObsDim) _smpObs = new float[pol.ObsDim];
        if (_smpAct is null || _smpAct.Length < pol.ActionDim) _smpAct = new float[pol.ActionDim];
        if (_smpScratch is null || _smpScratch.Length < pol.ScratchLength) _smpScratch = new float[pol.ScratchLength];

        // 30 Hz control rate on a 60 Hz physics simulation (hold previous action targets on odd steps).
        if ((_smpStep++ & 1) == 0)
        {
            float groundY = _rootWorldPos.Y;
            if (_world.TryGroundHeight(_rootWorldPos.X, _rootWorldPos.Z, _rootWorldPos.Y + 6f, 40f, out float hitY))
                groundY = hitY;
            if (SmpObservation.Encode(this, groundY, 9.6f, _smpObs))
            {
                pol.Evaluate(_smpObs, _smpAct, _smpScratch);
                SmpEvalCount++;
            }
        }
        SmpObservation.ApplyActionTargets(this, _smpAct, blend: 1f);
        return true;
    }

    internal void PreStep(float dt)
    {
        _timeInState += dt;
        SecondsSinceHit += dt;
        if (_holdRemaining > 0f) _holdRemaining -= dt;
        if (_airCarry > 0f) _airCarry -= dt;
        if (_airDrop > 0f) _airDrop -= dt;
        if (_airGuard > 0f) { _airGuard -= dt; KeepAboveGround(); }
        // 0.11.0: the reflexes turn the targets on every fixed step, and a frame can hold several (under 60 fps, or sped up). Without this each
        // extra step turned them again from where the last one left them, so reactions grew with a lower frame rate.
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            seg.TargetModelRotation = seg.AnimRotation; seg.TargetModelPosition = seg.AnimPosition; seg.TargetJointPosition = seg.AnimJoint;
        }
        if (_landT >= 0f)
        {
            _landT += dt;
            if (Mode != ActiveRagdollMode.StandingHitReaction || _landT > _land.SettleSeconds + 0.1f) _landT = -1f;
            else if (_land.DipOmega > 0f && _landT < LandSoftPeriods / _land.DipOmega)
                for (int side = 0; side < 2; side++)   // the knees stay soft down to the dip's bottom (muscle recovery would stiffen them first)
                    if (LegOk(side))
                        foreach (int i in new[] { _legs[side].Thigh, _legs[side].Calf })
                            _segments[i].MuscleHealth = MathF.Min(_segments[i].MuscleHealth, 1f - _landGive);
        }
        var sim = _world.Simulation;

        if (Mode == ActiveRagdollMode.StandingHitReaction)
        {
            UpdateSlopeStumble(dt);
            if (Mode == ActiveRagdollMode.StandingHitReaction)
            {
                if (!Kneeling && !Teetering) UpdateStep(dt);
                UpdateTeeter(dt);
                float shiftGoal = MathF.Max(MathF.Max(_stepW, Teetering ? 1f : 0f), Math.Clamp(LegBuckleDip / 1.5f, 0f, 1f));
                _hipShiftW += Math.Clamp(shiftGoal - _hipShiftW, -dt * 8f, dt * 8f);   // 0.13.1: the hips never jump over the foot in one frame
                ApplyStepIk();
                UpdateBalance(dt);
                if (Mode == ActiveRagdollMode.StandingHitReaction)
                {
                    FoldForLanding();
                    UpdateKneel(dt);
                    ApplyKneel();
                    UpdateFlinch(dt);
                    ApplyFlinch();
                    UpdateHeadGuard(dt);
                    UpdateWound(dt);
                    ApplyWoundIk();
                    ApplyStumbleWindmill(dt);
                    if (!Kneeling && !_guardUp) ApplyHeadGazeReflex();
                    ApplyHeadGuard();
                    UpdateStandingSupport();
                    UpdateMuscleRecovery(dt);
                    UpdateBlendWeightStanding(dt);
                }
            }
        }
        if (Mode == ActiveRagdollMode.BalanceLoss)
        {
            UpdateStandingSupport();     // horizontal-only soft leash beyond tether radius; zero upward pull
            if (TryStepSmpPolicy())
            {
                // Learned 30 Hz SMP policy drives the joints actively during recovery.
                for (int i = 0; i < _segments.Count; i++)
                    _segments[i].MuscleHealth = MathF.Max(_segments[i].MuscleHealth, 0.75f);
            }
            else
            {
                UpdateFallServos();
                if (FallStyle == 2 && _timeInState < 0.35f && _pelvisSegment >= 0)
                {
                    // A sustained twist (the joints soak up a single impulse within one step): torque on the pelvis and lower spine for 0.35 s.
                    var sim2 = _world.Simulation;
                    foreach (int i in new[] { _pelvisSegment, _byName.GetValueOrDefault("Bip01 Spine1", _pelvisSegment) })
                        sim2.Bodies.GetBodyReference(_segments[i].Body).ApplyAngularImpulse(new Vector3(0f, _spinSign * 700f * dt * _segments[i].Spec.MassKg, 0f));
                }
                UpdateBrace(dt);
                UpdateHang(dt);
                UpdateCurl(dt);
                UpdateGroundWrithe(dt);
                UpdateRoll(dt);
            }
            KeepOnGround(dt);
            KeepAtWall();
            _blendWeight = MathF.Min(1f, _blendWeight + dt * 8.5f);       // ~0.12 s crisp blend-in
            _fullBodyWeight = MathF.Min(1f, _fullBodyWeight + dt * 10f);  // ~0.10 s lower-body & root entry
            UpdateCarriedOff();
            if (_timeInState >= GroundSeconds) RecoverFromFall();
        }
        else if (Mode == ActiveRagdollMode.GuidedCollapse)
        {
            UpdateGuidedCollapseServos();
            UpdateGroundWrithe(dt);
            KeepAtWall();
            _blendWeight = MathF.Min(1f, _blendWeight + dt * 5.5f);
            _fullBodyWeight = MathF.Min(1f, _fullBodyWeight + dt * 6.5f);
        }
        else if (Mode == ActiveRagdollMode.GettingUp)
        {
            UpdateGettingUp(dt);
        }
        else if (Mode == ActiveRagdollMode.Airborne)
        {
            UpdateAir(dt);
        }

        // Update joint AngularServos toward the master animated relative orientations.
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            if (!seg.AngularServo.HasValue || seg.ParentIndex < 0) continue;

            var parent = _segments[seg.ParentIndex];
            Quaternion relTarget = RelTarget(parent.TargetModelRotation, seg.TargetModelRotation);

            float health = Math.Clamp(seg.MuscleHealth, 0f, 1f);
            float limb = Math.Clamp(LimbMuscle(seg), 0.05f, 3f);
            // 0.10.0: when a joint has gone limp in a fall/collapse (health <= 0.005), zero out the angular drive
            // so it stops fighting gravity and the floor (eliminates settled-ragdoll jitter and plastic stiffness).
            float maxForce = health <= 0.005f ? 0f : seg.Spec.BaseMaxForce * Tuning.MuscleStiffnessScale * health * limb;
            float hz = health <= 0.005f ? 0.5f : MathF.Max(0.5f, seg.Spec.BaseServoHz * Tuning.MuscleStiffnessScale * health * limb);

            sim.Solver.ApplyDescription(seg.AngularServo.Value, new AngularServo
            {
                TargetRelativeRotationLocalA = relTarget,
                ServoSettings = new ServoSettings(maximumSpeed: 40f, baseSpeed: 10f, maximumForce: maxForce),
                SpringSettings = new SpringSettings(hz, 1f),
            });
        }
        UpdatePins(dt);

        // Clear per-step contact flags right before Simulation.Timestep so PreStep readers (UpdateBrace / wall slump)
        // and PostStep readers both observe the previous step's narrow-phase contacts.
        for (int i = 0; i < _segments.Count; i++)
        {
            ref var tag = ref _world.GetTag(_segments[i].Body);
            tag.TouchedStatic = false;
            tag.TouchedOtherRig = false;
        }
    }

    /// <summary>Applies each body's pin: its target is where the animation has the body now; its force is the pin weight.</summary>
    void UpdatePins(float dt)
    {
        var sim = _world.Simulation;
        float recovery = 1f / MathF.Max(0.2f, Tuning.RecoverySeconds * 1.5f);   // the pull comes back a little after the muscles
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            if (seg.Pin < 1f) seg.Pin = MathF.Min(1f, seg.Pin + dt * recovery);
            if (!seg.PinServo.HasValue) continue;
            Vector3 target = _rootWorldPos + Vector3.Transform(seg.TargetModelPosition, _rootWorldRot);
            if (!RigBuild.Finite(target)) continue;
            sim.Solver.ApplyDescription(seg.PinServo.Value, new OneBodyLinearServo
            {
                LocalOffset = Vector3.Zero,
                Target = target,
                ServoSettings = new ServoSettings(maximumSpeed: 50f, baseSpeed: 0f, maximumForce: PinForce(seg)),
                SpringSettings = new SpringSettings(PinHz, 1f),
            });
        }
    }

    internal void PostStep(float dt)
    {
        if (_airDrop > 0f) KeepAboveGround();   // what is drawn, and what a knock-out starts from, is never in the ground
        // Collision-aware compliance: if a limb hits static geometry or another fighter hard, soften it slightly.
        for (int i = 1; i < _segments.Count; i++)
        {
            ref var tag = ref _world.GetTag(_segments[i].Body);
            if (tag.TouchedOtherRig)
                _segments[i].MuscleHealth = MathF.Min(_segments[i].MuscleHealth, 0.55f);
        }
    }

    void UpdateStandingSupport()
    {
        if (!_pelvisLinearSupport.HasValue || !_pelvisAngularSupport.HasValue || _segments.Count == 0)
            return;

        var sim = _world.Simulation;
        var pelvis = _segments[0];
        float buckleDip = LegBuckleDip;
        Vector3 targetWorldPos = _rootWorldPos + Vector3.Transform(pelvis.TargetModelPosition, _rootWorldRot);
        targetWorldPos.Y -= buckleDip;   // 0.12.0 leg-buckle drop (a landing's dip is in the target pose already: FoldForLanding)
        Quaternion targetWorldRot = Quaternion.Normalize(_rootWorldRot * pelvis.TargetModelRotation);
        if (buckleDip > 0.05f && _legBuckleSide >= 0)
        {
            // Subtle hip roll toward the buckled leg (Z-axis in model space).
            float roll = (_legBuckleSide == 0 ? 1f : -1f) * 0.16f * (buckleDip / MathF.Max(0.5f, _legBuckleMaxDip));
            targetWorldRot = Quaternion.Normalize(targetWorldRot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, roll));
        }

        // 0.10.0: during BalanceLoss, do NOT pull the pelvis upward or upright (that floated/suspended the character).
        // Apply only a gentle horizontal leash if the pelvis strays past 75% of TetherRadius, with zero vertical or angular force.
        if (Mode == ActiveRagdollMode.BalanceLoss)
        {
            var pelvisPos = sim.Bodies.GetBodyReference(pelvis.Body).Pose.Position;
            float dx = pelvisPos.X - targetWorldPos.X, dz = pelvisPos.Z - targetWorldPos.Z;
            float horizDist = MathF.Sqrt(dx * dx + dz * dz);
            float leashStart = _leash * 0.75f;
            float leashFrac = Math.Clamp((horizDist - leashStart) / MathF.Max(0.5f, _leash - leashStart), 0f, 1f);
            Vector3 horizTarget = new(targetWorldPos.X, pelvisPos.Y, targetWorldPos.Z);
            if (!RigBuild.Finite(horizTarget)) return;

            sim.Solver.ApplyDescription(_pelvisLinearSupport.Value, new OneBodyLinearServo
            {
                LocalOffset = Vector3.Zero,
                Target = horizTarget,
                ServoSettings = new ServoSettings(maximumSpeed: 30f, baseSpeed: 0f, maximumForce: 3500f * leashFrac),
                SpringSettings = new SpringSettings(3f, 1f),
            });
            sim.Solver.ApplyDescription(_pelvisAngularSupport.Value, new OneBodyAngularServo
            {
                TargetOrientation = targetWorldRot,
                ServoSettings = new ServoSettings(maximumSpeed: 0f, baseSpeed: 0f, maximumForce: 0f),
                SpringSettings = new SpringSettings(1f, 1f),
            });
            return;
        }

        // Standing: full support, softened while the body is loaded. GettingUp: gentle ramp (u^2) so physics tracks the rise without a spring explosion.
        bool gettingUp = Mode == ActiveRagdollMode.GettingUp;
        float upU = gettingUp ? GetUpProgress : 1f;
        float k = gettingUp ? upU * upU : Math.Clamp(_supportScale, 0.15f, 1f);
        float health = gettingUp ? 1f : pelvis.MuscleHealth;
        if (!RigBuild.Finite(targetWorldPos) || !RigBuild.Finite(targetWorldRot)) return;

        sim.Solver.ApplyDescription(_pelvisLinearSupport.Value, new OneBodyLinearServo
        {
            LocalOffset = Vector3.Zero,
            Target = targetWorldPos,
            ServoSettings = new ServoSettings(maximumSpeed: 60f, baseSpeed: gettingUp ? 0f : 15f, maximumForce: 18000f * health * k),
            SpringSettings = new SpringSettings(gettingUp ? 2f + 14f * upU : 16f, 1f),
        });

        sim.Solver.ApplyDescription(_pelvisAngularSupport.Value, new OneBodyAngularServo
        {
            TargetOrientation = targetWorldRot,
            ServoSettings = new ServoSettings(maximumSpeed: 30f, baseSpeed: gettingUp ? 0f : 8f, maximumForce: 14000f * health * k),
            SpringSettings = new SpringSettings(gettingUp ? 2f + 12f * upU : 14f, 1f),
        });
    }

    /// <summary>
    /// Balance loss (0.4.0). The load (recent damage) softens the pins and the pelvis support so a hard hit can push the body; when the physical centre of
    /// mass then strays past the animated feet by more than the threshold for 0.1 s, the muscles let go and the body falls, tethered to the real character.
    /// </summary>
    void UpdateBalance(float dt)
    {
        if (_supportScale >= 0.999f && _stepW <= 0f) _stepsInSequence = 0;
        _lossCooldown = MathF.Max(0f, _lossCooldown - dt);
        _knockCooldown = MathF.Max(0f, _knockCooldown - dt);
        _load = MathF.Max(0f, _load - dt * 0.55f);
        _supportScale = Math.Clamp(1.12f - _load, 0.15f, 1f);
        if (_supportScale < 0.999f) TotalStaggerFrames++;

        _excursion = MeasureExcursion();
        if (_supportScale < 0.999f)
        {
            if (!_seqActive) { _seqActive = true; _seqMinSupport = 1f; _seqPeakExc = 0f; _seqPeakBeyond = -99f; _seqSteps = 0; _seqTime = 0f; }
            _seqTime += dt; _seqMinSupport = MathF.Min(_seqMinSupport, _supportScale);
            _seqPeakExc = MathF.Max(_seqPeakExc, _excursion); _seqPeakBeyond = MathF.Max(_seqPeakBeyond, CaptureBeyond);
        }
        else if (_seqActive)
        {
            _seqActive = false; s_seqs++;
            Ev($"{Id} stagger over after {_seqTime:0.00} s: lowest support {_seqMinSupport:0.00}, peak centre-of-mass excursion {_seqPeakExc:0.0} (loses balance above {Tuning.BalanceThreshold:0.0}), " +
               $"peak capture point beyond feet {_seqPeakBeyond:0.0} (steps from {StepNeed:0.0}), steps {_seqSteps}, stayed up");
        }
        float effectiveBalance = MathF.Max(1f, Tuning.BalanceThreshold * RaceProfile.BalanceThresholdScale);
        bool beyond = !_slopeStumble.Active && !Kneeling && !Teetering && _excursion > effectiveBalance && _supportScale < 0.9f && _lossCooldown <= 0f;
        _excursionTime = beyond ? _excursionTime + dt : 0f;
        if (_excursionTime >= LossDebounce) EnterBalanceLoss();
    }

    /// <summary>Horizontal distance (world units) from the physical centre of mass to the support segment between the animated feet, less a margin.</summary>
    float MeasureExcursion()
    {
        if (_footL < 0 && _footR < 0)
        {
            for (int i = 0; i < _segments.Count; i++)
            {
                string n = _segments[i].Spec.BoneName;
                if (!n.Contains("Foot", StringComparison.OrdinalIgnoreCase)) continue;
                if (n.Contains(" L ", StringComparison.Ordinal)) _footL = i;
                else if (n.Contains(" R ", StringComparison.Ordinal)) _footR = i;
            }
            if (_footL < 0 && _footR < 0) { _footL = _footR = _pelvisSegment >= 0 ? _pelvisSegment : 0; }
            if (_footL < 0) _footL = _footR;
            if (_footR < 0) _footR = _footL;
        }
        var sim = _world.Simulation;
        Quaternion inv = Quaternion.Conjugate(_rootWorldRot);
        Vector3 sum = default; float mass = 0f;
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            Vector3 p = sim.Bodies.GetBodyReference(seg.Body).Pose.Position;
            sum += p * seg.Spec.MassKg; mass += seg.Spec.MassKg;
        }
        if (mass <= 0f) return 0f;
        Vector3 com = Vector3.Transform(sum / mass - _rootWorldPos, inv);
        Vector3 a = _segments[_footL].TargetModelPosition, b = _segments[_footR].TargetModelPosition;
        if (!RigBuild.Finite(com) || !RigBuild.Finite(a) || !RigBuild.Finite(b)) return 0f;
        // Horizontal (X, Z) closest point on the segment a-b.
        float abx = b.X - a.X, abz = b.Z - a.Z, l2 = abx * abx + abz * abz;
        float t = l2 > 1e-6f ? Math.Clamp(((com.X - a.X) * abx + (com.Z - a.Z) * abz) / l2, 0f, 1f) : 0f;
        float dx = com.X - (a.X + abx * t), dz = com.Z - (a.Z + abz * t);
        return MathF.Max(0f, MathF.Sqrt(dx * dx + dz * dz) - FootMargin);
    }

    /// <summary>0.11.0: how often one fall's get-up may be knocked back down, and the shorter time on the floor after that.</summary>
    public const int MaxGetUpKnockbacks = 1;
    const float KnockbackFallShare = 0.6f;
    int _getUpKnockbacks;
    float _fallShare = 1f;
    /// <summary>0.11.0: hits a rising character took without being knocked down again, all rigs.</summary>
    public static long TotalGetUpHitsRidden;

    void EnterBalanceLoss(bool knockedBack = false)
    {
        if (!knockedBack) _getUpKnockbacks = 0;
        _fallShare = knockedBack ? KnockbackFallShare : 1f;
        bool alreadyFull = Mode is ActiveRagdollMode.GuidedCollapse or ActiveRagdollMode.GettingUp or ActiveRagdollMode.Airborne || Landing || Kneeling;
        CatchUpBodies();
        Mode = ActiveRagdollMode.BalanceLoss;
        if (Kneeling) EndKneel();
        _guardUp = false; _guardT = 0f; _flinchT = 0f;
        PlanCurl();
        PlanGround();
        PlanWall();
        _stepLeg = -1; _stepW = 0f; _struckLeg = -1;
        _braceT = 0f; _braceAbsorbT = 0f; _braceContact = false; _braceStarted = false; _braceHitWall = false; _braceTargetWorld = default; _wallSlumpT = 0f; _wallSlumpNormal = default;
        _timeInState = 0f;
        _excursionTime = 0f;
        // 0.10.0: smooth blend-in instead of snapping straight to 0.65; lower body & root blend in over ~0.15 s.
        _blendWeight = MathF.Max(_blendWeight, 0.15f);
        _fullBodyWeight = alreadyFull ? 1f : 0f;
        TotalBalanceLosses++;

        ChooseFall(CharacterKey, _fallCount++, LastHitDirection, out int style, out float pace, out float spinSign);
        FallStyle = style; _fallPace = pace;
        TotalFallStyles[style]++;
        _spinSign = spinSign;
        if (!knockedBack) Ev($"{Id} LOST BALANCE: excursion {_excursion:0.0} (falls by itself above {Tuning.BalanceThreshold:0.0}), support {_supportScale:0.00}, load {_load:0.00}, style {FallStyleName(style)}, pace {pace:0.00}, steps taken in this stagger {_seqSteps}");
        _seqActive = false; s_seqs++; _teeterT = -1f;
    }

    void RecoverFromFall() => EnterGettingUp(fromCollapse: false);

    /// <summary>
    /// 0.10.0: captures the ragdoll's settled pose (bone rotations + root position) and detects face-up vs face-down orientation,
    /// then smoothly transitions through a staged crouch/push-up rise back to the live animated pose with zero root/leg teleport.
    /// </summary>
    void EnterGettingUp(bool fromCollapse)
    {
        if (_rolling) EndRoll("cut short");
        _getUpLiftAt = 0f; _getUpLift[0] = _getUpLift[1] = _bodyLift = 0f;
        var sim = _world.Simulation;
        Quaternion invRootRot = Quaternion.Conjugate(_rootWorldRot);
        if (_snapBoneRot.Length != _segments.Count) _snapBoneRot = new Quaternion[_segments.Count];

        Vector3 pelvisBoneModel = default;
        bool havePelvis = false;
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            sim.Awakener.AwakenBody(seg.Body);
            var pose = sim.Bodies.GetBodyReference(seg.Body).Pose;
            Quaternion qBody = Quaternion.Normalize(invRootRot * pose.Orientation);
            Vector3 centreModel = Vector3.Transform(pose.Position - _rootWorldPos, invRootRot);
            Quaternion boneRot = Quaternion.Normalize(qBody * Quaternion.Conjugate(seg.Cap));
            _snapBoneRot[i] = RigBuild.Finite(boneRot) ? boneRot : Quaternion.Normalize(seg.TargetModelRotation * Quaternion.Conjugate(seg.Cap));
            if (i == _pelvisSegment && RigBuild.Finite(centreModel))
            {
                pelvisBoneModel = centreModel + Vector3.Transform(seg.BoneOriginInBody, qBody);
                havePelvis = true;
            }
        }

        if (havePelvis)
        {
            Vector3 rp = pelvisBoneModel + _rootBoneOffsetToPelvis;
            // The same leash that WriteToBonePose applied on the last BalanceLoss frame (0.000 unit pop).
            if (!fromCollapse && RigBuild.Finite(_animRootPos)) rp = OnLeash(rp);
            _snapRootPos = RigBuild.Finite(rp) ? rp : _animRootPos;
        }
        else _snapRootPos = _animRootPos;

        // Detect supine (face-up) vs prone (face-down) + nearer roll shoulder from the chest's world orientation.
        int orientSeg = _chestSegment >= 0 ? _chestSegment : _pelvisSegment;
        if (orientSeg >= 0 && orientSeg < _segments.Count)
        {
            var orientPose = sim.Bodies.GetBodyReference(_segments[orientSeg].Body).Pose;
            Vector3 worldChestFwd = Vector3.Transform(_restChestFwdLocal, orientPose.Orientation);
            _getUpFaceUp = worldChestFwd.Y >= 0f;
            Vector3 worldRight = Vector3.Transform(Vector3.UnitX, orientPose.Orientation);
            _getUpRollSign = MathF.Abs(worldRight.Y) > 0.08f
                ? (worldRight.Y < 0f ? 1f : -1f)
                : ((CharacterKey & 1L) == 0L ? 1f : -1f);
        }
        else
        {
            _getUpFaceUp = true;
            _getUpRollSign = (CharacterKey & 1L) == 0L ? 1f : -1f;
        }

        // Sample actual ground height under settled pelvis so Stage 1-2 stay anchored to slopes/stairs.
        _getUpGroundYModel = _snapRootPos.Y;
        if (GroundModel(_snapRootPos.X, _snapRootPos.Z, out float gModel))
            _getUpGroundYModel = MathF.Min(_snapRootPos.Y, gModel + 1.6f);
        if (fromCollapse) _backLen = 0f; else PlanWalkBack();
        _walkLead = _getUpRollSign >= 0f ? 0 : 1;

        Mode = ActiveRagdollMode.GettingUp;
        _timeInState = 0f;
        _getUpT = 0f;
        _getUpAnimSeen = _getUpClipSeen = false;
        float baseDur = MathF.Max(0.35f, Tuning.GetUpSeconds);
        _getUpDuration = _getUpFaceUp ? baseDur * 1.18f : baseDur;
        _getUpFromCollapse = fromCollapse;
        _getUpShown = false;
        PlanWallGetUp(fromCollapse);
        _load = 0.25f;
        _lossCooldown = 1.0f;
        _blendWeight = MathF.Max(_blendWeight, 0.99f);
        _fullBodyWeight = 1f;
        CreatePelvisSupport();
        Ev($"{Id} getting up ({(_getUpFaceUp ? "face-up roll" : "face-down push-up")}, side {(_getUpRollSign > 0f ? "L" : "R")}, {(fromCollapse ? "from collapse" : FallStyleName(FallStyle))})");
    }

    // 0.13.3: the get-up blends turn the same way round from the first frame to the last. A plain Slerp picks the shorter way anew each frame,
    // so where the two poses were about half a turn apart a leg flipped over to the other side in one frame (up to 89 cm).
    Quaternion[] _getUpAnimPrev = [], _getUpClipPrev = [], _getUpTap = [];
    static readonly (float At, float Weight)[] GetUpTaps = [(-0.03f, 0.8f), (0.03f, 0.8f), (-0.06f, 0.4f), (0.06f, 0.4f)];
    const float GetUpTapSum = 1f + 2f * (0.8f + 0.4f);
    bool _getUpAnimSeen, _getUpClipSeen;
    float _getUpClipYaw;

    /// <summary>The recorded get-up at <paramref name="rawU"/>, turned to face the way the body fell (the turn is gone at 90 %), signs kept.</summary>
    bool SampleGetUpClip(PdClip clip, float rawU, out float rootY)
    {
        if (_clipSample is null || _clipSample.Length < clip.BoneCount) _clipSample = new Quaternion[clip.BoneCount];
        if (!clip.Sample(rawU, _clipSample, out rootY)) return false;
        // The recording is 1.7 to 3.9 s long and plays in well under one: averaged over a short stretch, its quickest steps do not whip.
        if (_getUpTap.Length != clip.BoneCount) _getUpTap = new Quaternion[clip.BoneCount];
        for (int t = 0; t < GetUpTaps.Length; t++)
        {
            clip.Sample(rawU + GetUpTaps[t].At, _getUpTap, out float y);
            float w = GetUpTaps[t].Weight; rootY += y * w;
            for (int i = 0; i < clip.BoneCount; i++) _clipSample[i] += _getUpTap[i] * (Quaternion.Dot(_clipSample[i], _getUpTap[i]) < 0f ? -w : w);
        }
        rootY /= GetUpTapSum;
        for (int i = 0; i < clip.BoneCount; i++) _clipSample[i] = Quaternion.Normalize(_clipSample[i]);
        if (_getUpClipPrev.Length != clip.BoneCount) { _getUpClipPrev = new Quaternion[clip.BoneCount]; _getUpClipSeen = false; }
        if (!_getUpClipSeen)
        {
            _getUpClipYaw = 0f;
            int p = _pelvisSegment;
            if (p >= 0 && p < clip.BoneCount && p < _snapBoneRot.Length)
            {
                Quaternion d = _snapBoneRot[p] * Quaternion.Conjugate(_clipSample[p]);
                float yaw = 2f * MathF.Atan2(d.Y, d.W);
                if (float.IsFinite(yaw)) _getUpClipYaw = MathF.IEEERemainder(yaw, MathF.Tau);
            }
        }
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _getUpClipYaw * (1f - SmoothStep(rawU / 0.9f)));
        for (int i = 0; i < clip.BoneCount; i++)
        {
            Quaternion q = Quaternion.Normalize(turn * _clipSample[i]);
            if (!RigBuild.Finite(q)) continue;
            Quaternion near = _getUpClipSeen ? _getUpClipPrev[i] : i < _snapBoneRot.Length ? _snapBoneRot[i] : q;
            _clipSample[i] = _getUpClipPrev[i] = Quaternion.Dot(near, q) < 0f ? -q : q;
        }
        _getUpClipSeen = true;
        return true;
    }

    /// <summary>Slerp the way round the signs say, never swapped to the other way.</summary>
    static Quaternion SlerpKept(Quaternion a, Quaternion b, float t)
    {
        float d = Math.Clamp(Quaternion.Dot(a, b), -1f, 1f), angle = MathF.Acos(d), sin = MathF.Sin(angle);
        if (sin < 1e-3f) return d > 0f ? Quaternion.Normalize(a * (1f - t) + b * t) : Quaternion.Normalize(Quaternion.Slerp(a, b, t));
        return Quaternion.Normalize(a * (MathF.Sin((1f - t) * angle) / sin) + b * (MathF.Sin(t * angle) / sin));
    }

    void UpdateGettingUp(float dt)
    {
        _getUpT += dt;
        float rawU = Math.Clamp(_getUpT / _getUpDuration, 0f, 1f);
        float u = SmoothStep(rawU);

        // Smoothly restore muscle tone and pins so the Bepu bodies follow the rise without a spring snap.
        // If a MotionLab PD clip (vid_01 prone get-up / vid_02 roll recovery) is loaded, drive Bepu AngularServo targets along the real mocap arc.
        var clip = ClipBank?.Get(_getUpFaceUp ? PdClipKind.RollRecovery : PdClipKind.ProneGetUp);
        bool haveClip = clip is not null && clip.BoneCount <= _segments.Count;
        float clipBell = haveClip ? MathF.Sin(MathF.PI * Math.Clamp((rawU - 0.06f) / 0.88f, 0f, 1f)) : 0f;
        // The plain animation, before the recording is mixed into the bodies' targets below: the drawn pose blends it with the recording itself.
        if (_getUpAnimPrev.Length != _segments.Count) { _getUpAnimPrev = new Quaternion[_segments.Count]; _getUpAnimSeen = false; }
        for (int i = 0; i < _segments.Count; i++)
        {
            Quaternion a = Quaternion.Normalize(_segments[i].TargetModelRotation * Quaternion.Conjugate(_segments[i].Cap));
            Quaternion near = _getUpAnimSeen ? _getUpAnimPrev[i] : i < _snapBoneRot.Length ? _snapBoneRot[i] : a;
            if (RigBuild.Finite(a)) _getUpAnimPrev[i] = Quaternion.Dot(near, a) < 0f ? -a : a;
            else if (!_getUpAnimSeen) _getUpAnimPrev[i] = near;
        }
        _getUpAnimSeen = true;
        if (haveClip && clipBell > 1e-3f)
        {
            if (SampleGetUpClip(clip!, rawU, out _))
            {
                PdClipSamples++;
                for (int i = 0; i < clip!.BoneCount && i < _segments.Count; i++)
                {
                    var seg = _segments[i];
                    Quaternion mocapTarget = Quaternion.Normalize(_clipSample![i] * seg.Cap);
                    if (RigBuild.Finite(mocapTarget))
                        seg.TargetModelRotation = SlerpKept(_getUpAnimPrev[i], _clipSample![i], clipBell * 0.75f) * seg.Cap;
                }
            }
        }
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            seg.MuscleHealth = MathF.Max(seg.MuscleHealth, u);
            seg.Pin = MathF.Max(seg.Pin, u);
        }
        UpdateStandingSupport();
        _blendWeight = 1f;
        _fullBodyWeight = 1f;

        if (_getUpT >= _getUpDuration && WalkedBack(dt))
        {
            Mode = ActiveRagdollMode.StandingHitReaction;
            _wall = default; _wallUp = false;
            _timeInState = 0f;
            _reactionRemaining = 0f;
            _blendWeight = 0f;   // at rawU == 1.0 the snapshot-blended pose equals the live animation (0 pop)
            _fullBodyWeight = 0f;
            _supportScale = 1f;
            if (!_getUpFromCollapse)
            {
                TotalFallRecoveries++;
                Ev($"{Id} got up after the fall ({FallStyleName(FallStyle)}, {(_getUpFaceUp ? "face-up" : "face-down")}): braced {(_braceStarted ? "yes" : "no")}, hand contact {(_braceContact ? "yes" : "no")}");
            }
        }
    }

    static float SmoothStep(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    /// <summary>
    /// 0.8.3: a standing reaction writes the upper body only (the animation keeps the feet planted), so a hit on a thigh, calf or foot showed
    /// nothing at all: a bolt in the leg was invisible. The struck leg's chain is written from the physics too, while the reaction lasts; its
    /// foot keeps its pin, so the leg jolts and comes back to the animation without the foot sliding away.
    /// </summary>
    bool IsStruckLegSegment(int i)
    {
        if (_struckLeg < 0 || !LegOk(_struckLeg)) return false;
        var l = _legs[_struckLeg];
        return i == l.Thigh || i == l.Calf || i == l.Foot;
    }

    bool IsSteppingLegSegment(int i)
    {
        if (_stepLeg < 0 || _stepW <= 0.01f || !LegOk(_stepLeg)) return false;
        var l = _legs[_stepLeg];
        return i == l.Thigh || i == l.Calf || i == l.Foot;
    }

    /// <summary>Ground height under a model-space point (x, z), as model-space Y; false when no ground is found within reach.</summary>
    bool GroundModel(float mx, float mz, out float gy)
    {
        gy = 0f;
        Vector3 w = _rootWorldPos + Vector3.Transform(new Vector3(mx, 0f, mz), _rootWorldRot);
        if (!_world.TryGroundHeight(w.X, w.Z, _rootWorldPos.Y + 6f, 40f, out float hit)) return false;
        gy = hit - _rootWorldPos.Y;
        return float.IsFinite(gy);
    }

    void FindArms()
    {
        if (_armsFound) return;
        _armsFound = true;
        for (int side = 0; side < 2; side++)
        {
            string c = side == 0 ? "L" : "R";
            _arms[side] = new Leg
            {
                Thigh = _byName.GetValueOrDefault($"Bip01 {c} UpperArm", -1),
                Calf = _byName.GetValueOrDefault($"Bip01 {c} Forearm", -1),
                Foot = _byName.GetValueOrDefault($"Bip01 {c} Hand", -1),
            };
        }
    }

    Vector3 JointWorld(SegmentRuntime seg)
    {
        var pose = _world.Simulation.Bodies.GetBodyReference(seg.Body).Pose;
        return pose.Position + Vector3.Transform(seg.BoneOriginInBody, pose.Orientation);
    }

    /// <summary>
    /// 0.12.0: returns the rig's physical centre of mass and linear velocity in world space (used by bystander bowling and tests).
    /// </summary>
    public bool TryGetMomentum(out Vector3 comWorld, out Vector3 velWorld)
    {
        comWorld = default;
        velWorld = default;
        if (_disposed || _segments.Count == 0) return false;
        var sim = _world.Simulation;
        Vector3 pos = default, vel = default;
        float mass = 0f;
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            var r = sim.Bodies.GetBodyReference(seg.Body);
            pos += r.Pose.Position * seg.Spec.MassKg;
            vel += r.Velocity.Linear * seg.Spec.MassKg;
            mass += seg.Spec.MassKg;
        }
        if (mass <= 0f) return false;
        comWorld = pos / mass;
        velWorld = vel / mass;
        return RigBuild.Finite(comWorld) && RigBuild.Finite(velWorld);
    }

    /// <summary>0.12.0: damps the rig's linear velocity after bowling into a bystander (equal-and-opposite impact feel).</summary>
    public void DampLinearVelocity(float factor)
    {
        if (_disposed || !_world.EnterMutation()) return;
        try
        {
            float k = Math.Clamp(factor, 0.1f, 1f);
            var sim = _world.Simulation;
            for (int i = 0; i < _segments.Count; i++)
            {
                var r = sim.Bodies.GetBodyReference(_segments[i].Body);
                r.Velocity.Linear *= k;
            }
        }
        finally { _world.ExitMutation(); }
    }

    /// <summary>
    /// Predictive arm bracing (0.6.0 / 0.12.0): traces the torso's predicted ballistic arc (p + v*t + 0.5*g*t^2) against StaticTiles
    /// (walls, railings, stairs, and ground) so the hands reach toward the actual upcoming wall or floor impact point, then absorb
    /// the slam with a brief spring-damper cushion on contact before going limp.
    /// </summary>
    void UpdateBrace(float dt)
    {
        FindArms();
        var sim = _world.Simulation;
        _braceT += dt;
        if (!_braceContact && _braceStarted && _braceT > 0.08f)
            for (int side = 0; side < 2 && !_braceContact; side++)
            {
                if (_arms[side].Foot < 0 || _arms[side].Calf < 0) continue;
                if (_world.GetTag(_segments[_arms[side].Foot].Body).TouchedStatic || _world.GetTag(_segments[_arms[side].Calf].Body).TouchedStatic)
                {
                    _braceContact = true;
                    _braceAbsorbT = 0f;
                    TotalBraceContacts++;
                    Ev($"{Id} brace: hand / forearm touched {(_braceHitWall ? "wall" : "ground")} after {_braceT:0.00} s");
                }
            }
        if (_braceHitWall && !_wall.Found && _wallSlumpT <= 0f && _braceT > 0.05f && AnyUpperBodyTouchedStatic())
        {
            // Wall-slam slump: kill elastic bounce off the wall so the body slides/slumps down the wall face.
            _wallSlumpT = 0.001f;
            TotalWallSlumps++;
            DampHorizontalBounce(_wallSlumpNormal);
            Ev($"{Id} wall-slam slump after {_braceT:0.00} s");
        }
        if (_wallSlumpT > 0f && _wallSlumpT < WallSlumpSeconds)
        {
            _wallSlumpT += dt;
            float slumpW = 1f - Math.Clamp(_wallSlumpT / WallSlumpSeconds, 0f, 1f);
            // Hunched shoulders + forward head droop while sliding down the wall.
            foreach (var name in new[] { "Bip01 Spine2", "Bip01 Neck", "Bip01 Head" })
                if (_byName.TryGetValue(name, out int si))
                {
                    var s = _segments[si];
                    s.TargetModelRotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.30f * slumpW) * s.TargetModelRotation);
                    s.MuscleHealth = MathF.Max(s.MuscleHealth, 0.25f * slumpW);
                }
        }
        if (_braceContact)
        {
            // Brief spring-damper absorption right after hand impact so the arms cushion the slam instead of going dead instantly.
            if (_braceAbsorbT < BraceAbsorbSeconds)
            {
                _braceAbsorbT += dt;
                float absorb = 0.72f * Math.Clamp(1f - _braceAbsorbT / BraceAbsorbSeconds, 0f, 1f);
                for (int a = 0; a < 2; a++)
                {
                    if (_arms[a].Thigh >= 0) _segments[_arms[a].Thigh].MuscleHealth = MathF.Max(_segments[_arms[a].Thigh].MuscleHealth, absorb);
                    if (_arms[a].Calf >= 0) _segments[_arms[a].Calf].MuscleHealth = MathF.Max(_segments[_arms[a].Calf].MuscleHealth, absorb);
                }
            }
            return;
        }
        if (!Tuning.ArmBracing && _braceT <= dt) Ev($"{Id} arm bracing is switched off in settings");
        if (!Tuning.ArmBracing || _braceT >= BraceSeconds || _segments.Count == 0) return;

        if (!TryGetMomentum(out Vector3 com, out Vector3 v)) return;
        Vector3 lean = com - _rootWorldPos; lean.Y = 0f;
        Vector3 dir = new(v.X + lean.X * 0.5f, 0f, v.Z + lean.Z * 0.5f);
        if (!RigBuild.Finite(dir) || dir.LengthSquared() < 1e-3f) { BraceNoDirection++; return; }
        dir = Vector3.Normalize(dir);

        // Predictive impact bracing:
        // 1) Check for a vertical wall/pillar/railing directly ahead of the falling torso along dir (within 8 u = 0.8 m).
        // 2) Otherwise trace the ballistic arc (p + v*t + 0.5*g*t^2) to find stairs/slopes/ground ahead.
        Vector3 contact = default;
        Vector3 lat = new(-dir.Z, 0f, dir.X);
        bool hitPredicted = false;
        bool hitWall = false;
        Vector3 wallOrigin = com + new Vector3(0f, 1.5f, 0f);
        if (_world.TryRaycast(wallOrigin, dir, 11.0f, out Vector3 wallPos, out Vector3 wallN) && wallN.Y < 0.65f)
        {
            hitPredicted = true;
            hitWall = true;
            _wallSlumpNormal = wallN;
            contact = wallPos + wallN * 0.35f;
            Vector3 tangent = Vector3.Cross(Vector3.UnitY, wallN);
            if (tangent.LengthSquared() > 1e-4f) lat = Vector3.Normalize(tangent);
        }
        else
        {
            Vector3 g = new(0f, HumanoidRigSpec.Gravity * 1.35f, 0f);
            Vector3 prevP = com;
            for (int step = 1; step <= 3; step++)
            {
                float t = step * 0.12f;
                Vector3 nextP = com + v * t + g * (0.5f * t * t);
                Vector3 seg = nextP - prevP;
                float segLen = seg.Length();
                if (segLen > 0.1f && _world.TryRaycast(prevP, seg, segLen + 1.5f, out Vector3 hitPos, out Vector3 hitN))
                {
                    hitPredicted = true;
                    hitWall = hitN.Y < 0.65f;
                    contact = hitPos + hitN * 0.35f;
                    if (!hitWall)
                    {
                        // Keep ground brace within comfortable arm reach ahead of CoM so hands plant down quickly.
                        Vector3 hOff = new(contact.X - com.X, 0f, contact.Z - com.Z);
                        float hDist = hOff.Length();
                        if (hDist > 2.6f)
                        {
                            contact.X = com.X + hOff.X * (2.6f / hDist);
                            contact.Z = com.Z + hOff.Z * (2.6f / hDist);
                        }
                    }
                    Vector3 tangent = Vector3.Cross(hitWall ? Vector3.UnitY : dir, hitN);
                    if (tangent.LengthSquared() > 1e-4f) lat = Vector3.Normalize(tangent);
                    break;
                }
                prevP = nextP;
            }
        }

        if (!hitPredicted)
        {
            float groundY = _rootWorldPos.Y + 0.4f;
            float contactX = com.X + dir.X * 2.2f, contactZ = com.Z + dir.Z * 2.2f;
            if (_world.TryGroundHeight(contactX, contactZ, _rootWorldPos.Y + 6f, 40f, out float gHit) && MathF.Abs(gHit - _rootWorldPos.Y) < 8f)
            { groundY = gHit + 0.4f; if (MathF.Abs(gHit - _rootWorldPos.Y) > 0.05f) TotalGroundAdjusts++; }
            contact = new(contactX, groundY, contactZ);
        }
        if (!RigBuild.Finite(contact)) return;
        _braceTargetWorld = contact;
        if (hitWall && !_braceHitWall) { _braceHitWall = true; TotalWallBraces++; }
        Vector3 toContact = contact - com;
        Vector3 handDrive = hitWall && toContact.LengthSquared() > 1e-4f
            ? Vector3.Normalize(toContact) * 24f
            : dir * 12f + new Vector3(0f, -24f, 0f);

        for (int a = 0; a < 2; a++)
        {
            var arm = _arms[a];
            if (arm.Thigh < 0 || arm.Calf < 0 || arm.Foot < 0) continue;
            var up = _segments[arm.Thigh]; var fo = _segments[arm.Calf]; var hd = _segments[arm.Foot];
            // The arm holds strength while it reaches and actively drives the hand toward the predicted impact point.
            up.MuscleHealth = MathF.Max(up.MuscleHealth, BraceMuscle);
            fo.MuscleHealth = MathF.Max(fo.MuscleHealth, BraceMuscle);
            hd.MuscleHealth = MathF.Max(hd.MuscleHealth, 0.5f);
            sim.Bodies.GetBodyReference(hd.Body).ApplyLinearImpulse(handDrive * dt * hd.Spec.MassKg);

            Vector3 shoulder = JointWorld(up), elbow = JointWorld(fo);
            float l1 = Vector3.Distance(up.TargetJointPosition, fo.TargetJointPosition);
            float l2 = Vector3.Distance(fo.TargetJointPosition, hd.TargetJointPosition);
            if (l1 < 0.1f || l2 < 0.1f || !RigBuild.Finite(shoulder) || !RigBuild.Finite(elbow)) continue;
            Vector3 goal = contact + lat * (a == 0 ? 1.5f : -1.5f);
            Vector3 toGoal = goal - shoulder;
            float d = toGoal.Length();
            if (d < 1e-3f) continue;
            Vector3 ax = toGoal / d;
            d = Math.Clamp(d, MathF.Abs(l1 - l2) + 0.05f, l1 + l2 - 0.02f);
            float aa = (l1 * l1 - l2 * l2 + d * d) / (2f * d);
            float hh = MathF.Sqrt(MathF.Max(0f, l1 * l1 - aa * aa));
            Vector3 pole = (elbow - shoulder) - ax * Vector3.Dot(elbow - shoulder, ax);
            pole = pole.LengthSquared() > 1e-6f ? Vector3.Normalize(pole) : lat * (a == 0 ? 1f : -1f);
            Vector3 elbowGoal = shoulder + ax * aa + pole * hh;
            Vector3 handGoal = shoulder + ax * d;
            if (!RigBuild.Finite(elbowGoal) || !RigBuild.Finite(handGoal)) continue;

            var upPose = sim.Bodies.GetBodyReference(up.Body).Pose;
            var foPose = sim.Bodies.GetBodyReference(fo.Body).Pose;
            Vector3 curUp = elbow - shoulder, curFo = JointWorld(hd) - elbow;
            if (curUp.LengthSquared() < 1e-4f || curFo.LengthSquared() < 1e-4f) continue;
            Quaternion wUp = Quaternion.Normalize(FromTo(Vector3.Normalize(curUp), Vector3.Normalize(elbowGoal - shoulder)) * upPose.Orientation);
            Quaternion wFo = Quaternion.Normalize(FromTo(Vector3.Normalize(curFo), Vector3.Normalize(handGoal - elbowGoal)) * foPose.Orientation);

            // The servos aim the bodies relative to their parent's target; undo the parent's gap between where it is and where its target is.
            var spine = _segments[up.ParentIndex];
            var spinePose = sim.Bodies.GetBodyReference(spine.Body).Pose;
            Quaternion spineTargetWorld = Quaternion.Normalize(_rootWorldRot * spine.TargetModelRotation);
            Quaternion deltaSpine = Quaternion.Normalize(spinePose.Orientation * Quaternion.Conjugate(spineTargetWorld));
            Quaternion invRoot = Quaternion.Conjugate(_rootWorldRot);
            up.TargetModelRotation = Quaternion.Normalize(invRoot * Quaternion.Conjugate(deltaSpine) * wUp);
            Quaternion upTargetWorld = Quaternion.Normalize(_rootWorldRot * up.TargetModelRotation);
            Quaternion deltaUp = Quaternion.Normalize(upPose.Orientation * Quaternion.Conjugate(upTargetWorld));
            fo.TargetModelRotation = Quaternion.Normalize(invRoot * Quaternion.Conjugate(deltaUp) * wFo);
        }
        if (!_braceStarted) { _braceStarted = true; TotalBraces++; Ev($"{Id} arms brace ({(hitWall ? "wall" : "ground")}): reaching for ({contact.X:0.0}, {contact.Y:0.0}, {contact.Z:0.0})"); }
    }

    bool AnyUpperBodyTouchedStatic()
    {
        for (int side = 0; side < 2; side++)
        {
            if (_arms[side].Foot >= 0 && _world.GetTag(_segments[_arms[side].Foot].Body).TouchedStatic) return true;
            if (_arms[side].Calf >= 0 && _world.GetTag(_segments[_arms[side].Calf].Body).TouchedStatic) return true;
            if (_arms[side].Thigh >= 0 && _world.GetTag(_segments[_arms[side].Thigh].Body).TouchedStatic) return true;
        }
        foreach (var name in new[] { "Bip01 Spine2", "Bip01 Spine1", "Bip01 Head" })
            if (_byName.TryGetValue(name, out int si) && _world.GetTag(_segments[si].Body).TouchedStatic)
                return true;
        return false;
    }

    void FindLegs()
    {
        if (_legsFound) return;
        _legsFound = true;
        for (int side = 0; side < 2; side++)
        {
            string c = side == 0 ? "L" : "R";
            _legs[side] = new Leg
            {
                Thigh = _byName.GetValueOrDefault($"Bip01 {c} Thigh", -1),
                Calf = _byName.GetValueOrDefault($"Bip01 {c} Calf", -1),
                Foot = _byName.GetValueOrDefault($"Bip01 {c} Foot", -1),
            };
        }
    }

    bool LegOk(int side) => _legs[side].Thigh >= 0 && _legs[side].Calf >= 0 && _legs[side].Foot >= 0;

    /// <summary>
    /// Capture point: where the centre of mass will be when it has fallen over, x + v * sqrt(h / g). When it lies beyond the animated feet the nearer foot
    /// takes a step toward it (up to 0.7 m, three steps per stagger), as a 0.3 s arc; then the leg eases back to the animation.
    /// </summary>
    void UpdateStep(float dt)
    {
        FindLegs();
        _stepCooldown = MathF.Max(0f, _stepCooldown - dt);
        if (_stepLeg >= 0)
        {
            _stepT += dt;
            TotalStepFrames++;
            float dur = _slopeStumble.Active ? _slopeStepDuration : StepTime;
            if (_stepT >= dur) _stepW = MathF.Max(0f, 1f - (_stepT - dur) / StepSettleSeconds);
            if (_stepW <= 0f) { _stepLeg = -1; _stepCooldown = _slopeStumble.Active ? 0.03f : 0.08f; }
            else _reactionRemaining = MathF.Max(_reactionRemaining, 0.25f);   // keep the pose blended in while a foot is placed
            return;
        }
        if (_supportScale >= 0.95f) { StepSkips[0]++; return; }
        if (_stepCooldown > 0f) { StepSkips[1]++; return; }
        int maxSteps = _slopeStumble.Active ? SlopeStumbleRules.MaxScrambleSteps : (int)MaxStepsPerSequence;
        if (_stepsInSequence >= maxSteps) { StepSkips[2]++; return; }
        if (!LegOk(0) || !LegOk(1) || _segments.Count == 0) { StepSkips[3]++; return; }

        var sim = _world.Simulation;
        Quaternion inv = Quaternion.Conjugate(_rootWorldRot);
        Vector3 pos = default, vel = default; float mass = 0f;
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            var r = sim.Bodies.GetBodyReference(seg.Body);
            pos += r.Pose.Position * seg.Spec.MassKg; vel += r.Velocity.Linear * seg.Spec.MassKg; mass += seg.Spec.MassKg;
        }
        if (mass <= 0f) { StepSkips[5]++; return; }
        Vector3 com = Vector3.Transform(pos / mass - _rootWorldPos, inv);
        Vector3 v = Vector3.Transform(vel / mass, inv);
        if (!RigBuild.Finite(com) || !RigBuild.Finite(v)) return;

        Vector3 footL = _segments[_legs[0].Foot].TargetJointPosition, footR = _segments[_legs[1].Foot].TargetJointPosition;
        float h = MathF.Max(5f, com.Y - MathF.Min(footL.Y, footR.Y));
        float k = MathF.Sqrt(h / 98.1f);
        float cx = com.X + v.X * k, cz = com.Z + v.Z * k;

        float abx = footR.X - footL.X, abz = footR.Z - footL.Z, l2 = abx * abx + abz * abz;
        float t = l2 > 1e-6f ? Math.Clamp(((cx - footL.X) * abx + (cz - footL.Z) * abz) / l2, 0f, 1f) : 0f;
        float dx = cx - (footL.X + abx * t), dz = cz - (footL.Z + abz * t);
        float beyond = MathF.Sqrt(dx * dx + dz * dz) - FootMargin;
        CaptureBeyond = beyond;
        if (beyond < StepNeed) { StepSkips[4]++; return; }

        // The foot nearer the capture point steps.
        float dL = (cx - footL.X) * (cx - footL.X) + (cz - footL.Z) * (cz - footL.Z);
        float dR = (cx - footR.X) * (cx - footR.X) + (cz - footR.Z) * (cz - footR.Z);
        int side = dL <= dR ? 0 : 1;
        Vector3 from = side == 0 ? footL : footR;
        float ox = cx - from.X, oz = cz - from.Z, od = MathF.Sqrt(ox * ox + oz * oz);
        if (od < 1e-3f) return;
        float len = MathF.Min(StepMax, od);
        _stepFrom = from;
        _stepTo = new Vector3(from.X + ox / od * len, from.Y, from.Z + oz / od * len);
        if (!StepStaysOnLedge(from, ref _stepTo)) return;
        // Ground IK: the foot lands at the ankle height the ground there asks for (ground under the step's end minus ground under the foot now).
        if (GroundModel(from.X, from.Z, out float gFrom) && GroundModel(_stepTo.X, _stepTo.Z, out float gTo))
        {
            _stepTo.Y = from.Y + Math.Clamp(gTo - gFrom, -StepGroundRange, StepGroundRange);
            if (MathF.Abs(gTo - gFrom) > 0.05f) { TotalGroundAdjusts++; Ev($"{Id} ground IK: step lands {gTo - gFrom:0.0} {(gTo > gFrom ? "higher" : "lower")} than the foot stands"); }
        }
        else
        {
            NoGround++; if (NoGround <= 5) Ev($"{Id} ground IK: no ground found under the step, flat assumed");
        }
        _stepLeg = side; _stepT = 0f; _stepW = 1f; _stepsInSequence++;
        if (_slopeStumble.Active) _slopeStepsTaken++;
        _load = MathF.Max(0f, _load - 0.25f);          // a placed foot takes some of the push
        _segments[_legs[side].Thigh].MuscleHealth = MathF.Max(_segments[_legs[side].Thigh].MuscleHealth, 0.8f);
        _segments[_legs[side].Calf].MuscleHealth = MathF.Max(_segments[_legs[side].Calf].MuscleHealth, 0.8f);
        _segments[_legs[side].Foot].MuscleHealth = MathF.Max(_segments[_legs[side].Foot].MuscleHealth, 0.8f);
        _reactionRemaining = MathF.Max(_reactionRemaining, StepTime + StepSettleSeconds);
        TotalSteps++; _seqSteps++;
        Ev($"{Id} stumble step {_stepsInSequence}/{MaxStepsPerSequence}: {(side == 0 ? "left" : "right")} foot, capture point {beyond:0.0} beyond the feet, ankle ({_stepFrom.X:0.0}, {_stepFrom.Z:0.0}) -> ({_stepTo.X:0.0}, {_stepTo.Z:0.0}), height change {_stepTo.Y - _stepFrom.Y:0.0}, support {_supportScale:0.00}");
    }

    /// <summary>
    /// 0.12.0: while scrambling down a 22..48 deg slope, leans the torso backward to brake, drives downhill capture-point
    /// momentum for rapid scramble steps, and either catches footing cleanly (Recovered) or spills into BalanceLoss (Spilled).
    /// </summary>
    void UpdateSlopeStumble(float dt)
    {
        if (!_slopeStumble.Active) return;
        Vector3 groundN = _world.TryGroundSurface(_rootWorldPos.X, _rootWorldPos.Z, _rootWorldPos.Y + 8f, 30f, out _, out var n)
            ? n : Vector3.UnitY;
        var so = SlopeStumbleRules.Step(ref _slopeStumble, groundN, _slopeStepsTaken, dt);
        _slopeStepDuration = so.StepDurationSeconds;

        if (so.Outcome == SlopeStumbleOutcome.Recovered)
        {
            TotalSlopeRecoveries++;
            _load = MathF.Min(_load, 0.25f);
            Ev($"{Id} slope stumble: caught footing after {_slopeStepsTaken} steps on {so.SlopeDeg:0.0} deg slope");
            return;
        }
        if (so.Outcome == SlopeStumbleOutcome.Spilled)
        {
            TotalSlopeSpills++;
            Ev($"{Id} slope stumble: lost footing on {so.SlopeDeg:0.0} deg slope -> braced fall");
            EnterBalanceLoss();
            return;
        }

        // Scrambling: keep stagger active so arms windmill and rapid downhill steps keep firing.
        _load = MathF.Max(_load, 0.62f);
        _reactionRemaining = MathF.Max(_reactionRemaining, 0.35f);
        if (_byName.TryGetValue("Bip01 Spine2", out int si))
        {
            var chest = _segments[si];
            // Gentle downhill carry so capture-point steps keep chaining down the slope.
            _world.Simulation.Bodies.GetBodyReference(chest.Body)
                .ApplyLinearImpulse(so.DownhillDir * (so.ScrambleSpeed * 0.18f * dt * chest.Spec.MassKg));

            // Braking backward lean opposite the downhill direction in model space.
            Vector3 downModel = Vector3.Transform(so.DownhillDir, Quaternion.Conjugate(_rootWorldRot));
            downModel.Y = 0f;
            if (downModel.LengthSquared() > 1e-4f)
            {
                Vector3 leanAxis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, -downModel));
                Quaternion qBrake = Quaternion.CreateFromAxisAngle(leanAxis, so.BrakeLeanRad);
                chest.TargetModelRotation = Quaternion.Normalize(qBrake * chest.TargetModelRotation);
                if (_byName.TryGetValue("Bip01 Spine1", out int s1))
                    _segments[s1].TargetModelRotation = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, qBrake, 0.55f) * _segments[s1].TargetModelRotation);
            }
        }
    }

    /// <summary>Moves the stepping leg's servo and pin targets with a two-bone IK from the hip to the step's ankle (knee toward the animated knee's side).</summary>
    void ApplyStepIk()
    {
        if (_stepLeg < 0 || _stepW <= 0.001f || !LegOk(_stepLeg)) return;
        var leg = _legs[_stepLeg];
        var th = _segments[leg.Thigh]; var ca = _segments[leg.Calf]; var ft = _segments[leg.Foot];
        Vector3 hip = th.TargetJointPosition, knee0 = ca.TargetJointPosition, ankle0 = ft.TargetJointPosition;
        float l1 = Vector3.Distance(hip, knee0), l2 = Vector3.Distance(knee0, ankle0);
        if (l1 < 0.1f || l2 < 0.1f) return;

        float u = Math.Clamp(_stepT / StepTime, 0f, 1f);
        float e = u * u * (3f - 2f * u);
        Vector3 planted = Vector3.Lerp(_stepFrom, _stepTo, e) + new Vector3(0f, StepLift * MathF.Sin(MathF.PI * u), 0f);
        Vector3 goal = Vector3.Lerp(ankle0, planted, Math.Clamp(_stepW, 0f, 1f));

        Vector3 toGoal = goal - hip;
        float d = toGoal.Length();
        if (d < 1e-3f) return;
        Vector3 ax = toGoal / d;
        d = Math.Clamp(d, MathF.Abs(l1 - l2) + 0.05f, l1 + l2 - 0.02f);
        Vector3 ankle = hip + ax * d;
        float a = (l1 * l1 - l2 * l2 + d * d) / (2f * d);
        float hh = MathF.Sqrt(MathF.Max(0f, l1 * l1 - a * a));
        Vector3 pole = (knee0 - hip) - ax * Vector3.Dot(knee0 - hip, ax);
        pole = pole.LengthSquared() > 1e-6f ? Vector3.Normalize(pole) : Vector3.UnitZ;
        Vector3 knee = hip + ax * a + pole * hh;
        if (!RigBuild.Finite(knee) || !RigBuild.Finite(ankle)) return;

        Quaternion qT = FromTo(Vector3.Normalize(knee0 - hip), Vector3.Normalize(knee - hip));
        Quaternion qC = FromTo(Vector3.Normalize(ankle0 - knee0), Vector3.Normalize(ankle - knee));
        th.TargetModelRotation = Quaternion.Normalize(qT * th.TargetModelRotation);
        th.TargetModelPosition = hip + Vector3.Transform(th.TargetModelPosition - hip, qT);
        ca.TargetModelRotation = Quaternion.Normalize(qC * ca.TargetModelRotation);
        ca.TargetModelPosition = knee + Vector3.Transform(ca.TargetModelPosition - knee0, qC);
        ca.TargetJointPosition = knee;
        ft.TargetModelPosition += ankle - ankle0;
        ft.TargetJointPosition = ankle;
        // The foot's own bone turns with the shin, so the sole stays level while the leg swings.
        ft.TargetModelRotation = Quaternion.Normalize(qC * ft.TargetModelRotation);
        th.Pin = MathF.Max(th.Pin, 0.7f); ca.Pin = MathF.Max(ca.Pin, 0.7f); ft.Pin = MathF.Max(ft.Pin, 0.9f);
    }

    void UpdateWound(float dt)
    {
        if (_woundKind != WoundKind.None)
        {
            _woundT += dt;
            if (_woundT >= _woundDuration) { _woundKind = WoundKind.None; _woundArm = -1; }
        }
        if (_legBuckleSide >= 0)
        {
            _legBuckleT += dt;
            if (_legBuckleT >= _legBuckleDuration) _legBuckleSide = -1;
        }
    }

    /// <summary>
    /// 0.12.0: drives a clutching hand toward the struck wound site (stomach, chest, head, opposite arm) via 2-bone model-space IK,
    /// and curls the spine forward around abdominal/chest impacts.
    /// </summary>
    void ApplyWoundIk()
    {
        if (_woundKind == WoundKind.None || _woundDuration <= 0f || _woundT >= _woundDuration) return;
        float u = Math.Clamp(_woundT / _woundDuration, 0f, 1f);
        float w = MathF.Sin(MathF.PI * u) * _woundSeverity;
        if (w <= 0.02f) return;

        // Abdominal / chest hunch around the impact (starts after initial 0.12 s impact whip so the struck spine still recoils freely).
        if (_woundKind is WoundKind.Stomach or WoundKind.Chest && _woundT > 0.12f)
        {
            float curl = (_woundKind == WoundKind.Stomach ? 0.34f : 0.22f) * w;
            foreach (var name in new[] { "Bip01 Spine1", "Bip01 Spine2" })
            {
                if (!_byName.TryGetValue(name, out int si)) continue;
                var s = _segments[si];
                s.TargetModelRotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitX, curl) * s.TargetModelRotation);
                s.MuscleHealth = MathF.Max(s.MuscleHealth, 0.45f * w);
            }
        }
        else if (_woundKind == WoundKind.Head && _byName.TryGetValue("Bip01 Head", out int hi))
        {
            var head = _segments[hi];
            head.TargetModelRotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.22f * w) * head.TargetModelRotation);
        }

        if (_woundArm < 0) return;
        // Two-handed / ranged fighters keep their grip on light-to-moderate hits; only massive blows break grip to clutch a wound.
        if (WeaponStance is WeaponStanceKind.TwoHanded or WeaponStanceKind.Ranged && _woundSeverity < 0.90f) return;
        FindArms();
        var arm = _arms[_woundArm];
        if (arm.Thigh < 0 || arm.Calf < 0 || arm.Foot < 0) return;

        // Target point in model space (slightly forward +Z so the hand rests on the outside of the torso/face, not inside).
        string targetBone = _woundKind switch
        {
            WoundKind.Stomach => "Bip01 Spine1",
            WoundKind.Chest => "Bip01 Spine2",
            WoundKind.Head => "Bip01 Head",
            WoundKind.LeftArm => "Bip01 L Forearm",
            WoundKind.RightArm => "Bip01 R Forearm",
            _ => "",
        };
        if (targetBone.Length == 0 || !_byName.TryGetValue(targetBone, out int ti)) return;
        Vector3 woundSpot = _segments[ti].TargetModelPosition + new Vector3(0f, _woundKind == WoundKind.Head ? -0.3f : 0.2f, 1.35f);
        if (!RigBuild.Finite(woundSpot)) return;

        var up = _segments[arm.Thigh];
        var fo = _segments[arm.Calf];
        var hd = _segments[arm.Foot];
        Vector3 shoulder = up.TargetJointPosition, elbow0 = fo.TargetJointPosition, hand0 = hd.TargetJointPosition;
        float l1 = Vector3.Distance(shoulder, elbow0), l2 = Vector3.Distance(elbow0, hand0);
        if (l1 < 0.1f || l2 < 0.1f) return;

        Vector3 goal = Vector3.Lerp(hand0, woundSpot, Math.Clamp(w, 0f, 1f));
        Vector3 toGoal = goal - shoulder;
        float d = toGoal.Length();
        if (d < 1e-3f) return;
        Vector3 ax = toGoal / d;
        d = Math.Clamp(d, MathF.Abs(l1 - l2) + 0.05f, l1 + l2 - 0.02f);
        float aa = (l1 * l1 - l2 * l2 + d * d) / (2f * d);
        float hh = MathF.Sqrt(MathF.Max(0f, l1 * l1 - aa * aa));
        // Elbow bends outward and slightly down (natural clutching posture).
        Vector3 outHint = new(_woundArm == 0 ? 1f : -1f, -0.5f, 0.2f);
        Vector3 pole = outHint - ax * Vector3.Dot(outHint, ax);
        pole = pole.LengthSquared() > 1e-6f ? Vector3.Normalize(pole) : Vector3.UnitY;
        Vector3 elbow = shoulder + ax * aa + pole * hh;
        Vector3 hand = shoulder + ax * d;
        if (!RigBuild.Finite(elbow) || !RigBuild.Finite(hand)) return;

        Quaternion qU = FromTo(Vector3.Normalize(elbow0 - shoulder), Vector3.Normalize(elbow - shoulder));
        Quaternion qF = FromTo(Vector3.Normalize(hand0 - elbow0), Vector3.Normalize(hand - elbow));
        up.TargetModelRotation = Quaternion.Normalize(qU * up.TargetModelRotation);
        fo.TargetModelRotation = Quaternion.Normalize(qF * fo.TargetModelRotation);
        up.MuscleHealth = MathF.Max(up.MuscleHealth, 0.78f);
        fo.MuscleHealth = MathF.Max(fo.MuscleHealth, 0.78f);
        up.Pin = MathF.Max(up.Pin, 0.55f);
        fo.Pin = MathF.Max(fo.Pin, 0.65f);
    }

    /// <summary>
    /// 0.12.0: during stagger or stumble-steps, the free arm(s) fling outward and slightly upward to counter-balance the shifting CoM.
    /// </summary>
    void ApplyStumbleWindmill(float dt)
    {
        float stagger = Math.Clamp((0.95f - _supportScale) / 0.55f, 0f, 1f);
        float w = MathF.Max(MathF.Max(stagger, _stepW), TeeterWeight);
        if (w <= 0.05f) return;

        _windmillPhase += dt * (Teetering ? 11f : 7.5f);
        // 0.12.0: when MotionLab vid_05 (pivot/strafe) PD clip is loaded, blend real athletic torso/pelvis/arm pivot targets during staggers.
        if (ClipBank?.Get(PdClipKind.PivotStrafe) is { } pivotClip && pivotClip.BoneCount <= _segments.Count)
        {
            _pivotPhase = (_pivotPhase + dt / MathF.Max(0.4f, pivotClip.DurationSeconds)) % 1f;
            if (_clipSample is null || _clipSample.Length < pivotClip.BoneCount) _clipSample = new Quaternion[pivotClip.BoneCount];
            if (pivotClip.Sample(_pivotPhase, _clipSample, out _))
            {
                PdClipSamples++;
                float pw = 0.30f * w;
                for (int i = 0; i < pivotClip.BoneCount && i < _segments.Count; i++)
                {
                    var seg = _segments[i];
                    if (seg.Spec.Region is not (BodyRegion.LowerSpine or BodyRegion.UpperSpine or BodyRegion.LeftArm or BodyRegion.RightArm))
                        continue;
                    if (_woundArm == 0 && seg.Spec.Region == BodyRegion.LeftArm && ActiveWound != WoundKind.None) continue;
                    if (_woundArm == 1 && seg.Spec.Region == BodyRegion.RightArm && ActiveWound != WoundKind.None) continue;
                    Quaternion mocapTarget = Quaternion.Normalize(_clipSample[i] * seg.Cap);
                    if (RigBuild.Finite(mocapTarget))
                        seg.TargetModelRotation = Quaternion.Normalize(Quaternion.Slerp(seg.TargetModelRotation, mocapTarget, pw));
                }
            }
        }
        FindArms();
        bool clutching = ActiveWound != WoundKind.None && !(WeaponStance is WeaponStanceKind.TwoHanded or WeaponStanceKind.Ranged && _woundSeverity < 0.90f);
        for (int side = 0; side < 2; side++)
        {
            if (clutching && side == _woundArm) continue; // clutching arm stays on the wound
            var arm = _arms[side];
            if (arm.Thigh < 0 || arm.Calf < 0) continue;

            // Weapon-aware stagger retention: armed hands resist wild windmilling and keep grip tension on their weapon.
            float windmillScale = 1f;
            float gripMuscle = 0.65f * w;
            float gripPin = 0f;
            if (WeaponStance == WeaponStanceKind.OneHanded && side == 1)
            {
                windmillScale = 0.35f;
                gripMuscle = MathF.Max(gripMuscle, 0.58f);
                gripPin = 0.48f;
            }
            else if (WeaponStance == WeaponStanceKind.TwoHanded)
            {
                windmillScale = 0.18f;
                gripMuscle = MathF.Max(gripMuscle, 0.70f);
                gripPin = 0.60f;
            }
            else if (WeaponStance == WeaponStanceKind.Ranged)
            {
                windmillScale = 0.14f;
                gripMuscle = MathF.Max(gripMuscle, 0.74f);
                gripPin = 0.65f;
            }

            float sign = side == 0 ? 1f : -1f;
            if (Teetering && windmillScale == 1f)
            {
                // 0.16.0: at an edge the free arms go out to the sides and circle, half a turn apart.
                float turn = _windmillPhase + side * MathF.PI, tw = MathF.Min(1f, TeeterWeight * 1.25f);
                Vector3 shoulder = _segments[arm.Thigh].TargetJointPosition;
                Reach(arm, shoulder + new Vector3((side == 0 ? 1f : -1f) * 4.2f, 0.8f + 2.6f * MathF.Cos(turn), 0.4f + 2.6f * MathF.Sin(turn)), tw, new Vector3(0f, -1f, -2f));
                Tone(arm.Thigh, 0.9f * tw, 0.6f * tw); Tone(arm.Calf, 0.9f * tw, 0.6f * tw);
                continue;
            }

            float swing = MathF.Sin(_windmillPhase + side * 2.1f);
            // Abduct outward around Z + slight forward/back counter-swing around X.
            float abduct = sign * (0.42f + 0.22f * swing) * w * windmillScale;
            float pitch = (-0.28f + 0.26f * MathF.Cos(_windmillPhase + side * 1.7f)) * w * windmillScale;
            Quaternion delta = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, abduct) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch));
            var up = _segments[arm.Thigh];
            var fo = _segments[arm.Calf];
            up.TargetModelRotation = Quaternion.Normalize(delta * up.TargetModelRotation);
            up.MuscleHealth = MathF.Max(up.MuscleHealth, gripMuscle);
            if (gripPin > 0f)
            {
                fo.MuscleHealth = MathF.Max(fo.MuscleHealth, gripMuscle);
                up.Pin = MathF.Max(up.Pin, gripPin);
                fo.Pin = MathF.Max(fo.Pin, gripPin);
            }
        }
    }

    /// <summary>
    /// 0.12.0: when an already-downed or collapsed body takes a new hit, briefly pulse spine/limb muscle tone so they visibly flinch/curl instead of staying dead-limp.
    /// </summary>
    void UpdateGroundWrithe(float dt)
    {
        if (_writheDuration <= 0f || _writheT >= _writheDuration) return;
        _writheT += dt;
        float u = Math.Clamp(_writheT / _writheDuration, 0f, 1f);
        float pulse = MathF.Sin(MathF.PI * u);
        if (pulse <= 0.01f) return;

        float tone = 0.42f * pulse;
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            if (seg.Spec.Region is BodyRegion.UpperSpine or BodyRegion.LowerSpine or BodyRegion.Head)
            {
                seg.MuscleHealth = MathF.Max(seg.MuscleHealth, tone);
                seg.TargetModelRotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.35f * pulse) * seg.TargetModelRotation);
            }
            else if (seg.Spec.Region is BodyRegion.LeftArm or BodyRegion.RightArm)
            {
                seg.MuscleHealth = MathF.Max(seg.MuscleHealth, tone * 0.85f);
            }
        }
    }

    /// <summary>0.12.0: damps velocity component bouncing away from a wall normal so wall impacts slump/slide instead of rebounding.</summary>
    void DampHorizontalBounce(Vector3 wallNormal)
    {
        Vector3 n = new(wallNormal.X, 0f, wallNormal.Z);
        if (n.LengthSquared() < 1e-4f) return;
        n = Vector3.Normalize(n);
        var sim = _world.Simulation;
        for (int i = 0; i < _segments.Count; i++)
        {
            var r = sim.Bodies.GetBodyReference(_segments[i].Body);
            Vector3 v = r.Velocity.Linear;
            float vn = Vector3.Dot(v, n);
            if (vn > 0f) v -= n * (vn * 0.85f); // kill rebound away from wall
            v.X *= 0.45f; v.Z *= 0.45f;          // heavy friction against wall face so body slides down
            r.Velocity.Linear = v;
        }
    }

    /// <summary>
    /// 0.12.0: Euphoria head stabilization &amp; gaze-at-impact reflex — during staggers, stumble-steps, or wound reactions,
    /// keeps the head/neck gently turned toward the incoming blow direction (clamped to anatomical neck yaw ±42 deg)
    /// and counter-stabilized toward the horizon.
    /// </summary>
    void ApplyHeadGazeReflex()
    {
        if (SecondsSinceHit > 1.1f || LastHitDirection.LengthSquared() < 1e-4f) return;
        if (!_byName.TryGetValue("Bip01 Head", out int headIdx)) return;

        float fade = Math.Clamp(1f - SecondsSinceHit / 1.1f, 0f, 1f);
        float stagger = Math.Clamp((0.98f - _supportScale) / 0.50f, 0f, 1f);
        float w = MathF.Max(stagger, MathF.Max(_stepW, ActiveWound != WoundKind.None ? 0.65f : 0f)) * fade;
        if (w <= 0.05f) return;

        // Threat/attacker is opposite the blow's travel direction.
        Vector3 lookWorld = -LastHitDirection;
        Vector3 lookModel = Vector3.Transform(lookWorld, Quaternion.Conjugate(_rootWorldRot));
        float flatLen = MathF.Sqrt(lookModel.X * lookModel.X + lookModel.Z * lookModel.Z);
        if (flatLen < 1e-3f) return;

        float yaw = Math.Clamp(MathF.Atan2(lookModel.X, lookModel.Z), -0.73f, 0.73f); // ±42 deg comfortable neck turn
        float pitch = Math.Clamp(-MathF.Asin(Math.Clamp(lookModel.Y / MathF.Sqrt(flatLen * flatLen + lookModel.Y * lookModel.Y), -1f, 1f)), -0.35f, 0.35f);

        if (_byName.TryGetValue("Bip01 Neck", out int neckIdx))
        {
            var neck = _segments[neckIdx];
            Quaternion qNeck = Quaternion.Normalize(
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw * 0.40f * w)
                * Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch * 0.35f * w));
            neck.TargetModelRotation = Quaternion.Normalize(qNeck * neck.TargetModelRotation);
            neck.MuscleHealth = MathF.Max(neck.MuscleHealth, 0.60f * w);
        }
        var head = _segments[headIdx];
        Quaternion qHead = Quaternion.Normalize(
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw * 0.60f * w)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch * 0.45f * w));
        head.TargetModelRotation = Quaternion.Normalize(qHead * head.TargetModelRotation);
        head.MuscleHealth = MathF.Max(head.MuscleHealth, 0.70f * w);
    }

    static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float d = Vector3.Dot(a, b);
        if (d > 0.99999f) return Quaternion.Identity;
        Vector3 axis;
        if (d < -0.99999f)
        {
            axis = Vector3.Cross(a, Math.Abs(a.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY);
            axis = Vector3.Normalize(axis);
            return Quaternion.CreateFromAxisAngle(axis, MathF.PI);
        }
        axis = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(axis.X, axis.Y, axis.Z, 1f + d));
    }

    void UpdateMuscleRecovery(float dt)
    {
        float recoveryRate = 1f / MathF.Max(0.15f, Tuning.RecoverySeconds);
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            if (seg.MuscleHealth < 1f)
                seg.MuscleHealth = MathF.Min(1f, seg.MuscleHealth + dt * recoveryRate);
        }
    }

    void UpdateBlendWeightStanding(float dt)
    {
        if (_reactionRemaining > 0f)
        {
            _reactionRemaining = MathF.Max(0f, _reactionRemaining - dt);
            // Fast ramp-in (pop-free over ~0.08 s) while reaction is active.
            _blendWeight = MathF.Min(1f, _blendWeight + dt * 12f);
        }
        else
        {
            float fadeRate = 1f / MathF.Max(0.08f, Tuning.FadeOutSeconds);
            _blendWeight = MathF.Max(0f, _blendWeight - dt * fadeRate);
            if (_blendWeight <= 0.005f) _struckLeg = -1;   // faded out: the leg is the animation's again
        }
    }

    /// <summary>
    /// Muscle fade of a balance-loss fall by style: crumple (knees go first, the torso follows), topple (legs stay stiff a while, the torso lets go early,
    /// so the body goes over like a tree), spin (crumple with a twist). Each tier is (delay, duration); the pace jitters 0.8 .. 1.2 per fall.
    /// </summary>
    void UpdateFallServos()
    {
        (float d, float n) t0, t1, t2;
        switch (FallStyle)
        {
            case 1: t0 = (0.38f, 0.28f); t1 = (0.02f, 0.25f); t2 = (0.10f, 0.40f); break; // topple: legs stay stiff through 0.5 s while torso falls fast
            case 2: t0 = (0f, 0.14f); t1 = (0f, 0.18f); t2 = (0.10f, 0.40f); break;       // spin: lets go immediately so twist throws hard
            default: t0 = (0f, 0.12f); t1 = (0.05f, 0.24f); t2 = (0.12f, 0.38f); break;   // crumple: instant knee-buckle, weighty drop
        }
        float t = _timeInState / _fallPace;
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            var (d, n) = seg.Spec.CollapseTier switch { 0 => t0, 1 => t1, _ => t2 };
            float target = Math.Clamp(1f - MathF.Max(0f, t - d) / n, 0f, 1f);
            seg.MuscleHealth = MathF.Min(seg.MuscleHealth, target);
        }
    }

    void UpdateGuidedCollapseServos()
    {
        // Tier-faded collapse (AdvancedRagdoll KneePowerLoss / GuidedCollapse concept):
        // Tier 0 (knees/feet) drops to zero within 0.25 s;
        // Tier 1 (pelvis/spine) fades to zero over 0.15..0.85 s;
        // Tier 2 (arms/head) retains slight protective tone until ~1.2 s, then drops to zero (no floor jitter).
        float t = _timeInState;
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            float targetHealth = seg.Spec.CollapseTier switch
            {
                0 => Math.Clamp(1f - t / 0.25f, 0f, 1f),
                1 => Math.Clamp(1f - MathF.Max(0f, t - 0.15f) / 0.70f, 0f, 1f),
                _ => Math.Clamp(1f - MathF.Max(0f, t - 0.30f) / 0.90f, 0f, 1f),
            };
            seg.MuscleHealth = MathF.Min(seg.MuscleHealth, targetHealth);
        }
    }

    /// <summary>
    /// Writes the simulated bodies into a Meitou <see cref="BonePose"/> (absolute model-space bone rotations; the root bone Bip01 also gets its
    /// position, the only one Meitou applies, so a collapsing body really drops). In StandingHitReaction mode only the upper body overrides the
    /// animation, so the legs stay planted on the navmesh.
    /// </summary>
    public void WriteToBonePose(BonePose destination)
    {
        WriteBones(destination);
        _drawnRootShift = _rootBoneHandle >= 0 && _rootBoneHandle < destination.Set.Length && destination.Set[_rootBoneHandle]
            ? destination.Position[_rootBoneHandle] - _animRootPos : default;
    }

    void WriteBones(BonePose destination)
    {
        destination.Weight = Math.Clamp(_blendWeight, 0f, 1f);
        Array.Clear(destination.Set, 0, destination.Set.Length);
        LegsAnimated = false;

        // 0.10.0: orientation-aware pose-snapshot procedural get-up (blends snapshot -> staged crouch/push-up -> live animation, zero teleport).
        if (Mode == ActiveRagdollMode.GettingUp)
        {
            WriteGettingUpPose(destination);
            return;
        }

        Quaternion invRootRot = Quaternion.Conjugate(_rootWorldRot);
        var sim = _world.Simulation;
        bool upperOnly = Mode == ActiveRagdollMode.StandingHitReaction && !Landing && !Kneeling;   // 0.9.0: a landing writes the legs and the root too
        LegsAnimated = upperOnly;
        bool blendLowerEntry = (Mode is ActiveRagdollMode.BalanceLoss or ActiveRagdollMode.GuidedCollapse or ActiveRagdollMode.Airborne) && _fullBodyWeight < 0.999f;
        float fbW = Math.Clamp(_fullBodyWeight, 0f, 1f);
        Vector3 pelvisBoneModel = default;
        bool havePelvis = false;

        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            int h = seg.SkeletonBoneHandle;
            if (h < 0 || h >= destination.Set.Length) continue;

            var pose = sim.Bodies.GetBodyReference(seg.Body).Pose;
            Quaternion qBody = Quaternion.Normalize(invRootRot * pose.Orientation);
            Vector3 centreModel = Vector3.Transform(pose.Position - _rootWorldPos, invRootRot);
            if (!RigBuild.Finite(qBody) || !RigBuild.Finite(centreModel)) continue;

            if (i == _pelvisSegment) { pelvisBoneModel = centreModel + Vector3.Transform(seg.BoneOriginInBody, qBody); havePelvis = true; }
            if (upperOnly && !seg.Spec.UpperBody && !IsSteppingLegSegment(i) && !IsStruckLegSegment(i)) continue;

            // Body orientation = bone rotation x the fixed bone-to-capsule turn: undo the turn.
            Quaternion boneRot = Quaternion.Normalize(qBody * Quaternion.Conjugate(seg.Cap));
            if (blendLowerEntry && !seg.Spec.UpperBody)
            {
                Quaternion animRot = Quaternion.Normalize(seg.TargetModelRotation * Quaternion.Conjugate(seg.Cap));
                if (RigBuild.Finite(animRot)) boneRot = Quaternion.Normalize(Quaternion.Slerp(animRot, boneRot, fbW));
            }
            else if (Kneeling && !seg.Spec.UpperBody)
            {
                Quaternion goal = Quaternion.Normalize(seg.TargetModelRotation * Quaternion.Conjugate(seg.Cap));
                if (RigBuild.Finite(goal)) boneRot = Quaternion.Normalize(Quaternion.Slerp(goal, boneRot, KneelDrawn));
            }
            destination.Set[h] = true;
            destination.Rotation[h] = boneRot;
        }

        if (!upperOnly && havePelvis && _rootBoneHandle >= 0 && _rootBoneHandle < destination.Set.Length)
        {
            Vector3 rootPos = pelvisBoneModel + _rootBoneOffsetToPelvis;
            // The visible body stays tethered to the real character: the root may stray horizontally only up to the tether radius.
            if (Mode == ActiveRagdollMode.BalanceLoss && RigBuild.Finite(_animRootPos)) rootPos = OnLeash(rootPos);
            if (blendLowerEntry && RigBuild.Finite(_animRootPos))
                rootPos = Vector3.Lerp(_animRootPos, rootPos, fbW);
            if (Kneeling && RigBuild.Finite(_animRootPos))
                rootPos = Vector3.Lerp(_animRootPos + _kneelShift + (_kneelT < KneelDown ? _kneelFrom : default), rootPos, KneelDrawn);
            if (_airDrop > 0f && RigBuild.Finite(rootPos)) rootPos.Y += DrawnLift(destination, rootPos);
            if (RigBuild.Finite(rootPos))
            {
                destination.Set[_rootBoneHandle] = true;
                destination.Rotation[_rootBoneHandle] = _rootBoneRot;
                destination.Position[_rootBoneHandle] = rootPos;
            }
        }
        else if (upperOnly && havePelvis && _rootBoneHandle >= 0 && _rootBoneHandle < destination.Set.Length && RigBuild.Finite(_animRootPos))
        {
            // 0.12.0: during a stumble step or leg buckle, let the pelvis/hips visibly shift over the catching foot or dip under the buckled knee.
            float shiftW = _hipShiftW * _hipShiftW * (3f - 2f * _hipShiftW);
            if (shiftW > 0.001f)
            {
                Vector3 physRoot = pelvisBoneModel + _rootBoneOffsetToPelvis;
                Vector3 delta = physRoot - _animRootPos;
                float hLen = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
                if (hLen > 2.2f) { float s = 2.2f / hLen; delta.X *= s; delta.Z *= s; }
                delta.Y = Math.Clamp(delta.Y, -2.5f, 0.5f);
                Vector3 rootPos = _animRootPos + delta * shiftW;
                if (RigBuild.Finite(rootPos))
                {
                    destination.Set[_rootBoneHandle] = true;
                    destination.Rotation[_rootBoneHandle] = _rootBoneRot;
                    destination.Position[_rootBoneHandle] = rootPos;
                }
            }
        }
    }

    /// <summary>
    /// 0.12.0: 4-stage contact-driven roll &amp; half-kneel push-up get-up from the captured ragdoll snapshot to the live animated pose:
    /// Stage 1 (0.00..0.28): supine roll-to-side (or prone hand plant + head lift) while hips stay strictly grounded.
    /// Stage 2 (0.28..0.56): push-up off planted hands + asymmetric half-kneel (lead knee tucks deeply, trailing leg braces behind).
    /// Stage 3 (0.56..0.85): forward-leaning lunge drive over the planted lead foot from kneeling to standing.
    /// Stage 4 (0.85..1.00): clean unfold into the live standing animation (zero boundary pop at rawU == 0 and rawU == 1).
    /// </summary>
    void WriteGettingUpPose(BonePose destination)
    {
        float rawU = Math.Clamp(_getUpT / MathF.Max(0.1f, _getUpDuration), 0f, 1f);
        if (_wallUp) { WriteWallGetUp(destination, rawU); return; }
        float u = SmoothStep(rawU);

        // Two-tier height curve: stays flat on ground during Stage 1 (0..0.26), rises smoothly to kneeling (~36%) in Stage 2,
        // then drives smoothly to standing in Stage 3-4 (zero abrupt vertical jump).
        float uKneel = SmoothStep((rawU - 0.24f) / 0.34f);
        float uStand = SmoothStep((rawU - 0.52f) / 0.44f);
        float uRise = 0.36f * uKneel + 0.64f * uStand;

        // If MotionLab PD clip (vid_01 prone get-up / vid_02 roll recovery) is loaded, sample real human mocap bone targets
        // with a strictly-0-at-boundaries bell so entry/exit handoff stays 0.000 pop.
        var clip = ClipBank?.Get(_getUpFaceUp ? PdClipKind.RollRecovery : PdClipKind.ProneGetUp);
        float clipBell = 0f;
        bool useClip = false;
        if (clip is not null && clip.BoneCount <= _segments.Count)
        {
            if (SampleGetUpClip(clip, rawU, out float clipRootY))
            {
                clipBell = MathF.Sin(MathF.PI * Math.Clamp((rawU - 0.06f) / 0.88f, 0f, 1f));
                useClip = clipBell > 1e-4f;
                // Blend real mocap elevation curve while keeping Stage 1 strictly grounded and rawU==1 exact.
                uRise = Math.Clamp(uRise + (clipRootY - uRise) * (clipBell * 0.45f), 0f, 1f);
            }
        }

        // Stage bells (all strictly 0 at rawU == 0 and rawU == 1 -> zero boundary pop).
        float rollBell = _getUpFaceUp ? MathF.Sin(MathF.PI * Math.Clamp(rawU / 0.52f, 0f, 1f)) : 0f;
        float pushOff = MathF.Sin(MathF.PI * Math.Clamp((rawU - 0.08f) / 0.52f, 0f, 1f));
        float tuck = MathF.Sin(MathF.PI * Math.Clamp((rawU - 0.18f) / 0.78f, 0f, 1f));
        float spineLean = (_getUpFaceUp ? 0.42f : 0.54f) * tuck;
        bool leadLeft = _getUpRollSign >= 0f;

        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            int h = seg.SkeletonBoneHandle;
            if (h < 0 || h >= destination.Set.Length) continue;

            Quaternion animRot = _getUpAnimSeen && i < _getUpAnimPrev.Length ? _getUpAnimPrev[i] : Quaternion.Normalize(seg.TargetModelRotation * Quaternion.Conjugate(seg.Cap));
            if (!RigBuild.Finite(animRot)) continue;
            Quaternion snapRot = i < _snapBoneRot.Length && RigBuild.Finite(_snapBoneRot[i]) ? _snapBoneRot[i] : animRot;
            if (!_getUpAnimSeen && Quaternion.Dot(snapRot, animRot) < 0f) animRot = -animRot;

            // Staged timing: head & chest orient first, arms plant & push off, pelvis & legs roll/tuck then extend.
            float regionU = seg.Spec.Region switch
            {
                BodyRegion.Head => SmoothStep(rawU / 0.58f),
                BodyRegion.UpperSpine => SmoothStep((rawU - 0.03f) / 0.64f),
                BodyRegion.LowerSpine => SmoothStep((rawU - 0.08f) / 0.70f),
                BodyRegion.LeftArm or BodyRegion.RightArm => SmoothStep((rawU - 0.10f) / 0.76f),
                BodyRegion.Pelvis => SmoothStep((rawU - 0.18f) / 0.76f),
                _ => SmoothStep((rawU - 0.20f) / 0.78f),
            };

            Quaternion q = SlerpKept(snapRot, animRot, regionU);

            if (useClip && i < _clipSample!.Length && RigBuild.Finite(_clipSample[i]))
            {
                // Blend real human mocap prone get-up / roll recovery pose over the middle arc (0 at boundaries).
                q = SlerpKept(q, _clipSample[i], clipBell * 0.72f);
            }
            else if (rollBell > 1e-4f || tuck > 1e-4f || pushOff > 1e-4f)
            {
                float pitch = 0f, roll = 0f;
                string bn = seg.Spec.BoneName;
                bool isLeft = bn.Contains(" L ", StringComparison.Ordinal);
                bool isLead = isLeft == leadLeft;

                if (bn.EndsWith("Pelvis", StringComparison.Ordinal))
                {
                    roll = _getUpRollSign * 0.95f * rollBell;
                }
                else if (bn.EndsWith("Spine1", StringComparison.Ordinal) || bn.EndsWith("Spine2", StringComparison.Ordinal))
                {
                    pitch = spineLean * 0.58f;
                    roll = _getUpRollSign * 0.55f * rollBell;
                }
                else if (bn.EndsWith("Thigh", StringComparison.Ordinal))
                {
                    // Asymmetric half-kneel: lead knee tucks deeply forward; trailing leg stays further back for leverage.
                    pitch = (isLead ? -1.12f : -0.42f) * tuck;
                }
                else if (bn.EndsWith("Calf", StringComparison.Ordinal))
                {
                    pitch = (isLead ? 1.48f : 0.85f) * tuck;
                }
                else if (bn.EndsWith("UpperArm", StringComparison.Ordinal))
                {
                    // Lead/push arm reaches down to ground to push off; opposite arm assists roll-over when supine.
                    pitch = (_getUpFaceUp ? (isLead ? -0.45f : 0.55f) : -0.72f) * pushOff;
                    roll = _getUpFaceUp ? _getUpRollSign * 0.35f * rollBell : 0f;
                }
                else if (bn.EndsWith("Forearm", StringComparison.Ordinal))
                {
                    pitch = -0.52f * pushOff;
                }

                if (MathF.Abs(pitch) > 1e-4f || MathF.Abs(roll) > 1e-4f)
                {
                    Quaternion delta = Quaternion.Normalize(
                        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, roll)
                        * Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch));
                    q = Quaternion.Normalize(delta * q);
                }
            }

            destination.Set[h] = true;
            destination.Rotation[h] = q;
        }

        if (_rootBoneHandle >= 0 && _rootBoneHandle < destination.Set.Length && RigBuild.Finite(_snapRootPos) && RigBuild.Finite(_animRootPos))
        {
            Vector3 to = _animRootPos;
            bool walks = _backLen > 0f && _jointsSeen;
            Span<Vector3> feet = stackalloc Vector3[2];
            if (walks) { WalkFeet(feet, out float hips); to += BackOffset(_walkX) + new Vector3(0f, hips, 0f); }
            Vector3 rootPos = new(
                _snapRootPos.X + (to.X - _snapRootPos.X) * u,
                _snapRootPos.Y + (to.Y - _snapRootPos.Y) * uRise,
                _snapRootPos.Z + (to.Z - _snapRootPos.Z) * u);
            // 0.16.0: the way back goes up the hill as fast as it goes along it, and the rise is counted from the ground on the way.
            if (Tuning.SlopeRolls && GroundUnder(_snapRootPos.X, _snapRootPos.Z, out float g0) && GroundUnder(to.X, to.Z, out float g1)) rootPos.Y += (g1 - g0) * (u - uRise);
            destination.Set[_rootBoneHandle] = true;
            destination.Rotation[_rootBoneHandle] = _rootBoneRot;
            destination.Position[_rootBoneHandle] = rootPos;
            LiftGetUpFeet(destination, rawU);
            LiftGetUpHands(destination, rawU);
            PushOutOfWall(destination, rawU);
            if (walks) WalkLegs(destination, rawU, feet);
            NoteGetUpDrawn(destination);
        }
    }

    /// <summary>
    /// The rig as the debug view draws it: every body's capsule in the world, its muscle strength, the animated target next to it.
    /// Called by the driver on the thread that changes the world; the result is immutable.
    /// </summary>
    public RigDebugSnapshot CaptureDebug(bool handedToMeitou)
    {
        var sim = _world.Simulation;
        var bodies = new DebugBody[_segments.Count];
        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            var pose = sim.Bodies.GetBodyReference(seg.Body).Pose;
            Vector3 target = _rootWorldPos + Vector3.Transform(seg.TargetJointPosition, _rootWorldRot);   // the animated joint (ghost lines)
            bodies[i] = new DebugBody(seg.Spec.BoneName, pose.Position, pose.Orientation,
                seg.Radius, seg.Length, seg.ParentIndex,
                Math.Clamp(seg.MuscleHealth, 0f, 1f), target, seg.PinServo.HasValue ? Math.Clamp(seg.Pin, 0f, 1f) * PinFade : -1f,
                _rootWorldPos + Vector3.Transform(seg.TargetModelPosition, _rootWorldRot));
        }
        string state = handedToMeitou ? "handed to Meitou's ragdoll"
            : CurlWeight > 0.05f ? $"curled up on the ground ({CurlWeight * 100f:0}%)"
            : GroundWrithing ? $"ground writhe ({_writheKind})"
            : Mode == ActiveRagdollMode.GuidedCollapse ? "collapse"
            : Mode == ActiveRagdollMode.GettingUp ? $"getting up (S{GetUpStage} {(_getUpFaceUp ? "roll" : "push-up")}, {GetUpProgress * 100f:0}%)"
            : Airborne ? $"falling through the air ({_airVel.Length() / 10f:0.0} m/s{(_airReady > 0.5f ? ", ground near" : "")})"
            : Bracing ? $"falling ({FallStyleName(FallStyle)}, arms bracing)"
            : Mode == ActiveRagdollMode.BalanceLoss ? $"falling ({FallStyleName(FallStyle)})"
            : Landing && _stepW <= 0.01f ? $"landing ({_land.Tier}, dip {LandingDip * 10f:0} cm)"
            : _stepW > 0.01f ? $"stumble step ({(_stepLeg == 0 ? "L" : "R")}, {_stepsInSequence}/{MaxStepsPerSequence})"
            : Kneeling ? $"on {(_kneelLeg < 0 ? "its knees" : "one knee")} ({_kneelW * 100f:0}%)"
            : HeadGuardWeight > 0.05f ? $"covering the head ({HeadGuardWeight * 100f:0}%)"
            : LegBuckleDip > 0.05f ? $"leg buckle ({(_legBuckleSide == 0 ? "L" : "R")}, dip {LegBuckleDip * 10f:0} cm)"
            : ActiveWound != WoundKind.None ? $"wound reaction ({ActiveWound})"
            : FlinchWeight > 0.05f && SecondsSinceHit > 0.5f ? $"flinch ({FlinchWeight * 100f:0}%{(_flinchLow ? ", low" : "")})"
            : _supportScale < 0.9f && Reacting ? $"stagger (support {_supportScale:0.00}, off {_excursion:0.0})"
            : Reacting ? "hit reaction" : "tracking";
        return new RigDebugSnapshot(CharacterKey, _rootWorldPos, state, _blendWeight, bodies,
            LastHitDirection, LastHitStrength, SecondsSinceHit,
            _byName.TryGetValue(LastHitBone, out int hi) ? hi : -1);
    }

    public void Dispose()
    {
        if (!_world.EnterMutation()) return;
        try { DisposeCore(); }
        finally { _world.ExitMutation(); }
    }

    /// <summary>World position of the joint a segment hangs from (diagnostics and tests).</summary>
    public bool TryGetJoint(string bone, out Vector3 world)
    {
        world = default;
        if (_disposed || !_byName.TryGetValue(bone, out int i)) return false;
        world = JointWorld(_segments[i]);
        return true;
    }

    public bool TryGetVelocity(string bone, out Vector3 linear, out Vector3 angular)
    {
        linear = angular = default;
        if (_disposed || !_byName.TryGetValue(bone, out int i)) return false;
        var v = _world.Simulation.Bodies.GetBodyReference(_segments[i].Body).Velocity;
        linear = v.Linear; angular = v.Angular;
        return true;
    }

    void DisposeCore()
    {
        if (_disposed) return;
        _disposed = true;
        _world.Remember(CharacterKey, _wear, _headPressure, _kneelCooldown, _knockCooldown);

        var sim = _world.Simulation;
        RemovePelvisSupport();

        for (int i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            if (seg.PinServo.HasValue) sim.Solver.Remove(seg.PinServo.Value);
            if (seg.AngularServo.HasValue) sim.Solver.Remove(seg.AngularServo.Value);
            if (seg.TwistLimit.HasValue) sim.Solver.Remove(seg.TwistLimit.Value);
            if (seg.SwingLimit.HasValue) sim.Solver.Remove(seg.SwingLimit.Value);
            if (seg.KneeStop.HasValue) sim.Solver.Remove(seg.KneeStop.Value);
            if (seg.KneeHinge.HasValue) sim.Solver.Remove(seg.KneeHinge.Value);
            if (seg.BallSocket.HasValue) sim.Solver.Remove(seg.BallSocket.Value);
        }

        for (int i = 0; i < _segments.Count; i++)
        {
            sim.Bodies.Remove(_segments[i].Body);
            sim.Shapes.Remove(_segments[i].Shape);
        }
        _segments.Clear();
        _byName.Clear();
    }
}
