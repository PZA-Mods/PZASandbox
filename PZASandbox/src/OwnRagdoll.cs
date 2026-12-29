// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Meitou's own ragdoll, run by Meitou's own code: a world of one character that is knocked out where the fighter stands. In the game a knock-out is
// handed to this ragdoll (Active Ragdoll only leads into it), so this is what a body thrown down or off a ledge does there.

using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Ragdolls;

namespace PZA.Sandbox;

/// <summary>What Meitou's ragdolls fall onto: the stage's own ground and whatever stands on it.</summary>
public sealed class StageGround(Func<float, float, float, float> ground, Func<Vector3, Vector3, IEnumerable<Vector3>> solid) : IRagdollEnvironment
{
    /// <summary>The stage is near height 0, which is under the world's sea, where Meitou's ragdolls float: its world is this much higher.</summary>
    public const float Lift = 4000;
    static readonly Vector3 s_up = new(0, Lift, 0);
    public float GroundHeight(float x, float z, float nearY) => ground(x, z, nearY - Lift) + Lift;
    public bool Buildings(Vector3 min, Vector3 max, List<Vector3> triangles) { foreach (var p in solid(min - s_up, max - s_up)) triangles.Add(p + s_up); return true; }
}

public sealed class OwnRagdoll : IDisposable
{
    static PopulationData? s_people;
    static AnimationLengths? s_lengths;

    readonly World _world;
    readonly RagdollSystem _ragdolls;
    readonly CharacterId _id;
    double _left;

    public OwnRagdoll(GameData data, CharacterAppearance look, string record, StageGround ground, Vector3 at, float yaw)
    {
        var people = s_people ??= PopulationData.Create(data.Db, [], new GeneratedAppearances(data.Db, data.Install.Root));
        // No clip lengths: reading them all takes half a GB, and nothing here plays a clip of Meitou's choosing.
        var lengths = s_lengths ??= new AnimationLengths();
        var options = people.BodyOptions with { AdvancedRagdolls = true };
        var combat = new CombatSystem(people.Combat.Techniques, people.Combat.Constants, people.Bodies.Constants, options, lengths, new CombatOptions { TickMedical = false });
        var animation = new AnimationSystem(data.Library, lengths, people.Bodies.Constants.AnimationBlendRate, combat) { Rigs = data.Rigs };
        _ragdolls = new RagdollSystem(data.Rigs, ground, options);
        animation.Ragdolls = _ragdolls;
        _world = new World(new WorldSettings { Seed = 7 }, new OpenGroundWalkability((x, z) => ground.GroundHeight(x, z, at.Y + StageGround.Lift)), [combat, animation, _ragdolls]);
        using var population = new PopulationSystem(people, new PopulationSettings { Background = false });
        _id = population.SpawnSandbox(_world, record, new Vector2(at.X, at.Z), true, yaw, race: look.Race.StringId);
        if (_world.Characters.Cold(_id.Slot) is { } cold)
        {
            Was = $"spawned {cold.Appearance?.BodyMesh} race {cold.Appearance?.Race.Name} bones {(cold.Appearance is { } a0 ? data.Rigs.For(a0)?.Rig.BoneCount : null)}";
            cold.Appearance = look;
            Was += $"; now {cold.Appearance?.BodyMesh} bones {(cold.Appearance is { } a1 ? data.Rigs.For(a1)?.Rig.BoneCount : null)}, same {ReferenceEquals(cold.Appearance, look)}";
        }
        _world.Characters.Next[_id.Slot].Position = at + Up;
        _world.RunTick();
    }

    public string Was = "";
    public double TickSeconds => _world.TickSeconds;
    CharacterSnapshot? Now => _world.Snapshot.Characters.FirstOrDefault(c => c.Id == _id);

    /// <summary>Where the character is: while its whole body is a ragdoll, where the root body lies.</summary>
    static readonly Vector3 Up = new(0, StageGround.Lift, 0);
    public Vector3 Position => _world.Characters.Next[_id.Slot].Position - Up;
    public float Yaw => _world.Characters.Next[_id.Slot].Yaw;
    public bool Whole => _ragdolls.WasWhole(_id);
    public string? Says => _ragdolls.Describe(_id);
    /// <summary>It lies still: Meitou has frozen the ragdoll.</summary>
    public bool AtRest => Says?.Contains("frozen True") == true;
    /// <summary>The bones the ragdoll sets, in the model space of where the character is drawn; null without one.</summary>
    public BonePose? Pose => _ragdolls.Publish(_id);

    /// <summary>Knocks it out as a downing hit does (CombatSystem.Knockdown): its own motion plus a push along the blow, sized by the damage.</summary>
    public void KnockOut(Vector3 motion, Vector3 direction, float damage, string? bone, float seconds)
    {
        var flat = new Vector2(direction.X, direction.Z);
        Throw(motion, flat.LengthSquared() > 1e-6f && Vector2.Normalize(flat) is var d ? new Vector3(d.X, 0.2f, d.Y) * MathF.Max(damage * 0.5f, 12.5f) : Vector3.Zero, bone, seconds);
    }

    /// <summary>Down, its ragdoll starting with its own motion plus a push.</summary>
    public void Throw(Vector3 motion, Vector3 push, string? bone, float seconds)
    {
        if (_world.Characters.Cold(_id.Slot) is not { Medical: { } medical } cold) return;
        medical.KnockOut(seconds);
        var blow = new RagdollBlow(motion + push, push, bone);
        (cold.Blow, cold.Knockdown) = (blow, motion + push);
        _world.Characters.Next[_id.Slot].Velocity = Vector3.Zero;
    }

    public void WakeUp() => _world.Characters.Cold(_id.Slot)?.Medical?.WakeUp();

    /// <summary>Moves its world on; <paramref name="ticked"/> after each of its steps (30 a second).</summary>
    public void Advance(double seconds, Action? ticked = null)
    {
        for (_left += Math.Clamp(seconds, 0, 0.5); _left >= _world.TickSeconds; _left -= _world.TickSeconds) { _world.RunTick(); ticked?.Invoke(); }
    }

    /// <summary>How far between its last two steps now is, 0..1.</summary>
    public float Between => (float)(_left / _world.TickSeconds);

    public void Dispose() => _world.Dispose();

    /// <summary>For the checks: one body knocked off a 4 m ledge and one on flat ground, by Meitou's own code.</summary>
    public static int Probe(GameData data)
    {
        var fighter = Fighter.Build(data, new FighterSpec(null, false, null, 1, null));
        foreach (bool ledge in new[] { false, true })
        {
            // The ledge: ground at 0 up to z = 4, then 40 lower.
            var ground = new StageGround((x, z, near) => ledge && z > 4 ? -40 : 0, (lo, hi) => []);
            string record = data.Db.OfType(FcsRecordType.Character).First().StringId;
            using var own = new OwnRagdoll(data, fighter.Look, record, ground, Vector3.Zero, 0);
            Console.WriteLine($"{(ledge ? "ledge" : "flat")}: stands at {own.Position}, ragdoll {own.Says ?? "none"}; {own.Was}; fighter {fighter.Look.BodyMesh} bones {fighter.Rig.BoneCount}");
            own.KnockOut(Vector3.Zero, Vector3.UnitZ, 60, "Bip01 Spine2", 6);
            for (int k = 0; k < 8; k++)
            {
                own.Advance(0.5);
                Console.WriteLine($"  {0.5 * (k + 1):0.0} s: at {own.Position.X:0.0},{own.Position.Y:0.0},{own.Position.Z:0.0} whole {own.Whole} bones {own.Pose?.Set.Count(s => s) ?? 0}: {own.Says?.Split('\n')[0]}");
            }
            own.WakeUp();
            for (int k = 0; k < 4; k++) { own.Advance(0.5); Console.WriteLine($"  woken {0.5 * (k + 1):0.0} s: at {own.Position.X:0.0},{own.Position.Y:0.0},{own.Position.Z:0.0} whole {own.Whole}: {own.Says?.Split('\n')[0]}"); }
        }
        return 0;
    }
}
