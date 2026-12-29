// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// Shared mod-owned BepuPhysics 2.4.0 Simulation + Meitou StaticTiles (terrain, buildings, foliage).
// Completely separate from Meitou's internal RagdollSystem so it never touches World.StateHash
// or forces living characters into Meitou's Down/incapacitated state.

using System.Numerics;
using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;
using Meitou.Simulation.Physics;
using Meitou.Simulation.Ragdolls;

namespace PZA.ActiveRagdoll.Meitou.Core;

/// <summary>Per-body collision filter metadata stored in CollidableProperty.</summary>
internal struct ActiveBodyTag
{
    /// <summary>Owning character rig id (0 = static/non-ragdoll).</summary>
    public int RigId;
    /// <summary>Index of this body inside its rig (0..63).</summary>
    public int SegmentIndex;
    /// <summary>Bitmask of segments in the same rig that are jointed to this body (filtered out).</summary>
    public ulong JoinedMask;
    /// <summary>Whether this body touched a static (ground/building/foliage) in the last step.</summary>
    public bool TouchedStatic;
    /// <summary>Whether this body touched another rig's body in the last step.</summary>
    public bool TouchedOtherRig;
    /// <summary>0.15.0: passes through the ground and walls: a fall another mod moves (<see cref="ActiveRagdollRig.Airborne"/>), which keeps the character clear of them itself.</summary>
    public bool NoStatic;
    /// <summary>0.16.0: the limbs of a rolling body slide over the ground instead of propping it up.</summary>
    public bool Slick;
}

internal struct ActiveContactCallbacks : INarrowPhaseCallbacks
{
    public CollidableProperty<ActiveBodyTag> Tags;

    public void Initialize(BepuPhysics.Simulation simulation) => Tags.Initialize(simulation);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float speculativeMargin)
    {
        if (a.Mobility != CollidableMobility.Dynamic && b.Mobility != CollidableMobility.Dynamic)
            return false;
        if (a.Mobility == CollidableMobility.Static) return b.Mobility != CollidableMobility.Dynamic || !Tags[b.BodyHandle].NoStatic;
        if (b.Mobility == CollidableMobility.Static) return a.Mobility != CollidableMobility.Dynamic || !Tags[a.BodyHandle].NoStatic;

        ref var ta = ref Tags[a.BodyHandle];
        ref var tb = ref Tags[b.BodyHandle];
        if (ta.RigId == 0 || tb.RigId == 0 || ta.RigId != tb.RigId)
            return true;

        // Same rig: ignore directly jointed pairs (and adjacent self-collisions via mask).
        return tb.SegmentIndex >= 64 || (ta.JoinedMask & (1UL << tb.SegmentIndex)) == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB) => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold,
        out PairMaterialProperties pairMaterial) where TManifold : unmanaged, IContactManifold<TManifold>
    {
        pairMaterial = new PairMaterialProperties(
            frictionCoefficient: IsSlick(pair.A) || IsSlick(pair.B) ? 0.35f : 2.2f,
            maximumRecoveryVelocity: 12f,
            springSettings: new SpringSettings(30f, 1f));

        bool touching = false;
        for (int c = 0; c < manifold.Count; c++)
            if (manifold.GetDepth(ref manifold, c) >= -0.05f) { touching = true; break; }
        if (touching)
        {
            NoteTouch(pair.A, pair.B);
            NoteTouch(pair.B, pair.A);
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB,
        ref ConvexContactManifold manifold) => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool IsSlick(CollidableReference c) => c.Mobility == CollidableMobility.Dynamic && Tags[c.BodyHandle].Slick;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void NoteTouch(CollidableReference self, CollidableReference other)
    {
        if (self.Mobility != CollidableMobility.Dynamic) return;
        ref var tag = ref Tags[self.BodyHandle];
        if (other.Mobility == CollidableMobility.Static)
            tag.TouchedStatic = true;
        else if (other.Mobility == CollidableMobility.Dynamic && Tags[other.BodyHandle].RigId != tag.RigId)
            tag.TouchedOtherRig = true;
    }

    public void Dispose() => Tags.Dispose();
}

internal struct ActivePoseIntegratorCallbacks : IPoseIntegratorCallbacks
{
    public Vector3 Gravity;
    public float LinearDamping;
    public float AngularDamping;

    Vector3Wide _gravityWideDt;
    Vector<float> _linearDampingDt;
    Vector<float> _angularDampingDt;

    public AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
    public bool AllowSubstepsForUnconstrainedBodies => false;
    public bool IntegrateVelocityForKinematics => false;

    public void Initialize(BepuPhysics.Simulation simulation) { }

    public void PrepareForIntegration(float dt)
    {
        _gravityWideDt = Vector3Wide.Broadcast(Gravity * dt);
        _linearDampingDt = new Vector<float>(MathF.Pow(Math.Clamp(1f - LinearDamping, 0f, 1f), dt));
        _angularDampingDt = new Vector<float>(MathF.Pow(Math.Clamp(1f - AngularDamping, 0f, 1f), dt));
    }

    public void IntegrateVelocity(Vector<int> bodyIndices, Vector3Wide position, QuaternionWide orientation,
        BodyInertiaWide localInertia, Vector<int> integrationMask, int workerIndex, Vector<float> dt,
        ref BodyVelocityWide velocity)
    {
        velocity.Linear = (velocity.Linear + _gravityWideDt) * _linearDampingDt;
        velocity.Angular *= _angularDampingDt;
    }
}

/// <summary>
/// Shared BepuPhysics 2.4.0 world for active ragdolls, with optional Meitou <see cref="StaticTiles"/>
/// (terrain + buildings + foliage) and a camera-distance active rig cap.
/// </summary>
public sealed class ActiveRagdollWorld : IDisposable
{
    public const float FixedSubstepDt = 1f / 60f;
    public const int MaxSubstepsPerFrame = 4;

    readonly BufferPool _pool;
    /// <summary>The pull on every body, world units/s2 (below 0).</summary>
    public float GravityY { get; }
    readonly CollidableProperty<ActiveBodyTag> _tags;
    readonly Dictionary<long, ActiveRagdollRig> _rigs = [];

    // 0.12.0: what a character has been through lately. A rig only lives as long as its reaction, a fight much longer.
    readonly Dictionary<long, (float Wear, float Head, float KneelCooldown, float KnockCooldown, double At)> _memory = [];
    const int MaxMemories = 256;
    const double MemorySeconds = 60.0;
    /// <summary>Game seconds this world has run, rigs or none.</summary>
    public double Elapsed { get; private set; }

    internal void Remember(long key, float wear, float head, float kneelCooldown, float knockCooldown)
    {
        if (wear <= 0.01f && head <= 0.01f && kneelCooldown <= 0f && knockCooldown <= 0f) { _memory.Remove(key); return; }
        if (_memory.Count >= MaxMemories && !_memory.ContainsKey(key))
        {
            foreach (var (k, m) in _memory) if (Elapsed - m.At > MemorySeconds) _memory.Remove(k);
            if (_memory.Count >= MaxMemories) _memory.Clear();
        }
        _memory[key] = (wear, head, kneelCooldown, knockCooldown, Elapsed);
    }

    /// <summary>Hands a character's memory over to its new rig, with the seconds since it was put away.</summary>
    internal bool Recall(long key, out float wear, out float head, out float kneelCooldown, out float knockCooldown, out float ago)
    {
        bool found = _memory.Remove(key, out var m);
        (wear, head, kneelCooldown, knockCooldown) = (m.Wear, m.Head, m.KneelCooldown, m.KnockCooldown);
        ago = found ? (float)Math.Min(Elapsed - m.At, 1e6) : 0f;
        return found && ago <= MemorySeconds;
    }
    readonly List<long> _evictScratch = [];

    StaticHandle? _fallbackGround;
    TypedIndex _fallbackGroundShape;
    int _nextRigId = 1;
    float _accumulator;
    long _tileTick;
    bool _disposed;

    public BepuPhysics.Simulation Simulation { get; }
    public StaticTiles Tiles { get; }

    /// <summary>Maximum simultaneous active ragdolls (nearest to camera kept first).</summary>
    public int MaxActiveRigs { get; set; } = 12;

    /// <summary>The camera as of this frame (set by the frame step): the cap evicts the rig farthest from it.</summary>
    public Vector3 CameraPosition { get; set; }

    /// <summary>Optional shared immutable SMP policy (loaded once from smp_policy.bin at startup; null when absent).</summary>
    public SmpPolicy? SmpPolicy { get; set; }

    /// <summary>0.12.0: optional shared immutable PD-spring mocap clip bank (vid_01 prone get-up, vid_02 roll recovery, vid_05 pivot/strafe).</summary>
    public PdClipBank? ClipBank { get; set; }

    /// <summary>Live Meitou terrain/building/foliage environment for StaticTiles streaming (null in offline tests).</summary>
    public IRagdollEnvironment? Environment { get; set; }

    public int ActiveCount => _rigs.Count;

    /// <summary>Builds refused: a non-finite pose or a skeleton without the humanoid bones.</summary>
    public long InvalidBuilds { get; private set; }

    /// <summary>The rigs now in the world. Only the thread that mutates the world (the driver's frame step) may enumerate it.</summary>
    public IEnumerable<ActiveRagdollRig> Rigs => _rigs.Values;

    // ---- Thread guard (0.1.1) ----------------------------------------------------------------------------------
    // Bepu's Simulation, BufferPool and the rigs' constraint handles are not thread safe. The 0.1.0 crash was two
    // render threads mutating them at once. Every method that changes them enters this guard: the thread that owns it may
    // re-enter, any other thread is REFUSED (the call does nothing) and counted, so a mistake shows as a counter in
    // the stress test instead of a corrupted solver.
    int _ownerThread;
    int _depth;
    long _guardViolations;

    /// <summary>How many times another thread tried to change the world while one was already changing it (must stay 0).</summary>
    public long GuardViolations => Interlocked.Read(ref _guardViolations);

    internal bool EnterMutation()
    {
        int me = System.Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref _ownerThread) == me) { _depth++; return true; }
        if (Interlocked.CompareExchange(ref _ownerThread, me, 0) != 0)
        {
            Interlocked.Increment(ref _guardViolations);
            return false;
        }
        _depth = 1;
        return true;
    }

    internal void ExitMutation()
    {
        if (--_depth == 0) Volatile.Write(ref _ownerThread, 0);
    }

    /// <summary>
    /// Bepu solver substeps per 1/60 s step. 2 since 0.8.2 (was 4): the offline comparison (tests/substeps) held the pose and fell the same way for about
    /// half the step cost. Only the comparison passes another number.
    /// </summary>
    public const int DefaultSolverSubsteps = 2;

    /// <summary>The substeps this world's solver was built with (in the 5 s log line).</summary>
    public int SolverSubsteps { get; }

    public ActiveRagdollWorld(bool includeFoliage = true, float gravityScale = 1.35f, int solverSubsteps = DefaultSolverSubsteps)
    {
        SolverSubsteps = Math.Clamp(solverSubsteps, 1, 8);
        _pool = new BufferPool();
        GravityY = HumanoidRigSpec.Gravity * gravityScale;
        _tags = new CollidableProperty<ActiveBodyTag>(_pool);
        var contacts = new ActiveContactCallbacks { Tags = _tags };
        var integrator = new ActivePoseIntegratorCallbacks
        {
            Gravity = new Vector3(0f, GravityY, 0f),
            LinearDamping = 0.03f,
            AngularDamping = 0.06f,
        };
        Simulation = BepuPhysics.Simulation.Create(_pool, contacts, integrator,
            new SolveDescription(velocityIterationCount: 4, substepCount: SolverSubsteps));
        Simulation.Deterministic = true;
        Tiles = new StaticTiles(Simulation, _pool) { IncludeFoliage = includeFoliage };
    }

    /// <summary>Adds a flat static ground box at <paramref name="groundY"/> (used for offline tests or when no IRagdollEnvironment is bound).</summary>
    struct GroundHit : IRayHitHandler
    {
        public float T;
        public Vector3 Normal;
        public bool Hit;
        public bool AllowTest(CollidableReference collidable) => collidable.Mobility == CollidableMobility.Static;
        public bool AllowTest(CollidableReference collidable, int childIndex) => collidable.Mobility == CollidableMobility.Static;
        public void OnRayHit(in BepuPhysics.Trees.RayData ray, ref float maximumT, float t, in Vector3 normal, CollidableReference collidable, int childIndex)
        {
            if (!Hit || t < T) { T = t; Normal = normal; Hit = true; }
            maximumT = t;   // keep only the nearest
        }
    }

    /// <summary>
    /// Height and surface normal of the ground (static tiles: terrain, buildings, stairs, ramps, or fallback plane) under (x, z).
    /// Read-only; call it on the thread that steps the world (the driver's frame step).
    /// </summary>
    public bool TryGroundSurface(float x, float z, float fromY, float range, out float groundY, out Vector3 normal)
    {
        groundY = 0f;
        normal = Vector3.UnitY;
        if (!float.IsFinite(x) || !float.IsFinite(z) || !float.IsFinite(fromY) || !(range > 0f)) return false;
        var handler = new GroundHit();
        Simulation.RayCast(new Vector3(x, fromY, z), -Vector3.UnitY, range, ref handler);
        if (!handler.Hit) return false;
        groundY = fromY - handler.T;
        normal = handler.Normal.LengthSquared() > 1e-6f ? Vector3.Normalize(handler.Normal) : Vector3.UnitY;
        return true;
    }

    /// <summary>The ground under a point, or <paramref name="otherwise"/>.</summary>
    public float GroundOr(Vector3 p, float otherwise) => TryGroundHeight(p.X, p.Z, p.Y + 3f, 40f, out float g) ? g : otherwise;

    public bool TryGroundHeight(float x, float z, float fromY, float range, out float groundY)
        => TryGroundSurface(x, z, fromY, range, out groundY, out _);

    /// <summary>Generic static raycast in any direction against StaticTiles (walls, railings, posts, buildings, terrain).</summary>
    public bool TryRaycast(Vector3 origin, Vector3 direction, float range, out Vector3 hitPos, out Vector3 normal)
    {
        hitPos = default;
        normal = Vector3.UnitY;
        if (!float.IsFinite(origin.X + origin.Y + origin.Z + direction.X + direction.Y + direction.Z) || !(range > 0f))
            return false;
        float lenSq = direction.LengthSquared();
        if (lenSq < 1e-8f) return false;
        Vector3 dir = direction / MathF.Sqrt(lenSq);
        var handler = new GroundHit();
        Simulation.RayCast(origin, dir, range, ref handler);
        if (!handler.Hit) return false;
        hitPos = origin + dir * handler.T;
        normal = handler.Normal.LengthSquared() > 1e-6f ? Vector3.Normalize(handler.Normal) : Vector3.UnitY;
        return true;
    }

    /// <summary>0.19.1: the time all ground loading of one frame may take together, ms; at least one piece always comes. Tests: no limit.</summary>
    public double TileMsPerFrame { get; set; } = double.PositiveInfinity;
    /// <summary>What ground loading took this frame, and how many pieces came.</summary>
    public double TileMs { get; private set; }
    public int TilesLoaded { get; private set; }

    /// <summary>A new frame: the ground loading has its time again.</summary>
    public void BeginFrame() { TileMs = 0.0; TilesLoaded = 0; }

    int LoadGround(Vector3 pos, float radius, IRagdollEnvironment env, long tick, int most, double limitMs)
    {
        int loaded = 0;
        while (loaded < most && TileMs < limitMs)
        {
            int one = 1;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Tiles.Cover(pos, radius, env, tick, ref one);
            TileMs += System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (one > 0) break;   // nothing was missing
            loaded++; TilesLoaded++;
        }
        return loaded;
    }

    /// <summary>Streams static ground/stair/building tiles around <paramref name="pos"/> even when no ragdoll rig is active (for FootIkDriver).</summary>
    public void CoverPoint(Vector3 pos, float radius = 16f)
    {
        if (_disposed) return;
        var env = Environment;
        if (env is null) return;
        if (!EnterMutation()) return;
        try
        {
            if (_fallbackGround.HasValue)
            {
                Simulation.Statics.Remove(_fallbackGround.Value);
                Simulation.Shapes.Remove(_fallbackGroundShape);
                _fallbackGround = null;
            }
            _tileTick++;
            LoadGround(pos, radius, env, _tileTick, 4, TileMsPerFrame);
            if (_tileTick % 120 == 0) Tiles.Sweep(_tileTick);
        }
        finally { ExitMutation(); }
    }

    public void EnsureFallbackGround(float groundY = 0f, float halfExtent = 2000f)
    {
        if (!EnterMutation()) return;
        try { EnsureFallbackGroundCore(groundY, halfExtent); }
        finally { ExitMutation(); }
    }

    void EnsureFallbackGroundCore(float groundY, float halfExtent)
    {
        if (_fallbackGround.HasValue)
        {
            var reference = Simulation.Statics.GetStaticReference(_fallbackGround.Value);
            reference.Pose.Position = new Vector3(0f, groundY - 5f, 0f);
            reference.UpdateBounds();
            return;
        }
        _fallbackGroundShape = Simulation.Shapes.Add(new Box(halfExtent * 2f, 10f, halfExtent * 2f));
        _fallbackGround = Simulation.Statics.Add(new StaticDescription(
            new Vector3(0f, groundY - 5f, 0f),
            Quaternion.Identity,
            _fallbackGroundShape));
    }

    /// <summary>
    /// Streams the terrain and building tiles round <paramref name="position"/> and says whether they are in (a rig spawned before they are
    /// would fall through the ground). True without an environment (the flat test ground).
    /// </summary>
    public bool PrepareAt(Vector3 position)
    {
        var env = Environment;
        if (env is null) return true;
        if (!EnterMutation()) return false;
        try
        {
            LoadGround(position, 24f, env, _tileTick + 1, 8, TileMsPerFrame);
            return Tiles.Covered(position, 24f);
        }
        finally { ExitMutation(); }
    }

    internal ref ActiveBodyTag GetTag(BodyHandle handle) => ref _tags[handle];

    internal int AllocateRigId() => _nextRigId++;

    public bool TryGetRig(long characterKey, out ActiveRagdollRig rig) => _rigs.TryGetValue(characterKey, out rig!);

    /// <summary>
    /// Gets or creates an active ragdoll rig for <paramref name="characterKey"/>, enforcing <see cref="MaxActiveRigs"/>
    /// by evicting the farthest rig from <paramref name="cameraPos"/> if needed.
    /// </summary>
    public ActiveRagdollRig? GetOrCreateRig(long characterKey, Vector3 cameraPos, RigBuild build)
    {
        if (!EnterMutation()) return null;
        try { return GetOrCreateRigCore(characterKey, build.RootWorldPos, cameraPos, build); }
        finally { ExitMutation(); }
    }

    ActiveRagdollRig? GetOrCreateRigCore(long characterKey, Vector3 worldPos, Vector3 cameraPos, RigBuild build)
    {
        if (!build.IsValid()) { InvalidBuilds++; return null; }
        if (_rigs.TryGetValue(characterKey, out var existing))
            return existing;

        if (_rigs.Count >= MaxActiveRigs)
        {
            if (!TryEvictFarthest(cameraPos, Vector3.DistanceSquared(worldPos, cameraPos)))
                return null;
        }

        var rig = new ActiveRagdollRig(this, characterKey, build) { SmpPolicy = SmpPolicy, ClipBank = ClipBank };
        if (rig.SegmentCount < 8) { rig.Dispose(); InvalidBuilds++; return null; }   // not a humanoid skeleton
        _rigs[characterKey] = rig;
        return rig;
    }

    bool TryEvictFarthest(Vector3 cameraPos, float candidateDistSq)
    {
        long farthestKey = 0;
        float farthestDistSq = candidateDistSq;
        bool found = false;

        foreach (var (key, rig) in _rigs)
        {
            float dSq = Vector3.DistanceSquared(rig.RootWorldPosition, cameraPos);
            // Prefer evicting idle/nearly-finished rigs before active ones.
            if (rig.IsFinished) dSq += 1e9f;
            if (dSq > farthestDistSq)
            {
                farthestDistSq = dSq;
                farthestKey = key;
                found = true;
            }
        }

        if (!found) return false;
        RemoveRig(farthestKey);
        return true;
    }

    public void RemoveRig(long characterKey)
    {
        if (!EnterMutation()) return;
        try
        {
            if (_rigs.Remove(characterKey, out var rig))
                rig.Dispose();
        }
        finally { ExitMutation(); }
    }

    /// <summary>
    /// Advances the Bepu simulation in fixed 1/60 s substeps, updating <see cref="StaticTiles"/> if an
    /// <see cref="IRagdollEnvironment"/> is supplied and pruning finished rigs.
    /// </summary>
    public void Step(float dt, IRagdollEnvironment? environment = null)
    {
        if (!EnterMutation()) return;
        try { StepCore(dt, environment); }
        finally { ExitMutation(); }
    }

    void StepCore(float dt, IRagdollEnvironment? environment)
    {
        if (!_disposed && dt > 0f && float.IsFinite(dt)) Elapsed += dt;
        if (_disposed || _rigs.Count == 0) return;

        dt = Math.Clamp(dt, 0f, FixedSubstepDt * MaxSubstepsPerFrame);
        _accumulator += dt;
        _tileTick++;

        var env = environment ?? Environment;
        if (env is not null)
        {
            // Real StaticTiles ground/building/foliage environment is live: remove any flat fallback ground.
            if (_fallbackGround.HasValue)
            {
                Simulation.Statics.Remove(_fallbackGround.Value);
                Simulation.Shapes.Remove(_fallbackGroundShape);
                _fallbackGround = null;
            }

            // The bodies that move now have a little more than the hits that wait for their ground.
            int most = 8;
            foreach (var rig in _rigs.Values)
            {
                if (most <= 0) break;
                most -= LoadGround(rig.RootWorldPosition, 24f, env, _tileTick, most, TileMsPerFrame * 1.6);
            }
            if (_tileTick % 60 == 0) Tiles.Sweep(_tileTick);
        }

        int steps = 0;
        while (_accumulator >= FixedSubstepDt && steps < MaxSubstepsPerFrame)
        {
            foreach (var rig in _rigs.Values)
                rig.PreStep(FixedSubstepDt);

            Simulation.Timestep(FixedSubstepDt);

            foreach (var rig in _rigs.Values)
                rig.PostStep(FixedSubstepDt);

            _accumulator -= FixedSubstepDt;
            steps++;
        }

        // Prune fully recovered standing reactions so idle characters cost zero physics.
        _evictScratch.Clear();
        foreach (var (key, rig) in _rigs)
            if (rig.IsFinished) _evictScratch.Add(key);
        foreach (var key in _evictScratch)
            RemoveRig(key);
    }

    public void Dispose()
    {
        if (!EnterMutation()) return;
        try { DisposeCore(); }
        finally { ExitMutation(); }
    }

    void DisposeCore()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var rig in _rigs.Values)
            rig.Dispose();
        _rigs.Clear();
        _memory.Clear();

        if (_fallbackGround.HasValue)
        {
            Simulation.Statics.Remove(_fallbackGround.Value);
            Simulation.Shapes.Remove(_fallbackGroundShape);
            _fallbackGround = null;
        }

        Simulation.Dispose();
        _pool.Clear();
    }
}

/// <summary>
/// 0.12.0: pure-math bystander collision bowling test — when a flying/falling ragdoll slams into a nearby standing humanoid,
/// computes the directional hit impulse and equivalent damage so bystanders stagger, stumble-step, or topple like dominoes.
/// </summary>
public static class BystanderBowling
{
    public const float MinHorizontalSpeed = 14f;    // 1.4 m/s (10 u = 1 m)
    public const float ContactRadius = 5.8f;        // 0.58 m capsule-to-capsule contact
    public const float MaxVerticalGap = 14f;        // 1.4 m torso overlap window

    public static bool CheckImpact(Vector3 ragdollCom, Vector3 ragdollVel, Vector3 bystanderFeet,
        out Vector3 travelDir, out float impactDamage)
    {
        travelDir = default;
        impactDamage = 0f;
        if (!RigBuild.Finite(ragdollCom) || !RigBuild.Finite(ragdollVel) || !RigBuild.Finite(bystanderFeet))
            return false;

        float hSpeedSq = ragdollVel.X * ragdollVel.X + ragdollVel.Z * ragdollVel.Z;
        if (hSpeedSq < MinHorizontalSpeed * MinHorizontalSpeed) return false;

        float dx = bystanderFeet.X - ragdollCom.X;
        float dz = bystanderFeet.Z - ragdollCom.Z;
        float distSq = dx * dx + dz * dz;
        if (distSq > ContactRadius * ContactRadius || distSq < 1e-4f) return false;

        // Compare ragdoll CoM against bystander torso height (~9 u above feet).
        float dy = MathF.Abs(ragdollCom.Y - (bystanderFeet.Y + 9f));
        if (dy > MaxVerticalGap) return false;

        float hSpeed = MathF.Sqrt(hSpeedSq);
        float dist = MathF.Sqrt(distSq);
        float approach = (ragdollVel.X * dx + ragdollVel.Z * dz) / (hSpeed * dist);
        if (approach < 0.25f) return false;

        float speed = ragdollVel.Length();
        travelDir = speed > 1e-4f ? ragdollVel / speed : new Vector3(dx / dist, 0f, dz / dist);
        impactDamage = Math.Clamp(hSpeed * 1.15f * approach, 18f, 65f);
        return true;
    }
}
