// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.

using Meitou.Modding;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

public sealed class ActiveRagdollSettings
{
    [Setting("Active Ragdoll Enabled", Hint = "Enable BepuPhysics 2.4 reactive hit physics and guided collapses.")]
    public bool Enabled { get; set; } = true;

    [Setting("Max Active Characters", Hint = "Maximum simultaneous active ragdolls nearest to the camera.", Min = 1, Max = 32, Step = 1)]
    public float MaxActiveRigs { get; set; } = 12f;

    [Setting("Hit Impulse Strength", Hint = "Multiplier on directional blow impulses.", Min = 0.2, Max = 3.0, Step = 0.1)]
    public float HitImpulseScale { get; set; } = 1.0f;

    [Setting("Muscle Stiffness", Hint = "Servo stiffness holding the character toward their animated pose.", Min = 0.5, Max = 4.0, Step = 0.1)]
    public float MuscleStiffnessScale { get; set; } = 2.0f;

    [Setting("Position Pin Strength", Hint = "How hard each body is pulled to where the animation has it (PuppetMaster's pin weight). A hit lets go of the pin where it lands; it comes back over the recovery time. 0 = free, 1 = default.", Min = 0.0, Max = 3.0, Step = 0.1)]
    public float PinStrengthScale { get; set; } = 1.0f;

    [Setting("Torso Muscle", Hint = "Strength of the pelvis and spine toward the animation.", Min = 0.2, Max = 2.0, Step = 0.1)]
    public float TorsoMuscle { get; set; } = 1.0f;

    [Setting("Arm Muscle", Hint = "Strength of the arms toward the animation (low: arms flail more).", Min = 0.2, Max = 2.0, Step = 0.1)]
    public float ArmMuscle { get; set; } = 1.0f;

    [Setting("Leg Muscle", Hint = "Strength of the legs toward the animation.", Min = 0.2, Max = 2.0, Step = 0.1)]
    public float LegMuscle { get; set; } = 1.0f;

    [Setting("Head Muscle", Hint = "Strength of the neck and head toward the animation (low: the head whips).", Min = 0.2, Max = 2.0, Step = 0.1)]
    public float HeadMuscle { get; set; } = 1.0f;

    [Setting("Balance Threshold", Hint = "How far (tenths of a metre) the centre of mass may stray past the feet, after a hard hit, before the character loses balance and falls. Lower = topples easily.", Min = 1.5, Max = 12.0, Step = 0.5)]
    public float BalanceThreshold { get; set; } = 4.0f;

    [Setting("Fall Time (s)", Hint = "How long a balance-loss fall lasts before the character recovers.", Min = 0.6, Max = 3.0, Step = 0.1)]
    public float FallSeconds { get; set; } = 1.3f;

    [Setting("Get-Up Time (s)", Hint = "How long the pose-snapshot procedural get-up transition takes to rise back to standing.", Min = 0.35, Max = 1.5, Step = 0.05)]
    public float GetUpSeconds { get; set; } = 0.75f;

    [Setting("Arm Bracing", Hint = "In a fall the arms reach for the ground where the body will land instead of going limp.")]
    public bool ArmBracing { get; set; } = true;

    [Setting("Landing Reactions", Hint = "Landings show on the body by how hard they are (PZA's WASD & Controller Support's glider, flight and drops): a light one bends the knees, a fast one runs out in a few steps, a hard one goes down onto the hands and back up. The hardest are a knockdown, which WASD & Controller Support hands to the game's own ragdoll. Off: landings look as they did before.")]
    public bool LandingReactions { get; set; } = true;

    [Setting("Flailing Arms and Wobble", Hint = "Lets other mods make a character wave the arms for balance or sway and catch itself: PZA's Duneboard on a rail, for one. Only the arms, back and head move. Needs Meitou 0.49 or newer.")]
    public bool FlailingArms { get; set; } = true;

    [Setting("Flinch Before a Blow", Hint = "Characters who see a blow coming lean away, tuck the chin and raise a free hand before it lands. From behind they don't see it. Not in a joined multiplayer game.")]
    public bool Flinch { get; set; } = true;

    [Setting("Guard, Curl Up and Kneel", Hint = "Repeated blows to the head bring the hands up over it; someone knocked down but awake curls up; a hard blow to the belly or a leg drops them to their knees for a moment.")]
    public bool SelfProtection { get; set; } = true;

    [Setting("Heavy Hits Knock Over", Hint = "A heavy hit knocks a fighter over who has already taken a beating: down the way the blow went, curled up for a moment, then up again. At most once in 15 seconds each.")]
    public bool HeavyHitFalls { get; set; } = true;

    [Setting("Real Knockdowns", Hint = "Changes fights, off by default. A heavy hit on someone who has already taken a beating knocks them over in the game too: they cannot walk, block or strike for at least 2.4 seconds, also when hit from behind (the game alone gives 1.0 to 1.4 there; from the front it already holds longer). Tough characters are harder to knock over. At most once in 15 seconds each, friend or foe. In multiplayer the server decides.")]
    public bool RealKnockdowns { get; set; }

    [Setting("Roll Down Slopes", Hint = "Someone knocked down on a slope rolls down it a little way (up to 1.8 m on a steep one), gets up there and walks back. Only the drawn body moves: the character itself stays where the game has it.")]
    public bool SlopeRolls { get; set; } = true;

    [Setting("Teeter at Edges", Hint = "A character hit toward a drop sways at the edge with the arms circling and catches itself. A fall beside a drop stays on the ledge.")]
    public bool EdgeTeeter { get; set; } = true;

    [Setting("Fall Over Low Walls", Hint = "Someone knocked over against a low wall, a fence, a crate or a table folds over it, hangs there and pushes up off its top, instead of falling through to the other side.")]
    public bool WallFalls { get; set; } = true;

    [Setting("Turn Hip Pivot", Hint = "When a standing character turns or banks at speed, the hips lag and pivot smoothly underneath the upper body with subtle centripetal lean and knee-bend foot pinning. Works only while Meitou's own Full-body IK (graphics settings) is off: the two can't share a body.")]
    public bool TurnHipPivot { get; set; } = true;

    [Setting("Foot Placement IK", Hint = "Plants feet accurately on stairs, ramps, and uneven slopes with smooth pelvis drop, 2-bone knee bending, and ankle slope alignment. Works only while Meitou's own Full-body IK is off.")]
    public bool FootPlacementIk { get; set; } = true;

    [Setting("Wall & Railing Brace IK", Hint = "When standing or walking slowly beside a wall, railing, or post, the near arm smoothly reaches out to brace/rest on the surface.")]
    public bool WallBraceIk { get; set; } = true;

    [Setting("Idle Wall-Lean & Smoke (Experimental)", Hint = "Opt-in pose-only wall-lean + smoking arm cycle. Off by default (PZADynamicIdles / PZAMeitouSmoking provide full 3D cigarette meshes and particle smoke).")]
    public bool IdleLeanSmoke { get; set; } = false;

    [Setting("Animal Terrain Alignment", Hint = "Aligns animals and large animals (Garru, Pack Bulls, Bonedogs, Beak Things, Leviathans, Crabs, Skimmers) smoothly to hillside and ramp slopes using 4-corner terrain raycasts.")]
    public bool AnimalTerrainAlignment { get; set; } = true;

    [Setting("Experimental SMP Policy", Hint = "Opt-in: drive BalanceLoss recovery at 30 Hz using a trained PZASMP01 neural policy (smp_policy.bin in the mod folder). Off by default; falls back to the 0.10.0 procedural controller when off or when no .bin is present.")]
    public bool UseSmpPolicy { get; set; } = false;

    [Setting("Recovery Time (s)", Hint = "How quickly weakened limbs regain full muscle tone after a blow.", Min = 0.2, Max = 2.0, Step = 0.05)]
    public float RecoverySeconds { get; set; } = 0.65f;

    [Setting("Guided KO Collapse", Hint = "Use tier-faded knee-buckling collapse when a blow downs a character.")]
    public bool GuidedCollapseOnKO { get; set; } = true;

    [Setting("Knock-Out Keeps the Pose", Hint = "Someone knocked out in the middle of a fall or a reaction goes limp from the pose on screen instead of jumping to a standing pose first.")]
    public bool KnockoutKeepsPose { get; set; } = true;

    [Setting("Power Armour", Hint = "A hit the character stood, because a mod stopped the stagger, shows as a braced jolt instead of a reel (Power Armor Framework, PZA's Souls Combat). Characters in a suit from Power Armor Framework are also heavier: harder to push, slower steps, a heavier fall. Without such a mod it changes nothing.")]
    public bool PowerArmour { get; set; } = true;

    [Setting("Debug View", Hint = "Draw each physics body, the joints (green full muscle, yellow weakened, red limp), the animated target as ghost lines, the last hit and a state label. Shift+9 or F10 > Active Ragdoll: debug view.")]
    public bool DebugView { get; set; } = false;

    /// <summary>Copies the three tuning values onto a shared tuning object (no allocation; the other values keep their defaults).</summary>
    public void FillTuning(ActiveRagdollTuning t)
    {
        t.HitImpulseScale = HitImpulseScale;
        t.MuscleStiffnessScale = MuscleStiffnessScale;
        t.RecoverySeconds = RecoverySeconds;
        t.PinStrengthScale = PinStrengthScale;
        t.BalanceThreshold = BalanceThreshold; t.FallSeconds = FallSeconds; t.GetUpSeconds = GetUpSeconds; t.ArmBracing = ArmBracing;
        t.UseSmpPolicy = UseSmpPolicy; t.SelfProtection = SelfProtection; t.HeavyHitFalls = HeavyHitFalls; t.SlopeRolls = SlopeRolls; t.EdgeTeeter = EdgeTeeter; t.WallFalls = WallFalls;
        t.TorsoMuscle = TorsoMuscle; t.ArmMuscle = ArmMuscle; t.LegMuscle = LegMuscle; t.HeadMuscle = HeadMuscle;
    }

    public ActiveRagdollTuning ToTuning() => new()
    {
        HitImpulseScale = HitImpulseScale,
        MuscleStiffnessScale = MuscleStiffnessScale,
        RecoverySeconds = RecoverySeconds,
    };
}
