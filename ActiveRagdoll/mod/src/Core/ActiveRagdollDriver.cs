// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// The thread rule of 0.1.1 (after the 0.1.0 crash: two render threads changed one Bepu Simulation at once).
//
//  * ONE thread changes the world, once a frame: RunFrame (the mod calls it from Meitou's per-frame hook on the host thread).
//    It drains the hits, creates / evicts / disposes rigs, applies the master poses, steps Bepu, then PUBLISHES immutable snapshots.
//    RunFrame holds a gate (Monitor.TryEnter): a second caller returns false at once instead of waiting or touching anything.
//  * Any number of threads (Meitou poses characters in a Parallel.For) only: IsActive (lock free), SubmitMasterPose (a per-character
//    slot under its own lock) and TryCopyPose (copies a published snapshot). None of them reaches the Simulation.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Meitou.Data.Characters;

namespace PZA.ActiveRagdoll.Meitou.Core;

/// <summary>What a rig's pose was at the end of the last step (arrays by skeleton bone handle).</summary>
public sealed class RigPoseSnapshot(int boneCount, float weight)
{
    public readonly float Weight = weight;
    public bool LegsAnimated;
    /// <summary>0..1 through the get-up after a fall, 0 otherwise.</summary>
    public float GetUp;
    /// <summary>The character's place the pose is measured from when the body falls by itself (null: it goes with its character), and its root bone.</summary>
    public Vector3? FallsFrom;
    public int RootBone = -1;
    public readonly bool[] Set = new bool[boneCount];
    public readonly Quaternion[] Rotation = new Quaternion[boneCount];
    public readonly Vector3[] Position = new Vector3[boneCount];
}

public sealed class ActiveRagdollDriver
{
    /// <summary>The animated pose a render thread read for a character this frame (read by the step thread).</summary>
    sealed class MasterSlot
    {
        public readonly object Lock = new();
        public IReadOnlyDictionary<string, int>? BoneMap;
        public int[] Parent = [];
        public Quaternion[] RestRot = [];
        public Vector3[] RestPos = [];
        public long Stamp = -1000;
        public int BoneCount;
        public Vector3 RootPos;
        public Quaternion RootRot = Quaternion.Identity;
        public Quaternion[] Rot = [];
        public Vector3[] Pos = [];
        public int Count;
        public bool Fresh;
    }

    /// <summary>Everything the render threads may read: replaced as one object, never changed.</summary>
    sealed class Published
    {
        public static readonly Published Empty = new();
        public HashSet<long> Active = [];
        public HashSet<long> Upright = [];
        public Dictionary<long, ActiveRagdollMode> Modes = [];
        public Dictionary<long, RigPoseSnapshot> Poses = [];
    }

    readonly object _gate = new();
    readonly ConcurrentDictionary<long, MasterSlot> _slots = new();
    readonly ConcurrentDictionary<long, long> _wanted = new();   // key -> frame it was wanted
    readonly ConcurrentDictionary<long, long> _handed = new();   // key -> frame number it was last left to Meitou's ragdoll
    readonly Dictionary<long, BonePose> _scratch = [];            // step thread only
    readonly List<long> _keyScratch = [];
    readonly Stopwatch _clock = Stopwatch.StartNew();
    Published _published = Published.Empty;
    RigDebugSnapshot[]? _debug;
    long _frame;
    long _skippedFrames;
    double _stepMsTotal, _stepMsMax;
    long _steps;

    public ActiveRagdollDriver(ActiveRagdollWorld world) => World = world;

    /// <summary>True when the character is held by an upright standing reaction that writes a pose (read-only, any thread). Key = <c>Live.Key &amp; 0x00FFFFFFFFFFFFFF</c>.</summary>
    public bool IsUprightPose(long key) => Volatile.Read(ref _published).Upright.Contains(key);

    /// <summary>0.14.0: what the character's rig is doing (null: no rig). Any thread.</summary>
    public ActiveRagdollMode? ModeOf(long key) => Volatile.Read(ref _published).Modes.TryGetValue(key, out var m) ? m : null;

    public ActiveRagdollWorld World { get; }

    /// <summary>Whether the debug picture is built each frame (set from any thread).</summary>
    public volatile bool DebugEnabled;

    /// <summary>The last debug picture (null while the debug view is off).</summary>
    public RigDebugSnapshot[]? DebugFrame => Volatile.Read(ref _debug);

    public long Frame => Interlocked.Read(ref _frame);
    public long SkippedFrames => Interlocked.Read(ref _skippedFrames);
    public long Steps => Interlocked.Read(ref _steps);
    public double StepMsTotal => _stepMsTotal;
    public double StepMsMax => _stepMsMax;

    /// <summary>Takes (and resets) the step cost maximum since the last call.</summary>
    public double TakeStepMsMax() { double m = _stepMsMax; _stepMsMax = 0; return m; }

    // ---- Any thread -----------------------------------------------------------------------------------------------

    /// <summary>Whether a rig exists for this character as of the last published frame. Lock free.</summary>
    public bool IsActive(long key) => Volatile.Read(ref _published).Active.Contains(key) || _wanted.ContainsKey(key);

    /// <summary>The step thread wants this character's animated pose (a hit came, its rig is not built yet): the render threads submit it from now on.</summary>
    public void Want(long key) => _wanted[key] = Interlocked.Read(ref _frame);

    /// <summary>Whether any character has a rig or is waiting for one (lock free): the renderer hooks skip all their work when not.</summary>
    public bool AnyActiveOrWanted => Volatile.Read(ref _published).Active.Count > 0 || !_wanted.IsEmpty;

    // 0.8.3: what the renderer did with a character that waits for its rig, so a hit dropped for want of a pose says why (bits, ORed).
    public const int SeenInList = 1, SeenOffScreen = 2, SeenFrozen = 4, SeenPortraitOnly = 8, SeenForced = 16, SeenReposed = 32,
        SeenRagdoll = 64, SeenNoLayers = 128, SeenSubmitted = 256;
    readonly ConcurrentDictionary<long, int> _renderSeen = new();

    /// <summary>Notes what the renderer did with a waiting or active character this frame (render thread; ORed into its record).</summary>
    public void NoteRender(long key, int bits) => _renderSeen.AddOrUpdate(key, bits, (_, old) => old | bits);

    /// <summary>What the renderer did with this character since its record was last taken (0: it never came by), and forgets it.</summary>
    public int TakeRenderSeen(long key) => _renderSeen.TryRemove(key, out int bits) ? bits : 0;

    /// <summary>The record's bits as words, for the log.</summary>
    public static string RenderSeenText(int bits)
    {
        if (bits == 0) return "never in the renderer's list (not drawn: beyond the draw distance, hidden or culled as tiny)";
        var parts = new List<string>();
        if ((bits & SeenInList) != 0) parts.Add("in the list");
        if ((bits & SeenOffScreen) != 0) parts.Add("off screen");
        if ((bits & SeenFrozen) != 0) parts.Add("frozen (held pose)");
        if ((bits & SeenPortraitOnly) != 0) parts.Add("portrait only");
        if ((bits & SeenForced) != 0) parts.Add("re-pose forced");
        if ((bits & SeenReposed) != 0) parts.Add("reposed");
        if ((bits & SeenRagdoll) != 0) parts.Add("held by Meitou's ragdoll");
        if ((bits & SeenNoLayers) != 0) parts.Add("no animation layers");
        if ((bits & SeenSubmitted) != 0) parts.Add("pose submitted");
        return string.Join(", ", parts);
    }

    /// <summary>Hands the animated pose of an active character to the step thread (copies the spans; the caller keeps its scratch).</summary>
    public void SubmitMasterPose(long key, IReadOnlyDictionary<string, int>? boneMap, int[] parent, Quaternion[] restRot, Vector3[] restPos,
        int boneCount, Vector3 rootPos, Quaternion rootRot, ReadOnlySpan<Quaternion> rotations, ReadOnlySpan<Vector3> positions)
    {
        var slot = _slots.GetOrAdd(key, static _ => new MasterSlot());
        long stamp = Interlocked.Read(ref _frame);
        lock (slot.Lock)
        {
            slot.BoneMap = boneMap;
            slot.Parent = parent; slot.RestRot = restRot; slot.RestPos = restPos;
            slot.Stamp = stamp;
            slot.BoneCount = boneCount;
            slot.RootPos = rootPos;
            slot.RootRot = rootRot;
            int n = Math.Min(rotations.Length, positions.Length);
            if (slot.Rot.Length < n) { slot.Rot = new Quaternion[n]; slot.Pos = new Vector3[n]; }
            rotations[..n].CopyTo(slot.Rot);
            positions[..n].CopyTo(slot.Pos);
            slot.Count = n;
            slot.Fresh = true;
        }
    }

    /// <summary>Notes that Meitou's own ragdoll holds this character, so the mod left it alone this frame (shown in the debug label).</summary>
    public void NoteHandedToMeitou(long key) => _handed[key] = Interlocked.Read(ref _frame);

    /// <summary>The pose of this frame's picture: published before the game's next tick starts beside the drawing (null: no rig). Never changed once made.</summary>
    public RigPoseSnapshot? SnapshotOf(long key) => Volatile.Read(ref _published).Poses.GetValueOrDefault(key);

    /// <summary>
    /// Copies the character's published pose into <paramref name="destination"/> (sizes must match). False when there is none or its weight is nil.
    /// </summary>
    public bool TryCopyPose(long key, BonePose destination) => TryCopyPose(key, destination, out _);

    public bool TryCopyPose(long key, BonePose destination, out bool legsAnimated) => TryCopyPose(key, destination, out legsAnimated, out _);

    public bool TryCopyPose(long key, BonePose destination, out bool legsAnimated, out float getUp) => TryCopyPose(key, destination, null, out legsAnimated, out getUp);

    /// <param name="world">Where the character is drawn now: a body that falls by itself stays where it is in the world.</param>
    public bool TryCopyPose(long key, BonePose destination, Matrix4x4? world, out bool legsAnimated, out float getUp)
    {
        legsAnimated = false; getUp = 0f;
        if (!Volatile.Read(ref _published).Poses.TryGetValue(key, out var snap)) return false;
        if (snap.Set.Length != destination.Set.Length || snap.Weight <= 0.005f) return false;
        destination.Weight = snap.Weight;
        legsAnimated = snap.LegsAnimated; getUp = snap.GetUp;
        Array.Copy(snap.Set, destination.Set, snap.Set.Length);
        Array.Copy(snap.Rotation, destination.Rotation, snap.Rotation.Length);
        Array.Copy(snap.Position, destination.Position, snap.Position.Length);
        if (world is { } at && snap.FallsFrom is { } from && snap.RootBone >= 0 && snap.RootBone < snap.Set.Length && snap.Set[snap.RootBone] && Matrix4x4.Invert(at, out var back))
        {
            var shift = Vector3.TransformNormal(from - at.Translation, back);
            if (shift.LengthSquared() < 30f * 30f) destination.Position[snap.RootBone] += shift;   // not finite, or somewhere else altogether: as it was
        }
        return true;
    }

    // ---- The one thread -------------------------------------------------------------------------------------------

    /// <summary>
    /// The frame's world change: <paramref name="beforeStep"/> (hits, tuning), master poses, one Bepu step, snapshots. Returns false, doing
    /// nothing, when another thread is already inside (the caller just skips the frame).
    /// </summary>
    public bool RunFrame(float dt, Action<ActiveRagdollWorld>? beforeStep = null)
    {
        if (!Monitor.TryEnter(_gate))
        {
            Interlocked.Increment(ref _skippedFrames);
            return false;
        }
        try
        {
            Interlocked.Increment(ref _frame);
            World.BeginFrame();
            long whole = Stopwatch.GetTimestamp(); double gc = GC.GetTotalPauseDuration().TotalMilliseconds; int rigs = World.ActiveCount;
            long losses = ActiveRagdollRig.TotalBalanceLosses;
            beforeStep?.Invoke(World);
            double before = Stopwatch.GetElapsedTime(whole).TotalMilliseconds, groundBefore = World.TileMs;
            ApplyMasterPoses();
            long t0 = Stopwatch.GetTimestamp();
            World.Step(dt);
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            _steps++; _stepMsTotal += ms; if (ms > _stepMsMax) _stepMsMax = ms;
            Publish();
            NoteSlowFrame(Stopwatch.GetElapsedTime(whole).TotalMilliseconds, before, groundBefore, ms, GC.GetTotalPauseDuration().TotalMilliseconds - gc, rigs, losses);
            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>A frame of ours above this many ms is written down with what it was spent on.</summary>
    const double SlowFrameMs = 8.0;
    const int MaxSlowNotes = 40;
    double _tileMsMax, _frameMsMax;
    long _tilesOverTime;
    public long SlowFrames { get; private set; }

    void NoteSlowFrame(double all, double before, double groundBefore, double step, double gc, int rigs, long losses)
    {
        if (all > _frameMsMax) _frameMsMax = all;
        if (World.TileMs > _tileMsMax) _tileMsMax = World.TileMs;
        if (World.TileMs >= World.TileMsPerFrame) _tilesOverTime++;
        if (all < SlowFrameMs) return;
        if (++SlowFrames > MaxSlowNotes) return;
        ActiveRagdollRig.Log?.Invoke($"ActiveRagdoll: slow frame {all:0.0} ms: hits and new bodies {before - groundBefore:0.0}, ground {World.TileMs:0.0} ({World.TilesLoaded} pieces), "
            + $"physics {step - (World.TileMs - groundBefore):0.0}, of it all the game's own memory clean-up {gc:0.0}; bodies {rigs} to {World.ActiveCount}, falls so far {losses}, begun now {ActiveRagdollRig.TotalBalanceLosses - losses}");
    }

    /// <summary>For the 5 s line; the maxima start anew.</summary>
    public string TakeFrameWords()
    {
        string s = $"frame ms max={_frameMsMax:0.0} ground ms max={_tileMsMax:0.0} (cut off {_tilesOverTime}) slow frames={SlowFrames}";
        _frameMsMax = _tileMsMax = 0.0;
        return s;
    }

    /// <summary>Removes every rig and its slots (a new world, the mod switched off). Waits for the gate: the host thread only.</summary>
    public void ClearRigs()
    {
        lock (_gate)
        {
            _keyScratch.Clear();
            foreach (var rig in World.Rigs) _keyScratch.Add(rig.CharacterKey);
            foreach (var k in _keyScratch) World.RemoveRig(k);
            _keyScratch.Clear();
            _slots.Clear(); _handed.Clear(); _wanted.Clear(); _scratch.Clear(); _renderSeen.Clear();
            Volatile.Write(ref _published, Published.Empty);
            Volatile.Write(ref _debug, null);
        }
    }

    /// <summary>
    /// A rig's build input from the animated pose a render thread submitted in the last few frames (null when none came yet or it is not usable).
    /// The world-changing thread only.
    /// </summary>
    public RigBuild? TryBuild(long key)
    {
        if (!_slots.TryGetValue(key, out var slot)) return null;
        long now = Interlocked.Read(ref _frame);
        lock (slot.Lock)
        {
            if (slot.BoneMap is null || slot.Count <= 0 || slot.Count != slot.BoneCount || now - slot.Stamp > 4) return null;
            return new RigBuild
            {
                BoneMap = slot.BoneMap, Parent = slot.Parent, RestRot = slot.RestRot, RestPos = slot.RestPos,
                PoseRot = slot.Rot.AsSpan(0, slot.Count).ToArray(), PosePos = slot.Pos.AsSpan(0, slot.Count).ToArray(),
                RootWorldPos = slot.RootPos, RootWorldRot = slot.RootRot,
            };
        }
    }

    void ApplyMasterPoses()
    {
        foreach (var rig in World.Rigs)
        {
            if (!_slots.TryGetValue(rig.CharacterKey, out var slot)) continue;
            lock (slot.Lock)
            {
                if (!slot.Fresh) continue;
                rig.SetMasterPose(slot.RootPos, slot.RootRot, slot.Rot.AsSpan(0, slot.Count), slot.Pos.AsSpan(0, slot.Count));
                slot.Fresh = false;
            }
        }
    }

    void Publish()
    {
        var active = new HashSet<long>();
        var upright = new HashSet<long>();
        var modes = new Dictionary<long, ActiveRagdollMode>();
        var poses = new Dictionary<long, RigPoseSnapshot>();
        bool debug = DebugEnabled;
        var debugRigs = debug ? new List<RigDebugSnapshot>() : null;
        long frame = Interlocked.Read(ref _frame);

        foreach (var rig in World.Rigs)
        {
            long key = rig.CharacterKey;
            active.Add(key);
            if (rig.Mode != ActiveRagdollMode.StandingHitReaction || rig.IsUprightActive) modes[key] = rig.Mode;
            if (rig.IsUprightActive) upright.Add(key);
            if (!_slots.TryGetValue(key, out var slot)) continue;   // never posed yet: nothing to publish

            int boneCount;
            lock (slot.Lock) boneCount = slot.BoneCount;
            if (boneCount <= 0) continue;

            if (!_scratch.TryGetValue(key, out var bp) || bp.Set.Length != boneCount)
                _scratch[key] = bp = new BonePose(boneCount);
            rig.WriteToBonePose(bp);

            var snap = new RigPoseSnapshot(boneCount, bp.Weight);
            snap.LegsAnimated = rig.LegsAnimated;
            snap.GetUp = rig.GetUpForGround;
            snap.FallsFrom = rig.FallsFrom; snap.RootBone = rig.RootBoneHandle;
            Array.Copy(bp.Set, snap.Set, boneCount);
            Array.Copy(bp.Rotation, snap.Rotation, boneCount);
            Array.Copy(bp.Position, snap.Position, boneCount);
            poses[key] = snap;

            if (debugRigs is not null)
            {
                bool handed = _handed.TryGetValue(key, out long f) && frame - f <= 3;
                debugRigs.Add(rig.CaptureDebug(handed));
            }
        }

        // A wanted character stops being wanted once its rig exists, or after 30 frames without one.
        foreach (var (wk, wf) in _wanted)
            if (active.Contains(wk) || frame - wf > 30) _wanted.TryRemove(wk, out _);

        // Forget what belongs to characters that have no rig any more.
        _keyScratch.Clear();
        foreach (var k in _slots.Keys) if (!active.Contains(k) && !_wanted.ContainsKey(k)) _keyScratch.Add(k);
        foreach (var k in _keyScratch) { _slots.TryRemove(k, out _); _handed.TryRemove(k, out _); }
        foreach (var k in _renderSeen.Keys) if (!active.Contains(k) && !_wanted.ContainsKey(k)) _renderSeen.TryRemove(k, out _);
        _keyScratch.Clear();
        foreach (var k in _scratch.Keys) if (!active.Contains(k)) _keyScratch.Add(k);
        foreach (var k in _keyScratch) _scratch.Remove(k);

        Volatile.Write(ref _published, new Published { Active = active, Upright = upright, Modes = modes, Poses = poses });
        Volatile.Write(ref _debug, debugRigs?.ToArray());
    }
}
