// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// Read-only tick system that tracks Meitou's live IRagdollEnvironment (terrain, buildings, foliage)
// from CombatSystem.Buildings and publishes it to ActiveRagdollWorld for StaticTiles streaming.
// Mutates no simulation state and does not enter World.StateHash.

using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Ragdolls;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

public sealed class EnvironmentBridgeSystem(CombatSystem? combat, ActiveRagdollWorld world) : ITickSystem
{
    IRagdollEnvironment? _lastEnv;

    /// <summary>0.9.1: the environment this system bound last (the game's world's own), for the log's env= word. Null in a joined game: a replica
    /// has no world, so no tick system runs there, and the frame step binds the game's own ragdoll geometry instead.</summary>
    public static volatile IRagdollEnvironment? Bound;

    public void SlowWorld(World simWorld)
    {
        var env = combat?.Buildings;
        if (!ReferenceEquals(env, _lastEnv))
        {
            _lastEnv = env;
            world.Environment = env;
            Bound = env;
        }
    }
}
