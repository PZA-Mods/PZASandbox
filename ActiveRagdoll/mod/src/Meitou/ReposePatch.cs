// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// Safe Harmony prefix on CharacterRenderer.Repose (render thread only, display-only, unhashed).
// Runs BEFORE scratch.Pose so any downstream render hooks (e.g. LEAFMeitou cloth/beads in ReposePostfix)
// automatically react to the physics-driven body pose.

using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ragdolls;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

public static class ReposePatch
{
    static readonly ConditionalWeakTable<SkeletonRig, Dictionary<string, int>> s_boneMaps = new();

    /// <summary>A skeleton's rest pose (no animation), made once per skeleton: the rig's frames and limits come from it.</summary>
    sealed class RestInfo(Quaternion[] rot, Vector3[] pos) { public readonly Quaternion[] Rot = rot; public readonly Vector3[] Pos = pos; }
    static readonly ConditionalWeakTable<SkeletonRig, RestInfo> s_rests = new();

    public static (Quaternion[] Rot, Vector3[] Pos) RestOf(SkeletonRig rig)
    {
        var info = s_rests.GetValue(rig, static r =>
        {
            var sc = r.Rent();
            try
            {
                sc.PoseDerived(null, default, overrides: null, pitch: (0f, 0f));
                return new RestInfo((Quaternion[])sc.DerivedRotation.Clone(), (Vector3[])sc.DerivedPosition.Clone());
            }
            finally { r.Return(sc); }
        });
        return (info.Rot, info.Pos);
    }
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, BonePose> s_poseBuffers = new();
    static readonly Stopwatch s_clock = Stopwatch.StartNew();

    static ActiveRagdollDriver? s_driver;
    static HitBridge? s_hits;
    static ActiveRagdollSettings? s_settings;
    static Action<string>? s_log;
    static double s_lastStepSec;
    static long s_exceptions;   // Interlocked

    // 5-second summary (every rule logs when it fires): totals since start, and the change since the last line.
    static long s_hitCount, s_reactions, s_capped, s_poseWrites, s_meitouRagdollSkips, s_firstHitLogged;   // poseWrites / skips: Interlocked (render threads); the rest host thread
    static double s_lastReportSec;
    static long s_lastHits, s_lastReactions, s_lastCapped, s_lastPoseWrites, s_lastSkips, s_lastSteps;

    // Reflected Meitou renderer members (read-only animation-layer sampler until PoseModifierContext exposes Layers/Shape/HeadPitch).
    static Type? s_characterRenderer;
    static Type? s_liveType;
    static Type? s_charStateType;
    static FieldInfo? s_rendererLayers;
    static FieldInfo? s_liveAsset;
    static FieldInfo? s_liveWorld;
    static FieldInfo? s_liveBones;
    static FieldInfo? s_liveKey;
    static FieldInfo? s_liveLayerStart;
    static FieldInfo? s_liveLayerCount;
    static FieldInfo? s_liveHeadPitch;
    static FieldInfo? s_assetRig;
    static FieldInfo? s_assetShape;

    /// <summary>0.10.2: Meitou 0.46.0 dropped the frame's shared layer array; a private LayersOf(in Live) builds one character's layers in a per-thread list.</summary>
    delegate ReadOnlySpan<ActiveLayer> LayersOfFn(object renderer, object liveBoxed);
    static LayersOfFn? s_layersOf;

    /// <summary>Meitou up to 0.45: the layers are a slice of CharacterRenderer._layers.</summary>
    static bool HasLayerArray => s_rendererLayers is not null && s_liveLayerStart is not null && s_liveLayerCount is not null;

    static long s_forcedReposes;   // Interlocked (host/render thread)

    static Func<object, long>? s_keyOf;

    /// <summary>Reads Live.Key from the boxed struct without boxing the long (a compiled getter; the prefix runs for every drawn character).</summary>
    static long KeyOf(object liveBoxed)
    {
        var get = s_keyOf;
        if (get is null)
        {
            var p = System.Linq.Expressions.Expression.Parameter(typeof(object), "o");
            var body = System.Linq.Expressions.Expression.Field(System.Linq.Expressions.Expression.Convert(p, s_liveType!), s_liveKey!);
            s_keyOf = get = System.Linq.Expressions.Expression.Lambda<Func<object, long>>(System.Linq.Expressions.Expression.Convert(body, typeof(long)), p).Compile();
        }
        return get(liveBoxed);
    }

    public static bool IsBound => s_characterRenderer is not null && s_liveType is not null
                                  && s_charStateType is not null && s_liveBones is not null
                                  && s_liveWorld is not null && s_liveKey is not null
                                  && s_assetRig is not null && (HasLayerArray || s_layersOf is not null);

    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, BonePose> s_turnPoseReady = new();

    internal static void NotePoseModifierForced() => Interlocked.Increment(ref s_forcedReposes);

    internal static void NoteMeitouRagdollSkip(ActiveRagdollDriver driver, long rigKey)
    {
        Interlocked.Increment(ref s_meitouRagdollSkips);
        driver.NoteHandedToMeitou(rigKey);
        driver.NoteRender(rigKey, ActiveRagdollDriver.SeenReposed | ActiveRagdollDriver.SeenRagdoll);
    }

    internal static BonePose? CopyRigPoseForModifier(ActiveRagdollDriver driver, long rigKey, SkeletonRig skelRig, in Matrix4x4 world)
    {
        var bonePose = s_poseBuffers.GetOrAdd(rigKey, static _ => new BonePose(0));
        if (bonePose.Set.Length != skelRig.BoneCount)
        {
            bonePose = new BonePose(skelRig.BoneCount);
            s_poseBuffers[rigKey] = bonePose;
        }
        if (driver.TryCopyPose(rigKey, bonePose, world, out bool legsAnimated, out float getUp))
        {
            if (Falls.Count > 0 && Falls.Of(rigKey) is { Shown: true, From: { } from } fall) FootHoldDriver.EaseLoose(rigKey, skelRig, bonePose, from, FallTable.Keep(fall, Claims.Now));
            FootHoldDriver.MarkFrame(rigKey, FootHoldDriver.Apply(rigKey, skelRig, in world, bonePose, legsAnimated, getUp), meitouPosed: false);
            Interlocked.Increment(ref s_poseWrites);
            return bonePose;
        }
        return null;
    }

    /// <summary>0.15.0: the pose to go on drawing while a fall waits for its rig (null: nothing held).</summary>
    internal static BonePose? HeldPose(long key, SkeletonRig rig)
    {
        if (!Falls.IsWaiting(key) || Falls.Of(key) is not { Shown: false, From: { } from } || from.Rot.Length != rig.BoneCount) return null;
        var map = GetBoneMap(rig);
        return from.ToBonePose(rig, map.GetValueOrDefault("Bip01 Neck", -1), map.GetValueOrDefault("Bip01 Head", -1), FootHoldDriver.PitchOf(key));
    }

    internal static BonePose? TakeTurnHipPoseForModifier(long rigKey)
    {
        if (s_turnPoseReady.TryRemove(rigKey, out var pose))
        {
            Interlocked.Increment(ref s_poseWrites);
            return pose;
        }
        return null;
    }

    public static List<string> Apply(Harmony harmony, ActiveRagdollDriver driver, HitBridge hits,
        ActiveRagdollSettings settings, Action<string> log)
    {
        s_driver = driver;
        s_hits = hits;
        s_settings = settings;
        s_log = log;
        ActiveRagdollRig.Log = log;
        s_lastStepSec = s_clock.Elapsed.TotalSeconds;

        var report = new List<string>();
        ResolveTypes(report);
        if (!IsBound)
        {
            report.Add("ActiveRagdoll: ReposePatch not applied (missing required renderer members).");
            return report;
        }

        var target = AccessTools.Method(s_characterRenderer!, "Repose",
            [s_liveType!.MakeByRefType(), s_charStateType!]);
        if (target is null)
        {
            report.Add("MISSING CharacterRenderer.Repose(ref Live, CharState)");
            return report;
        }

        var prefix = new HarmonyMethod(AccessTools.Method(typeof(ReposePatch), nameof(ReposePrefix)));
        harmony.Patch(target, prefix: prefix);
        report.Add($"patched CharacterRenderer.Repose({s_liveType!.Name}&, {s_charStateType!.Name}) read-only layer sampler (NeedsRepose & BonePose via public IPoseModifier)");
        return report;
    }

    /// <summary>Resolves all reflection targets without patching (callable by offline verification tools).</summary>
    public static List<string> ProbeTargets()
    {
        var report = new List<string>();
        ResolveTypes(report);
        if (s_characterRenderer is not null && s_liveType is not null && s_charStateType is not null)
        {
            var m = AccessTools.Method(s_characterRenderer, "Repose", [s_liveType.MakeByRefType(), s_charStateType]);
            report.Add(m is not null ? "FOUND CharacterRenderer.Repose" : "MISSING CharacterRenderer.Repose");
        }
        return report;
    }

    static void ResolveTypes(List<string> report)
    {
        s_characterRenderer = AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterRenderer");
        if (s_characterRenderer is null)
        {
            report.Add("MISSING Meitou.Game.Rendering.Characters.CharacterRenderer");
            return;
        }
        report.Add("FOUND CharacterRenderer");

        s_liveType = AccessTools.Inner(s_characterRenderer, "Live");
        s_charStateType = AccessTools.Inner(s_characterRenderer, "CharState");
        s_rendererLayers = AccessTools.Field(s_characterRenderer, "_layers");
        report.Add(s_liveType is not null ? "FOUND CharacterRenderer+Live" : "MISSING CharacterRenderer+Live");
        report.Add(s_charStateType is not null ? "FOUND CharacterRenderer+CharState" : "MISSING CharacterRenderer+CharState");

        if (s_liveType is not null)
        {
            s_liveAsset = AccessTools.Field(s_liveType, "Asset");
            s_liveWorld = AccessTools.Field(s_liveType, "World");
            s_liveBones = AccessTools.Field(s_liveType, "Bones");
            s_liveKey = AccessTools.Field(s_liveType, "Key");
            s_liveLayerStart = AccessTools.Field(s_liveType, "LayerStart");
            s_liveLayerCount = AccessTools.Field(s_liveType, "LayerCount");
            s_liveHeadPitch = AccessTools.Field(s_liveType, "HeadPitch");

            report.Add(s_liveAsset is not null ? "FOUND Live.Asset" : "MISSING Live.Asset");
            report.Add(s_liveWorld is not null ? "FOUND Live.World" : "MISSING Live.World");
            report.Add(s_liveBones is not null ? "FOUND Live.Bones" : "MISSING Live.Bones");
            report.Add(s_liveKey is not null ? "FOUND Live.Key" : "MISSING Live.Key");
            s_layersOf = HasLayerArray ? null : BindLayersOf();
            report.Add(HasLayerArray ? "FOUND CharacterRenderer._layers + Live.LayerStart / LayerCount (Meitou up to 0.45)"
                : s_layersOf is not null ? "FOUND CharacterRenderer.LayersOf(in Live) (Meitou 0.46+)"
                : "MISSING the animation layers (neither CharacterRenderer._layers with Live.LayerStart / LayerCount nor LayersOf(in Live))");
            report.Add(s_liveHeadPitch is not null ? "FOUND Live.HeadPitch" : "MISSING Live.HeadPitch");

            if (s_liveAsset is not null)
            {
                s_assetRig = AccessTools.Field(s_liveAsset.FieldType, "Rig");
                s_assetShape = AccessTools.Field(s_liveAsset.FieldType, "Shape");
                report.Add(s_assetRig is not null ? "FOUND CharacterAsset.Rig" : "MISSING CharacterAsset.Rig");
                report.Add(s_assetShape is not null ? "FOUND CharacterAsset.Shape" : "MISSING CharacterAsset.Shape");
            }
        }
    }

    /// <summary>A span cannot come back through MethodInfo.Invoke, so a small dynamic method unboxes the Live and makes the call.</summary>
    static LayersOfFn? BindLayersOf()
    {
        var m = s_characterRenderer!.GetMethod("LayersOf", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, [s_liveType!.MakeByRefType()], null);
        if (m is null || m.ReturnType != typeof(ReadOnlySpan<ActiveLayer>)) return null;
        var d = new DynamicMethod("PzaLayersOf", typeof(ReadOnlySpan<ActiveLayer>), [typeof(object), typeof(object)], typeof(ReposePatch).Module, skipVisibility: true);
        var il = d.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, s_characterRenderer);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox, s_liveType);
        il.Emit(OpCodes.Call, m);
        il.Emit(OpCodes.Ret);
        return d.CreateDelegate<LayersOfFn>();
    }

    /// <summary>The character's animation layers this frame; false when the array and the slice disagree. The span holds until this thread's next call.</summary>
    public static bool TryLayers(object renderer, object liveBoxed, out ReadOnlySpan<ActiveLayer> span)
    {
        span = default;
        if (s_layersOf is { } layersOf) { span = layersOf(renderer, liveBoxed); return true; }
        if (s_rendererLayers?.GetValue(renderer) is not ActiveLayer[] layers) return false;
        int start = (int)s_liveLayerStart!.GetValue(liveBoxed)!;
        int count = (int)s_liveLayerCount!.GetValue(liveBoxed)!;
        if (start < 0 || count < 0 || start + count > layers.Length) return false;
        span = layers.AsSpan(start, count);
        return true;
    }

    /// <summary>
    /// Runs on whatever thread Meitou's Parallel.For gives it, once per drawn character, many at the same time. It touches NO physics:
    /// it asks the driver whether the character has a rig (lock free), hands the animated pose over, and copies the pose the host thread
    /// published after its last step. Every change to the world happens in <see cref="FrameStep"/>, once a frame, on the host thread.
    /// </summary>
    static void ReposePrefix(object __instance, object[] __args)
    {
        var driver = s_driver;
        if (driver is null || s_settings is null || !s_settings.Enabled)
            return;
        if (__args is null || __args.Length < 1 || __args[0] is null)
            return;

        try
        {
            object liveBoxed = __args[0];
            // Meitou's draw key (CharacterFeed.DrawKey: ((Slot << 32 | Generation) + 1) | world epoch << 56) minus the epoch byte.
            long rigKey = KeyOf(liveBoxed) & HitBridge.KeyMask;
            if (!driver.IsActive(rigKey))
            {
                // 0.10.0+: procedural TurnHipDriver + FootIkDriver for conscious standing/walking characters with no active physics rig.
                bool hasTurn = TurnHipDriver.IsActive(rigKey);
                bool hasFoot = FootIkDriver.IsActive(rigKey);
                bool hasSmoke = IdleLeanSmokeDriver.IsActive(rigKey);
                bool hasWall = !hasSmoke && WallBraceDriver.IsActive(rigKey);
                bool hasAnimal = AnimalSlopeDriver.IsActive(rigKey);
                if (!hasTurn && !hasFoot && !hasWall && !hasSmoke && !hasAnimal)
                    return;
                if (s_liveBones!.GetValue(liveBoxed) is not null) return;   // yield to Meitou ragdoll or carbine ADS pose
                var tAsset = s_liveAsset?.GetValue(liveBoxed);
                if (tAsset is null || s_assetRig?.GetValue(tAsset) is not SkeletonRig tRig) return;
                if (!TryLayers(__instance, liveBoxed, out var layerSpan)) return;
                float tPitch = s_liveHeadPitch is not null ? (float)s_liveHeadPitch.GetValue(liveBoxed)! : 0f;
                var tShape = s_assetShape?.GetValue(tAsset) as BodyShapeData;
                var tPose = s_poseBuffers.GetOrAdd(rigKey, static _ => new BonePose(0));
                if (tPose.Set.Length != tRig.BoneCount) { tPose = new BonePose(tRig.BoneCount); s_poseBuffers[rigKey] = tPose; }
                bool wrote = false;
                if (hasAnimal)
                {
                    wrote = AnimalSlopeDriver.TryApplyPose(rigKey, tRig, tShape, layerSpan, tPitch, tPose);
                }
                else
                {
                    if (hasTurn)
                        wrote = TurnHipDriver.TryApplyPose(rigKey, tRig, tShape, layerSpan, tPitch, tPose);
                    if (hasFoot)
                        wrote |= FootIkDriver.TryApplyPose(rigKey, tRig, tShape, layerSpan, tPitch, tPose, composeOnExisting: wrote);
                    if (hasWall)
                        wrote |= WallBraceDriver.TryApplyPose(rigKey, tRig, tShape, layerSpan, tPitch, tPose, composeOnExisting: wrote);
                    if (hasSmoke)
                        wrote |= IdleLeanSmokeDriver.TryApplyPose(rigKey, tRig, tShape, layerSpan, tPitch, tPose, composeOnExisting: wrote);
                }
                if (wrote)
                    s_turnPoseReady[rigKey] = tPose;
                return;
            }

            // Do not fight Meitou's own whole-body ragdoll when it is already active.
            if (s_liveBones!.GetValue(liveBoxed) is not null)
            {
                Interlocked.Increment(ref s_meitouRagdollSkips);
                driver.NoteHandedToMeitou(rigKey);
                driver.NoteRender(rigKey, ActiveRagdollDriver.SeenReposed | ActiveRagdollDriver.SeenRagdoll);
                return;
            }

            var asset = s_liveAsset?.GetValue(liveBoxed);
            if (asset is null || s_assetRig?.GetValue(asset) is not SkeletonRig skelRig)
                return;

            var worldMat = (Matrix4x4)s_liveWorld!.GetValue(liveBoxed)!;
            Matrix4x4.Decompose(worldMat, out _, out var rootRot, out var rootPos);
            var boneMap = GetBoneMap(skelRig);

            // Sample the live animated model-space pose via PoseScratch.PoseDerived so the servos track the character's real animation.
            bool submitted = false;
            if (TryLayers(__instance, liveBoxed, out var layers))
            {
                float headPitch = s_liveHeadPitch is not null ? (float)s_liveHeadPitch.GetValue(liveBoxed)! : 0f;
                var shape = s_assetShape?.GetValue(asset) as BodyShapeData;

                var scratch = skelRig.Rent();
                try
                {
                    scratch.PoseDerived(shape, layers, overrides: null, pitch: (headPitch * 0.4f, headPitch * 0.6f));
                    FootHoldDriver.StashAnimated(rigKey, scratch.DerivedPosition, scratch.DerivedRotation, skelRig.BoneCount, headPitch);
                    var (restRot, restPos) = RestOf(skelRig);
                    driver.SubmitMasterPose(rigKey, boneMap, skelRig.Parent, restRot, restPos, skelRig.BoneCount, rootPos, rootRot,
                        scratch.DerivedRotation, scratch.DerivedPosition);
                    submitted = true;
                }
                finally
                {
                    skelRig.Return(scratch);
                }
            }
            driver.NoteRender(rigKey, ActiveRagdollDriver.SeenReposed | (submitted ? ActiveRagdollDriver.SeenSubmitted : ActiveRagdollDriver.SeenNoLayers));
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref s_exceptions) <= 5)
                s_log?.Invoke($"ActiveRagdoll ReposePrefix exception #{s_exceptions}: {ex.Message}");
        }
    }

    // Lifecycle state (host thread only).
    static int s_worldNumber = int.MinValue;
    static bool s_lastNativeIk;
    static readonly Dictionary<long, double> s_bowlCooldown = [];
    static long s_bystanderBowls, s_sprintBumps;
    const double BowlCooldownSeconds = 0.85, SprintBumpCooldownSeconds = 1.10;
    const float SprintBumpMinSpeed = 36f; // 3.6 m/s (running/sprinting, not walking)

    static void CheckSprintBumps(ActiveRagdollWorld world, ModFrame frame, float dt, double now)
    {
        if (s_hits is null || dt < 0.002f) return;
        var chars = frame.Snapshot?.Characters;
        if (chars is null || chars.Count < 2) return;

        float maxDistSq = 450f * 450f;
        Vector3 cam = world.CameraPosition;
        // Build fast list of nearby standing humanoids and their frame velocities.
        s_bumpRunners.Clear();
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c.Animal || c.Down || c.Body is not { Unconscious: false, Dead: false } || c.Ragdoll is not null) continue;
            if (Vector3.DistanceSquared(c.Position, cam) > maxDistSq) continue;
            long key = HitBridge.DrawKeyOf(c.Id);
            s_bumpRunners.Add((key, c.Id, c.Position, CharacterMotion.Of(key).Velocity));
        }

        for (int i = 0; i < s_bumpRunners.Count; i++)
        {
            var r = s_bumpRunners[i];
            float hSpeedSq = r.Vel.X * r.Vel.X + r.Vel.Z * r.Vel.Z;
            if (hSpeedSq < SprintBumpMinSpeed * SprintBumpMinSpeed) continue;
            float hSpeed = MathF.Sqrt(hSpeedSq);

            for (int j = 0; j < s_bumpRunners.Count; j++)
            {
                if (i == j) continue;
                var b = s_bumpRunners[j];
                if (s_bowlCooldown.TryGetValue(b.Key, out double until) && now < until) continue;
                float dx = b.Pos.X - r.Pos.X, dz = b.Pos.Z - r.Pos.Z;
                float distSq = dx * dx + dz * dz;
                if (distSq > 4.8f * 4.8f || distSq < 1e-4f) continue;
                if (MathF.Abs(b.Pos.Y - r.Pos.Y) > 10f) continue;
                float dist = MathF.Sqrt(distSq);
                float approach = (r.Vel.X * dx + r.Vel.Z * dz) / (hSpeed * dist);
                if (approach < 0.45f) continue;

                // Bystander isn't running fast in the exact same direction (avoid bumping squadmates jogging side-by-side).
                float relVx = r.Vel.X - b.Vel.X, relVz = r.Vel.Z - b.Vel.Z;
                float relSpeed = MathF.Sqrt(relVx * relVx + relVz * relVz);
                if (relSpeed < 22f) continue;

                s_bowlCooldown[b.Key] = now + SprintBumpCooldownSeconds;
                Vector3 dir = Vector3.Normalize(new Vector3(relVx, 0f, relVz));
                float dmg = Math.Clamp(relSpeed * 0.55f, 20f, 34f);
                s_hits.EnqueueBowlingImpact(b.Id, "Bip01 Spine2", dir, dmg, b.Pos);
                s_sprintBumps++;
            }
        }
    }

    static readonly List<(long Key, CharacterId Id, Vector3 Pos, Vector3 Vel)> s_bumpRunners = [];

    static void CheckBystanderBowling(ActiveRagdollWorld world, ModFrame frame, double now)
    {
        if (s_hits is null || world.ActiveCount == 0) return;
        var chars = frame.Snapshot?.Characters;
        if (chars is null || chars.Count < 2) return;

        foreach (var rig in world.Rigs)
        {
            if (rig.Mode is not (ActiveRagdollMode.BalanceLoss or ActiveRagdollMode.GuidedCollapse)) continue;
            if (!rig.TryGetMomentum(out Vector3 com, out Vector3 vel)) continue;
            float hSpeedSq = vel.X * vel.X + vel.Z * vel.Z;
            if (hSpeedSq < BystanderBowling.MinHorizontalSpeed * BystanderBowling.MinHorizontalSpeed) continue;

            bool bowledAny = false;
            for (int i = 0; i < chars.Count; i++)
            {
                var c = chars[i];
                if (c.Body is null || c.Down) continue;
                long bKey = HitBridge.DrawKeyOf(c.Id);
                if (bKey == rig.CharacterKey || Claims.IsClaimed(bKey)) continue;
                if (s_bowlCooldown.TryGetValue(bKey, out double until) && now < until) continue;
                if (!BystanderBowling.CheckImpact(com, vel, c.Position, out Vector3 travelDir, out float dmg)) continue;

                s_bowlCooldown[bKey] = now + BowlCooldownSeconds;
                s_hits.EnqueueBowlingImpact(c.Id, "Bip01 Spine2", travelDir, dmg, c.Position);
                s_bystanderBowls++;
                bowledAny = true;
            }
            if (bowledAny)
                rig.DampLinearVelocity(0.55f);
        }

        if (s_bowlCooldown.Count > 64)
        {
            s_keyScratch.Clear();
            foreach (var (k, until) in s_bowlCooldown) if (now >= until) s_keyScratch.Add(k);
            foreach (var k in s_keyScratch) s_bowlCooldown.Remove(k);
        }
    }

    static readonly Dictionary<long, CharacterId> s_ids = [];
    static readonly Dictionary<long, int> s_missing = [], s_handedFrames = [];
    static readonly List<long> s_keyScratch = [];
    static readonly ActiveRagdollTuning s_tuning = new();
    /// <summary>0.14.0: bodies other mods hold (ActiveRagdollApi.Claim).</summary>
    public static ClaimTable Claims { get; } = new();
    /// <summary>0.15.0: hits on those bodies, for the mods that hold them, and falls they handed over.</summary>
    public static HitInbox Inbox { get; } = new();
    public static FallTable Falls { get; } = new();
    static long s_claimedHits, s_fallsNotShown;
    static long s_poseWaits, s_poseDropped, s_builtRigs, s_kos, s_collapseExits, s_handoffs, s_despawns, s_worldClears, s_uncoveredRetries, s_uncoveredDropped, s_frames, s_timeouts;
    static long s_lastKos, s_lastExits, s_lastHandoffs, s_lastDespawns;
    const int DespawnAfterFrames = 30, HandoffAfterFrames = 12, MaxUncoveredAttempts = 20;
    /// <summary>0.8.3: a hit waits for its character's pose at least this long as well as 20 frames (at a high frame rate 20 frames were a
    /// sliver of a second), and never longer than <see cref="MaxWaitSeconds"/>: a reaction later than that no longer reads as the hit's.</summary>
    const double MinWaitSeconds = 0.35, MaxWaitSeconds = 0.6;
    /// <summary>0.9.0: a landing waits for its rig at most this long (a knee dip shown later than a quarter second reads as a second bounce).</summary>
    const double LandingMaxWaitSeconds = 0.25;
    static long s_landingsIn, s_landingsShown, s_landingsLate, s_landLogs;
    static long s_dropLogs, s_dropNotDrawn, s_dropOffScreen, s_dropHeld, s_dropRagdoll, s_dropNoLayers, s_dropOther, s_projectileHits, s_projectileReactions;
    const float CollapseTimeoutSeconds = 6f;

    /// <summary>
    /// The one place the physics world changes (Meitou's per-frame hook, host thread, before the frame is drawn): lifecycle (world change,
    /// despawn, knock-out, hand-over to Meitou's ragdoll, getting up), hits become rigs and impulses, the master poses the render threads
    /// left are applied, Bepu steps once on GAME time (paused: not at all; slow motion and speed scale it), the poses are published.
    /// See <see cref="ActiveRagdollDriver"/>.
    /// </summary>
    public static void FrameStep(ModFrame frame)
    {
        var driver = s_driver;
        if (driver is null || s_hits is null || s_settings is null) return;
        s_frames++;
        double now = s_clock.Elapsed.TotalSeconds;

        try
        {
            // A new world (load, new game): every slot and generation may mean someone else now.
            int worldNo = frame.WorldNumber;
            if (worldNo != s_worldNumber)
            {
                if (s_worldNumber != int.MinValue && (driver.World.ActiveCount > 0 || s_hits.Pending > 0))
                {
                    s_worldClears++;
                    s_log?.Invoke($"ActiveRagdoll: new world, cleared {driver.World.ActiveCount} rigs and {s_hits.Pending} pending hits");
                }
                s_worldNumber = worldNo;
                s_hits.Clear();
                HeldHits.Clear();
                ClearAll(driver);
            }

            if (!s_settings.Enabled)
            {
                if (driver.World.ActiveCount > 0) ClearAll(driver);   // mod switched off: nothing of it stays in the world
                Inbox.Clear(); Falls.Clear(); FlailDriver.Clear();
                s_hits.Clear();
                return;
            }

            driver.DebugEnabled = s_settings.DebugView;
            if (NoRenderer(frame))
            {
                // A process that draws nothing (a dedicated server, a --no-gpu run): no pose ever comes and no reaction can show, so it takes no
                // hits (0.9.1: the test server's dedicated server queued 690 hits and dropped them all waiting for a pose).
                s_hits.Clear(); FlailDriver.Clear();
                if (driver.World.ActiveCount > 0) ClearAll(driver);
                return;
            }
            BindHostEnvironment(frame, driver.World);
            if (frame.Paused) return;                       // game time stands still: so do the rigs

            float real = (float)Math.Clamp(frame.Seconds, 0.0, 0.1);
            float dt = real * (float)Math.Clamp(frame.Speed, 0.0, 5.0);
            if (!float.IsFinite(dt)) return;
            FlailDriver.Step(dt, driver.IsActive);
            if (dt < 0.002f && s_hits.Pending == 0) return;
            Claims.Advance(MathF.Min(real, dt));   // paused: stands still; slow motion: the holder's ticks come slower, so does this

            s_settings.FillTuning(s_tuning);
            s_tuning.GameFalls = Staggers.Deciding;
            var eye = frame.CameraEye;
            driver.World.CameraPosition = float.IsFinite(eye.X + eye.Y + eye.Z) ? eye : Vector3.Zero;

            SwingWatch.Camera = driver.World.CameraPosition;
            SwingWatch.Wanted = s_settings.Flinch || s_settings.SelfProtection;
            CharacterMotion.Update(frame, driver.World.CameraPosition);
            driver.RunFrame(dt, world =>
            {
                world.MaxActiveRigs = Math.Clamp((int)s_settings.MaxActiveRigs, 1, 32);
                foreach (var rig in world.Rigs)
                    if (!ReferenceEquals(rig.Tuning, s_tuning)) rig.Tuning = s_tuning;
                DropClaimed(world);
                StartFalls(world, frame.Snapshot.Characters);
                Lifecycle(world, frame);
                foreach (var rig in world.Rigs)
                    if (rig.GameHeld && !Staggers.Holding(rig.CharacterKey)) rig.ReleaseHold();
                var busy = SwingWatch.Busy; var reacting = SwingWatch.Reacting;
                foreach (var rig in world.Rigs)
                {
                    float speed = CharacterMotion.Of(rig.CharacterKey).GroundSpeed;
                    bool swings = busy.Contains(rig.CharacterKey), moves = speed > MovingSpeed;
                    rig.SetOwnMove(swings || moves, !swings ? $"moving at {speed / 10f:0.0} m/s" : reacting.Contains(rig.CharacterKey) ? "a block, dodge or stagger" : "its own swing");
                }
                CheckBystanderBowling(world, frame, now);
                CheckSprintBumps(world, frame, dt, now);
                DrainHits(world, frame);
                AnticipateBlows(world, frame);
                EndFalls(world);
            });
            bool nativeIk = PoseModifierBridge.IsNativeFullBodyIkEnabled;
            if (nativeIk != s_lastNativeIk)
            {
                s_lastNativeIk = nativeIk;
                s_log?.Invoke(nativeIk
                    ? "ActiveRagdoll: Meitou native Full-body IK (CharacterIk) is ON — TurnHipDriver, FootIkDriver and AnimalSlopeDriver stand down (its IK lets go of a body whose trunk a mod poses)"
                    : "ActiveRagdoll: Meitou native Full-body IK is off — TurnHipDriver, FootIkDriver and AnimalSlopeDriver active per mod settings");
            }
            // The hip pivot poses the pelvis and spine, and Meitou's IK lets go of a body whose trunk a mod poses (CharacterIk.IsTrunkRagdolled:
            // its weight fades to 0 and its state resets). With the legs left to that IK nobody placed the feet, on and off with every turn of a
            // running character (2026-12-22). So the pivot stands down while Meitou's IK is on, as the foot placement does.
            TurnHipDriver.UpdateFrame(frame, dt, driver.World.CameraPosition, s_settings.TurnHipPivot && !nativeIk);
            FootIkDriver.UpdateFrame(frame, dt, driver.World, driver.World.CameraPosition, s_settings.FootPlacementIk && !nativeIk);
            WallBraceDriver.UpdateFrame(frame, dt, driver.World, driver.World.CameraPosition, s_settings.WallBraceIk);
            IdleLeanSmokeDriver.UpdateFrame(frame, dt, driver.World, driver.World.CameraPosition, s_settings.IdleLeanSmoke);
            AnimalSlopeDriver.UpdateFrame(frame, dt, driver.World, driver.World.CameraPosition, s_settings.AnimalTerrainAlignment && !nativeIk);

            if ((s_frames & 127) == 0) PruneBuffers(driver);
            if (now - s_lastReportSec >= 5.0) { s_lastReportSec = now; Report(); }
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref s_exceptions) <= 5)
                s_log?.Invoke($"ActiveRagdoll FrameStep exception #{s_exceptions}: {ex.Message}");
        }
    }

    // ---- 0.9.1 multiplayer pass ---------------------------------------------------------------------------------------------------------
    // In a joined game (every player, the host's own game too) this process has no World: EnvironmentBridgeSystem never ticks, so the rigs
    // stood on the flat fallback ground (env=fallback, seen live on the test server). The game itself gives its replica ragdolls the ground and
    // buildings in GameHost.RagdollGeometry (an IRagdollEnvironment, built by the game boot for every session; single player passes the same
    // object to its world). The frame step binds it whenever the world's own system has not bound one, and follows it when a new world replaces it.
    static FieldInfo? s_frameHost, s_hostGeometry, s_hostSessionField;
    static PropertyInfo? s_hostSessionProp;
    static bool s_hostResolved;
    static IRagdollEnvironment? s_lastHostGeometry;
    static int s_joinedState = -1;   // -1 unknown, 0 own world, 1 joined
    static long s_hostEnvBinds;

    static FieldInfo? s_hostGpu;
    static int s_noRenderer = -1;   // -1 unknown, 0 draws, 1 draws nothing

    /// <summary>
    /// Whether this process draws nothing (GameHost.Gpu null: a dedicated server, a --no-gpu run). Meitou runs the frame hooks there too, and the
    /// hit feed fills: Active Ragdoll stands down, said once in the log. Unknown (the member not found) counts as drawing, the old behaviour.
    /// </summary>
    static bool NoRenderer(ModFrame frame)
    {
        ResolveHost();
        if (s_hostGpu is null || s_frameHost?.GetValue(frame) is not { } host) return false;
        int none = s_hostGpu.GetValue(host) is null ? 1 : 0;
        if (none != s_noRenderer)
        {
            s_noRenderer = none;
            s_log?.Invoke(none == 1
                ? "ActiveRagdoll: no renderer in this process (a dedicated server or a --no-gpu run): nothing can show here, so hits are not taken; each player's game runs its own reactions"
                : "ActiveRagdoll: renderer present: reactions on");
        }
        return none == 1;
    }

    static void ResolveHost()
    {
        if (s_hostResolved) return;
        s_hostResolved = true;
        s_frameHost = AccessTools.Field(typeof(ModFrame), "_host");
        var hostType = s_frameHost?.FieldType;
        s_hostGpu = hostType is null ? null : AccessTools.Field(hostType, "Gpu");
        s_hostGeometry = hostType is null ? null : AccessTools.Field(hostType, "RagdollGeometry");
        if (s_hostGeometry is not null && !typeof(IRagdollEnvironment).IsAssignableFrom(s_hostGeometry.FieldType)) s_hostGeometry = null;
        s_hostSessionField = hostType is null ? null : AccessTools.Field(hostType, "Session");
        s_hostSessionProp = hostType is null || s_hostSessionField is not null ? null : AccessTools.Property(hostType, "Session");
        if (s_hostGeometry is null)
            s_log?.Invoke("ActiveRagdoll: multiplayer: GameHost.RagdollGeometry not found on this Meitou: in a joined game the rigs stand on a flat ground");
    }

    /// <summary>Whether the game's own ragdoll geometry binds (ModFrame._host, GameHost.RagdollGeometry as an IRagdollEnvironment, GameHost.Session).</summary>
    public static bool HostEnvironmentBinds { get { ResolveHost(); return s_frameHost is not null && s_hostGeometry is not null && s_hostGpu is not null && (s_hostSessionField ?? (MemberInfo?)s_hostSessionProp) is not null; } }

    static void BindHostEnvironment(ModFrame frame, ActiveRagdollWorld world)
    {
        ResolveHost();
        if (s_frameHost?.GetValue(frame) is not { } host) return;

        // Joined or not (the same test as the phase-0 guards: the session is not a WorldSession), said once per change.
        object? session = s_hostSessionField is not null ? s_hostSessionField.GetValue(host) : s_hostSessionProp?.GetValue(host);
        int joined = session is null ? -1 : session.GetType().Name == "WorldSession" ? 0 : 1;
        if (joined >= 0 && joined != s_joinedState)
        {
            s_joinedState = joined;
            s_log?.Invoke(joined == 1
                ? "ActiveRagdoll: multiplayer: joined game: hit reactions run on this machine from the server's hits, on the game's own ground and buildings; each player sees them on their own screen"
                : "ActiveRagdoll: multiplayer: own world (single player): environment from the world's combat system");
        }

        if (s_hostGeometry is null) return;
        var geometry = s_hostGeometry.GetValue(host) as IRagdollEnvironment;
        if (ReferenceEquals(geometry, s_lastHostGeometry)) return;
        var current = world.Environment;
        if (current is null || ReferenceEquals(current, s_lastHostGeometry))
        {
            world.Environment = geometry;
            if (geometry is not null && ++s_hostEnvBinds <= 5)
                s_log?.Invoke("ActiveRagdoll: environment: the game's own ragdoll ground and buildings (GameHost.RagdollGeometry)" + (joined == 1 ? " in a joined game" : ""));
        }
        s_lastHostGeometry = geometry;
    }

    /// <summary>
    /// `ragdoll status` (0.9.1): what this machine's Active Ragdoll is doing, in a few lines. Read on the host thread while a tick may be in flight:
    /// it only reads counters (a count may be a frame old).
    /// </summary>
    public static string StatusText()
    {
        var driver = s_driver;
        var settings = s_settings;
        if (driver is null || settings is null) return "not started (the mod did not initialise)";
        var world = driver.World;
        string env = EnvWord(world) switch
        {
            "game" => "the world's own ground and buildings",
            "host-geometry" => "the game's ragdoll ground and buildings (joined game)",
            "fallback" => world.ActiveCount > 0 ? "a flat stand-in ground (no game ground bound)" : "none yet (bound with the first rig)",
            _ => "another environment",
        };
        if (s_noRenderer == 1) return $"{(settings.Enabled ? "on" : "off")}, no renderer in this process (a dedicated server or a --no-gpu run): stands down, takes no hits";
        string where = s_joinedState == 1 ? "joined game (reactions from the server's hits, on this screen only)"
                     : s_joinedState == 0 ? "own world (single player)" : "not in a game yet";
        return $"{(settings.Enabled ? "on" : "off")}, {where}\n" +
               $"ground: {env}\n" +
               $"rigs: {world.ActiveCount} of {world.MaxActiveRigs}; built {s_builtRigs}\n" +
               $"hits: {s_hitCount} (projectile {s_projectileHits}), reactions {s_reactions} (projectile {s_projectileReactions}); " +
               $"dropped waiting for a pose {s_poseDropped}, queue full {s_hits?.Overflow ?? 0}\n" +
               $"landings: {s_landingsIn} in, {s_landingsShown} shown; knock-outs {s_kos}, handed to Meitou's ragdoll {s_handoffs}, started in the pose on screen {KnockoutPose.Counters.Kept} (failed {KnockoutPose.Counters.Errors})\n" +
               $"re-pose: IPoseModifier, forced {Interlocked.Read(ref s_forcedReposes)}; exceptions {Interlocked.Read(ref s_exceptions)}\n" +
               $"flail and wobble: {(FlailDriver.Available ? "on" : "not on this Meitou")}, now/flails/wobbles/poses {FlailDriver.Counts}";
    }

    /// <summary>The log's env= word: the world's own combat environment, the game's ragdoll geometry, or the flat fallback.</summary>
    static string EnvWord(ActiveRagdollWorld world) =>
        world.Environment is not { } env ? "fallback"
        : ReferenceEquals(env, EnvironmentBridgeSystem.Bound) ? "game"
        : ReferenceEquals(env, s_lastHostGeometry) ? "host-geometry" : "other";

    static void ClearAll(ActiveRagdollDriver driver)
    {
        driver.ClearRigs();
        CharacterMotion.Clear();
        SwingWatch.Clear();
        TurnHipDriver.Clear();
        FootIkDriver.Clear();
        WallBraceDriver.Clear();
        IdleLeanSmokeDriver.Clear();
        AnimalSlopeDriver.Clear();
        Claims.Clear(); Inbox.Clear(); Falls.Clear(); DrawnPose.Clear(); FlailDriver.Clear();
        s_ids.Clear(); s_missing.Clear(); s_handedFrames.Clear();
        foreach (var k in s_poseBuffers.Keys) s_poseBuffers.TryRemove(k, out _);
        s_turnPoseReady.Clear();
        FootHoldDriver.Clear();
    }

    static void PruneBuffers(ActiveRagdollDriver driver)
    {
        FootHoldDriver.Prune();
        DrawnPose.Prune(k => Claims.IsClaimed(k) || driver.IsActive(k));
        foreach (var k in s_poseBuffers.Keys)
            if (!driver.IsActive(k) && !TurnHipDriver.IsActive(k) && !FootIkDriver.IsActive(k) && !WallBraceDriver.IsActive(k) && !IdleLeanSmokeDriver.IsActive(k) && !AnimalSlopeDriver.IsActive(k)) s_poseBuffers.TryRemove(k, out _);
    }

    /// <summary>What the snapshot says about one character that has a rig.</summary>
    public readonly record struct LifeState(CharacterId Id, bool Down, bool Handed);

    static long s_suitRigs;
    /// <summary>The body's build (race, sex, height) and, with the setting on, the power suit on it (0.20.0).</summary>
    static HumanoidRaceProfile ProfileOf(CharacterSnapshot c)
    {
        var body = HumanoidRaceProfile.From(c.Appearance?.Race?.Name, c.Appearance?.Female ?? false, c.Scale);
        if (s_settings is not { PowerArmour: true }) return body;
        if (PowerSuits.Look() is { } said) s_log?.Invoke("ActiveRagdoll: " + said);
        float share = PowerSuits.ShareOf(c.Appearance);
        if (share <= 0f) return body;
        if (s_suitRigs++ < 10) s_log?.Invoke($"ActiveRagdoll: {c.Name} wears {share * 100f:0}% of a power suit: heavier body, slower steps");
        return body.InSuit(share);
    }

    static WeaponStanceKind WeaponStanceOf(global::Meitou.Simulation.CharacterSnapshot c) =>
        c.RangedDrawn ? WeaponStanceKind.Ranged
        : (c.BackDrawn && c.WeaponDrawn) ? WeaponStanceKind.TwoHanded
        : c.WeaponDrawn ? WeaponStanceKind.OneHanded
        : WeaponStanceKind.Unarmed;

    static void Lifecycle(ActiveRagdollWorld world, ModFrame frame)
    {
        if (world.ActiveCount == 0) { s_ids.Clear(); s_missing.Clear(); s_handedFrames.Clear(); return; }
        s_lifeScratch.Clear();
        foreach (var c in frame.Snapshot.Characters)
        {
            long key = HitBridge.DrawKeyOf(c.Id);
            if (!s_ids.TryGetValue(key, out var id) || id != c.Id) continue;
            if (world.TryGetRig(key, out var activeRig))
                activeRig.SetWeaponStance(WeaponStanceOf(c));
            s_lifeScratch.Add(new LifeState(c.Id, c.Down || c.Body is { Unconscious: true } || c.Body is { Dead: true }, c.Ragdoll is not null));
        }
        Lifecycle(world, s_lifeScratch);
    }

    static readonly List<LifeState> s_lifeScratch = [];

    /// <summary>
    /// The lifecycle rules, on what the snapshot says: a rig whose character is not there for 30 frames is dropped (despawn, unload); one whose
    /// character is down gets the guided collapse (the real knock-out); one Meitou's own ragdoll holds is dropped after 12 frames (hand-over); a
    /// collapse whose character is up again is left; a collapse nobody took over is dropped after 6 s.
    /// </summary>
    public static void Lifecycle(ActiveRagdollWorld world, IEnumerable<LifeState> states)
    {
        var seen = s_seenScratch;
        seen.Clear();
        foreach (var st in states) seen[HitBridge.DrawKeyOf(st.Id)] = (st.Down, st.Handed);

        s_keyScratch.Clear();
        foreach (var rig in world.Rigs) s_keyScratch.Add(rig.CharacterKey);
        foreach (var key in s_keyScratch)
        {
            if (!world.TryGetRig(key, out var rig)) continue;
            if (!seen.TryGetValue(key, out var st))
            {
                // Not in the snapshot: despawned, unloaded, far away. Give it a moment (a snapshot can skip a character for a frame).
                int miss = s_missing.GetValueOrDefault(key) + 1;
                s_missing[key] = miss;
                if (miss >= DespawnAfterFrames) { Drop(world, key); s_despawns++; }
                continue;
            }
            s_missing.Remove(key);

            if (st.Handed)
            {
                // Meitou's own ragdoll holds the character and the prefix leaves it alone: after a short overlap the rig has nothing to do.
                int h = s_handedFrames.GetValueOrDefault(key) + 1;
                s_handedFrames[key] = h;
                if (h >= HandoffAfterFrames) { Drop(world, key); s_handoffs++; }
                continue;
            }
            s_handedFrames.Remove(key);

            if (st.Down && rig.Mode != ActiveRagdollMode.GuidedCollapse)
            {
                // The real knock-out (the snapshot says the character is down / unconscious / dead): the guided collapse bridges to Meitou's ragdoll.
                rig.TriggerGuidedCollapse(rig.LastHitDirection, Math.Clamp(rig.LastHitStrength * 80f, 20f, 100f));
                if (++s_kos <= 10) s_log?.Invoke($"ActiveRagdoll: character {ActiveRagdollRig.NameOf(key)} went down: guided collapse" + (s_kos == 10 ? " (further ones only counted)" : ""));
            }
            else if (!st.Down && rig.Mode == ActiveRagdollMode.GuidedCollapse)
            {
                rig.ExitCollapse();      // up again
                s_collapseExits++;
            }
            else if (rig.Mode == ActiveRagdollMode.GuidedCollapse && rig.TimeInState > CollapseTimeoutSeconds)
            {
                Drop(world, key);        // safety: a collapse nobody took over
                s_timeouts++;
            }
        }
    }

    /// <summary>Offline checks: the driver the frame step would run (null puts it back).</summary>
    public static void BindForTest(ActiveRagdollDriver? driver) => s_driver = driver;

    /// <summary>Offline checks: tell the lifecycle which character a rig key belongs to (the hit drain does this in the game).</summary>
    public static void TrackForTest(long key, CharacterId id) => s_ids[key] = id;

    /// <summary>Offline checks: the counters (downs, got-up, handed, despawned, timeouts).</summary>
    public static (long Downs, long GotUp, long Handed, long Despawned, long Timeouts) CountersForTest() => (s_kos, s_collapseExits, s_handoffs, s_despawns, s_timeouts);

    /// <summary>0.14.0: a rig on a body another mod claimed goes at once (physics step's thread).</summary>
    public static void DropClaimed(ActiveRagdollWorld world)
    {
        if (Claims.Count == 0 || world.ActiveCount == 0) return;
        s_keyScratch.Clear();
        foreach (var rig in world.Rigs) if (Claims.IsClaimed(rig.CharacterKey)) s_keyScratch.Add(rig.CharacterKey);
        foreach (var key in s_keyScratch) Drop(world, key);
    }

    /// <summary>0.15.0: a claim; while a body falls for the mod that held it, only that mod may (it ends the fall).</summary>
    public static bool ClaimBody(long key, string owner, float seconds)
    {
        if (Falls.Of(key) is { Owner: { } faller } && faller != owner) return false;
        if (!Claims.Claim(key, owner, seconds)) return false;
        Falls.End(key);
        return true;
    }

    public static void ReleaseBody(long key, string owner)
    {
        Claims.Release(key, owner);
        Falls.EndBy(key, owner);
    }

    /// <summary>0.15.0: a character lets go (<c>ActiveRagdollApi.Fall</c>). Any thread: only tables change here.</summary>
    public static bool AskFall(ActiveRagdollDriver driver, CharacterId id, Vector3 velocity)
    {
        if (!RigBuild.Finite(velocity) || velocity.LengthSquared() > 1e6f) return false;
        long key = HitBridge.DrawKeyOf(id);
        var mode = driver.ModeOf(key);
        string? owner = Claims.OwnerOf(key);
        if (mode == ActiveRagdollMode.GuidedCollapse || (Falls.Count >= FallTable.MaxFalls && Falls.Of(key) is null)) return false;
        if (owner is null && Falls.Of(key) is not null) return true;   // falling already
        Falls.Begin(key, id, owner, owner is null ? null : DrawnPose.Of(key, driver.Frame), velocity, Claims.Now);
        driver.Want(key);
        Claims.End(key);   // last: until here the renderer sees the claim, from here the held pose
        return true;
    }

    /// <summary>0.15.0: a hit on a claimed body goes to the mod that holds it. Any thread.</summary>
    internal static void GiveHit(string owner, CharacterId victim, long key, string bone, Vector3 travel, float damage, Vector3 victimPosition, bool projectile)
    {
        Interlocked.Increment(ref s_claimedHits);
        Vector3 dir = travel.LengthSquared() is > 1e-6f and < 1e12f ? Vector3.Normalize(travel) : Vector3.UnitZ;
        Vector3 at = victimPosition + new Vector3(0f, 10f, 0f);   // not drawn lately: about the chest
        if (s_driver is { } driver && DrawnPose.Of(key, driver.Frame) is { } drawn && GetBoneMap(drawn.Rig).TryGetValue(bone, out int h) && h < drawn.Pos.Length)
            at = Vector3.Transform(drawn.Pos[h], drawn.World);
        Inbox.Put(owner, new BodyHit(victim, dir, at, HitInbox.StrengthOf(damage), bone, projectile), Claims.Now);
    }

    /// <summary>
    /// 0.15.0: falls asked for become rigs: at once, from the pose that was drawn last when another mod held the body, else from the animated
    /// pose (a frame or two later, as a hit's rig). Physics step's thread.
    /// </summary>
    public static void StartFalls(ActiveRagdollWorld world, IReadOnlyList<CharacterSnapshot>? chars)
    {
        if (Falls.Count == 0 || s_driver is not { } driver) return;
        Falls.Prune(Claims.Now, k => world.TryGetRig(k, out var r) && r.Airborne);
        foreach (var (key, fall) in Falls.ToArray())
        {
            if (fall.Shown) continue;
            bool whole = false;
            if (!world.TryGetRig(key, out var rig))
            {
                if (fall.From is { } from)
                {
                    Matrix4x4.Decompose(from.World, out _, out var rot, out var pos);
                    var (restRot, restPos) = RestOf(from.Rig);
                    driver.SubmitMasterPose(key, GetBoneMap(from.Rig), from.Rig.Parent, restRot, restPos, from.Rig.BoneCount, pos, rot, from.Rot, from.Pos);
                    whole = true;
                }
                driver.Want(key);
                if (driver.TryBuild(key) is not { } build) continue;   // the next frame has its animated pose
                var stance = WeaponStanceKind.Unarmed;
                for (int i = 0; chars is not null && i < chars.Count; i++)
                {
                    var c = chars[i];
                    if (c.Id != fall.Id) continue;
                    build.RaceProfile = ProfileOf(c);
                    stance = WeaponStanceOf(c);
                    break;
                }
                rig = world.GetOrCreateRig(key, world.CameraPosition, build);
                if (rig is null) { s_capped++; s_fallsNotShown++; Falls.End(key, fall); continue; }
                rig.Tuning = s_tuning;
                rig.SetWeaponStance(stance);
                s_ids[key] = fall.Id;
                s_builtRigs++;
            }
            if (rig.StartFall(fall.Velocity, whole)) Falls.MarkShown(key, fall.Serial, Claims.Now);
            else { s_fallsNotShown++; Falls.End(key, fall); }
        }
    }

    /// <summary>0.15.0: a body still falling whose fall was ended without a landing that shows goes back to its animation.</summary>
    public static void EndFalls(ActiveRagdollWorld world)
    {
        foreach (var rig in world.Rigs)
            if (rig.Airborne && Falls.Of(rig.CharacterKey) is null) rig.EndFall("given back");
    }

    static readonly Dictionary<long, (bool Down, bool Handed)> s_seenScratch = [];

    static void Drop(ActiveRagdollWorld world, long key)
    {
        world.RemoveRig(key);
        s_ids.Remove(key); s_missing.Remove(key); s_handedFrames.Remove(key);
        s_poseBuffers.TryRemove(key, out _);
    }

    /// <summary>0.12.0: walking (units / s; 1.6 m/s; footwork and the push of a blow are 1.0-1.3, measured): a character on the move neither kneels nor stands still to cover its head.</summary>
    const float MovingSpeed = 16f;
    static long s_flinchRigs, s_flinchNoPose, s_flinchCapped;
    /// <summary>A rig is asked for this long before the blow, so it stands ready when the flinch starts.</summary>
    const float FlinchPrepareSeconds = ActiveRagdollRig.FlinchLeadSeconds + 0.12f;

    /// <summary>
    /// 0.11.0: the blows on their way (<see cref="SwingWatch"/>) become threats for the rigs of those they are aimed at. A flinch never takes a rig
    /// from a reaction: at the cap it is left out. A rig built for a flinch is there when the hit lands, so that hit waits for no pose.
    /// </summary>
    static void AnticipateBlows(ActiveRagdollWorld world, ModFrame frame)
    {
        if (s_settings is not { Flinch: true } || s_driver is not { } driver) return;
        var blows = SwingWatch.Blows;
        if (blows.Length == 0) return;
        long tick = frame.Snapshot.Tick;
        var chars = frame.Snapshot.Characters;
        foreach (var blow in blows)
        {
            float tti = SwingWatch.SecondsToImpact(blow, tick, frame.Alpha);
            if (tti > FlinchPrepareSeconds || tti < -0.1f) continue;
            CharacterSnapshot? victim = null;
            for (int i = 0; i < chars.Count; i++) if (chars[i].Id == blow.Victim) { victim = chars[i]; break; }
            if (victim is null || victim.Animal || victim.Down || victim.Ragdoll is not null) continue;

            long key = HitBridge.DrawKeyOf(blow.Victim);
            if (Claims.IsClaimed(key)) continue;
            if (!world.TryGetRig(key, out var rig))
            {
                if (tti <= 0.05f) continue;   // too late to show: the hit builds its own
                if (world.ActiveCount >= world.MaxActiveRigs) { s_flinchCapped++; continue; }
                if (world.Environment is null) world.EnsureFallbackGround(victim.Position.Y);
                driver.Want(key);
                if (driver.TryBuild(key) is not { } build) { s_flinchNoPose++; continue; }
                if (!world.PrepareAt(victim.Position)) continue;
                build.RaceProfile = ProfileOf(victim);
                rig = world.GetOrCreateRig(key, world.CameraPosition, build);
                if (rig is null) continue;
                rig.Tuning = s_tuning;
                rig.HoldFor(FlinchPrepareSeconds);
                s_ids[key] = blow.Victim;
                s_builtRigs++; s_flinchRigs++;
            }
            rig.SetWeaponStance(WeaponStanceOf(victim));
            rig.SetThreat(blow.AttackerPosition - victim.Position, tti, blow.Low, blow.Seed);
        }
    }

    static void DrainHits(ActiveRagdollWorld world, ModFrame frame)
    {
        if (s_hits is null || s_settings is null || s_driver is null) return;
        var driver = s_driver;
        int n = s_hits.Pending;           // hits put back this frame wait for the next one
        double now = s_clock.Elapsed.TotalSeconds;
        var chars = frame.Snapshot.Characters;
        for (int i = 0; i < n && s_hits.TryDequeue(out var hit); i++)
        {
            if (!hit.Landing) s_hitCount++;
            if (Claims.OwnerOf(hit.CharacterKey) is { } holder)
            {
                // Claimed between the blow and this frame: the holder's to show (a shove of our own is nobody's hit).
                if (hit.FromGame) GiveHit(holder, hit.Victim, hit.CharacterKey, hit.BoneName, hit.Travel, hit.TotalDamage, hit.VictimPosition, hit.Projectile);
                continue;
            }
            if (hit.Attempts == 0 && hit.Projectile) s_projectileHits++;
            if (hit.WaitStart <= 0) hit = hit with { WaitStart = now };
            double waited = now - hit.WaitStart;
            bool mayWait = hit.Landing
                ? waited < LandingMaxWaitSeconds
                : waited < MaxWaitSeconds && (hit.Attempts < MaxUncoveredAttempts || waited < MinWaitSeconds);
            if (hit.Landing && hit.Attempts == 0) s_landingsIn++;
            if (s_firstHitLogged++ == 0)
                s_log?.Invoke($"ActiveRagdoll: first hit received (character {ActiveRagdollRig.NameOf(hit.CharacterKey)}, bone '{hit.BoneName}', damage {hit.TotalDamage:0.0})");

            if (!world.TryGetRig(hit.CharacterKey, out var rig))
            {
                if (world.Environment is null)
                    world.EnsureFallbackGround(hit.VictimPosition.Y);
                // The rig is built from the character's animated pose: ask the render threads for it, build when it comes (next frame).
                driver.Want(hit.CharacterKey);
                var build = driver.TryBuild(hit.CharacterKey);
                if (build is null)
                {
                    if (mayWait) { s_hits.Requeue(hit); s_poseWaits++; }
                    else if (hit.Landing) { s_landingsLate++; LogPoseDrop(driver, hit, waited); }
                    else { s_poseDropped++; LogPoseDrop(driver, hit, waited); }
                    continue;
                }
                // 0.19.1: the ground only after the pose. A pose comes for whoever is on screen; before, every blow of a far battle loaded ground too.
                if (!world.PrepareAt(hit.VictimPosition))
                {
                    // The terrain / building tiles under the victim are not in yet: try again in a few frames.
                    if (mayWait) { s_hits.Requeue(hit); s_uncoveredRetries++; }
                    else s_uncoveredDropped++;
                    continue;
                }
                // Attach per-race mass/bulk/balance scaling and initial weapon stance from the live CharacterSnapshot.
                WeaponStanceKind initialStance = WeaponStanceKind.Unarmed;
                for (int ci = 0; ci < chars.Count; ci++)
                {
                    var c = chars[ci];
                    if (c.Id != hit.Victim) continue;
                    build.RaceProfile = ProfileOf(c);
                    initialStance = WeaponStanceOf(c);
                    break;
                }
                rig = world.GetOrCreateRig(hit.CharacterKey, world.CameraPosition, build);
                if (rig is null) { s_capped++; continue; }
                rig.SetWeaponStance(initialStance);
                s_ids[hit.CharacterKey] = hit.Victim;
                s_builtRigs++;
            }
            rig.Tuning = s_tuning;
            if (hit.Landing)
            {
                var plan = hit.LandTier is { } chosen ? ChosenLanding.Plan(hit.LandVelocity, hit.LandScale, chosen)
                    : global::PZA.Motion.Meitou.LandingRules.Plan(hit.LandVelocity, hit.LandScale);
                bool shown = rig.Airborne && plan.Tier == global::PZA.Motion.Meitou.LandingTier.Knockdown ? rig.CrashFall()
                    : rig.Airborne && plan.Tier == global::PZA.Motion.Meitou.LandingTier.None ? rig.EndFall("landed softly") : rig.ApplyLanding(plan);
                if (shown) s_landingsShown++;
                if (++s_landLogs <= 40)
                    s_log?.Invoke($"ActiveRagdoll: landing of character slot {hit.Victim.Slot}: {plan.Tier} applied {hit.Attempts} frames / {waited:0.00} s after it was reported");
                continue;
            }
            s_reactions++;
            if (hit.Projectile) s_projectileReactions++;
            rig.ApplyHitImpulse(hit.BoneName, hit.Travel, hit.TotalDamage, s_settings.RecoverySeconds, hit.Projectile, hit.Held && s_settings.PowerArmour,
                hit.Stagger > 0f ? MathF.Max(0.1f, hit.Stagger - (float)waited) : hit.Stagger, hit.Knockdown);
        }
    }

    /// <summary>
    /// A hit dropped because its character's animated pose never came: what the renderer did with the character meanwhile (counted by reason, the
    /// first 12 in words). Before 0.8.3 every such hit was silent; in the 2026-12-12 test 8 of 10 hits went this way.
    /// </summary>
    static void LogPoseDrop(ActiveRagdollDriver driver, PendingHitImpulse hit, double waited)
    {
        int bits = driver.TakeRenderSeen(hit.CharacterKey);
        if (bits == 0) s_dropNotDrawn++;
        else if ((bits & ActiveRagdollDriver.SeenRagdoll) != 0) s_dropRagdoll++;
        else if ((bits & ActiveRagdollDriver.SeenFrozen) != 0) s_dropHeld++;
        else if ((bits & ActiveRagdollDriver.SeenNoLayers) != 0) s_dropNoLayers++;
        else if ((bits & (ActiveRagdollDriver.SeenReposed | ActiveRagdollDriver.SeenOffScreen)) == ActiveRagdollDriver.SeenOffScreen) s_dropOffScreen++;
        else s_dropOther++;
        if (++s_dropLogs <= 12)
            s_log?.Invoke($"ActiveRagdoll: {(hit.Landing ? "landing" : hit.Projectile ? "projectile hit" : "melee hit")} on character slot {hit.Victim.Slot} gen {hit.Victim.Generation} ('{hit.BoneName}', damage {hit.TotalDamage:0.0}) dropped: no animated pose after {hit.Attempts + 1} frames / {waited:0.00} s; the renderer: {ActiveRagdollDriver.RenderSeenText(bits)}"
                + (s_dropLogs == 12 ? " (further ones only counted)" : ""));
    }

    static string WeightsText(ActiveRagdollWorld world)
    {
        float m = 0, p = 0; int n = 0;
        foreach (var rig in world.Rigs) { var (a, b) = rig.AverageWeights(); m += a; p += b; n++; }
        return n == 0 ? "-" : $"{m / n:0.00}/{p / n:0.00}";
    }

    /// <summary>The 5-second summary line: totals, the change since the last line, rigs in use against the cap, the physics step's cost.</summary>
    static void Report()
    {
        var driver = s_driver;
        if (driver is null) return;
        var world = driver.World;
        long poseWrites = Interlocked.Read(ref s_poseWrites), skips = Interlocked.Read(ref s_meitouRagdollSkips);
        long steps = driver.Steps;
        double avg = steps > 0 ? driver.StepMsTotal / steps : 0;
        s_log?.Invoke($"ActiveRagdoll 5s: hits={s_hitCount} (+{s_hitCount - s_lastHits}) reactions={s_reactions} (+{s_reactions - s_lastReactions}) " +
            $"capped={s_capped} (+{s_capped - s_lastCapped}) " +
            $"poses written={poseWrites} (+{poseWrites - s_lastPoseWrites}) left to Meitou's ragdoll={skips} (+{skips - s_lastSkips}) " +
            $"active={world.ActiveCount}/{world.MaxActiveRigs} tiles={world.Tiles.Count} env={EnvWord(world)} joined={(s_joinedState == 1 ? "yes" : s_joinedState == 0 ? "no" : "?")} hit-queue-full={s_hits?.Overflow ?? 0} " +
            $"steps +{steps - s_lastSteps} step ms avg={avg:0.000} max={driver.TakeStepMsMax():0.000} {driver.TakeFrameWords()} skipped frames={driver.SkippedFrames} " +
            $"downs={s_kos} (+{s_kos - s_lastKos}) got-up={s_collapseExits} (+{s_collapseExits - s_lastExits}) handed-to-Meitou={s_handoffs} (+{s_handoffs - s_lastHandoffs}) despawned={s_despawns} (+{s_despawns - s_lastDespawns}) " +
            $"collapse-timeouts={s_timeouts} world-clears={s_worldClears} uncovered-retries={s_uncoveredRetries} dropped={s_uncoveredDropped} waited-for-pose={s_poseWaits} (dropped {s_poseDropped}) built={s_builtRigs} invalid-builds={world.InvalidBuilds} ids={s_ids.Count} " +
            $"landings(in/shown/late/busy, absorb/stumble/brace)={s_landingsIn}/{s_landingsShown}/{s_landingsLate}/{ActiveRagdollRig.LandingsBusy}, {ActiveRagdollRig.TotalLandings[0]}/{ActiveRagdollRig.TotalLandings[1]}/{ActiveRagdollRig.TotalLandings[2]} " +
            $"flinches={ActiveRagdollRig.TotalFlinches} (unseen {ActiveRagdollRig.TotalUnseenBlows}, rigs built {s_flinchRigs}, waited {s_flinchNoPose}, capped {s_flinchCapped}, coming now {SwingWatch.Blows.Length}, watch errors {SwingWatch.Exceptions}) get-up(knocked back/ridden)={ActiveRagdollRig.TotalGetUpInterrupts}/{ActiveRagdollRig.TotalGetUpHitsRidden} head-guards={ActiveRagdollRig.TotalHeadGuards} curls={ActiveRagdollRig.TotalCurls} kneels(one/two/cut/toppled/after the push/given up)={ActiveRagdollRig.TotalKneelsOne}/{ActiveRagdollRig.TotalKneelsTwo}/{ActiveRagdollRig.TotalKneelsCut}/{ActiveRagdollRig.TotalKneelsToppled}/{ActiveRagdollRig.TotalKneelsWaited}/{ActiveRagdollRig.TotalKneelsGivenUp} held-back={ActiveRagdollRig.TotalHeldBack} knocked-over={ActiveRagdollRig.TotalKnockedOver} (cut short {ActiveRagdollRig.TotalFallsCut}) rolls(down a slope/no room/walked back)={ActiveRagdollRig.TotalRolls}/{ActiveRagdollRig.TotalRollsNoRoom}/{ActiveRagdollRig.TotalWalkBacks} edges(teeters/steps cut/falls kept on)={ActiveRagdollRig.TotalTeeters}/{ActiveRagdollRig.TotalStepsAtLip}/{ActiveRagdollRig.TotalLedgeFalls} walls(falls/hung/pushed up)={ActiveRagdollRig.TotalWallFalls}/{ActiveRagdollRig.TotalWallHangs}/{ActiveRagdollRig.TotalWallGetUps} " +
            $"claimed(now/hits for their holders/taken/lost)={Claims.Count}/{Interlocked.Read(ref s_claimedHits)}/{Inbox.Given}/{Inbox.Lost} falls(now/started/given up/not shown)={Falls.Count}/{ActiveRagdollRig.TotalFalls}/{ActiveRagdollRig.TotalFallsGivenUp}/{s_fallsNotShown} projectile hits/reactions={s_projectileHits}/{s_projectileReactions} forced-reposes={Interlocked.Read(ref s_forcedReposes)} (IPoseModifier) pose-drops(not drawn/off screen/held/Meitou ragdoll/no layers/other)={s_dropNotDrawn}/{s_dropOffScreen}/{s_dropHeld}/{s_dropRagdoll}/{s_dropNoLayers}/{s_dropOther} " +
            $"pin-releases={ActiveRagdollRig.TotalPinReleases} balance(losses/recovered/stagger-frames)={ActiveRagdollRig.TotalBalanceLosses}/{ActiveRagdollRig.TotalFallRecoveries}/{ActiveRagdollRig.TotalStaggerFrames} steps(taken/frames)={ActiveRagdollRig.TotalSteps}/{ActiveRagdollRig.TotalStepFrames} brace(falls/hand-contacts)={ActiveRagdollRig.TotalBraces}/{ActiveRagdollRig.TotalBraceContacts} ground-adjusts={ActiveRagdollRig.TotalGroundAdjusts} no-ground={ActiveRagdollRig.NoGround} brace-no-direction={ActiveRagdollRig.BraceNoDirection} step-skips(support-high/cooldown/max3/no-legs/inside-feet/no-mass)={string.Join("/", ActiveRagdollRig.StepSkips)} fall-styles(crumple/topple/spin)={ActiveRagdollRig.TotalFallStyles[0]}/{ActiveRagdollRig.TotalFallStyles[1]}/{ActiveRagdollRig.TotalFallStyles[2]} weights(avg muscle/pin)={WeightsText(world)} substeps={world.SolverSubsteps} cost/rig={(world.ActiveCount > 0 ? avg / world.ActiveCount : 0):0.000} ms " +
            $"stood(game says/shown/staggered)={HeldHits.Held}/{ActiveRagdollRig.TotalHeldHits}/{HeldHits.Ran} errors {HeldHits.Errors} suits={PowerSuits.Count} rigs in suits={s_suitRigs} " +
            $"staggers(in the game/held now)={(Staggers.Known ? $"{Staggers.Count}/{Staggers.HeldNow}" : "not known here")} falls held by the game(shown/let go early/not held long enough)={ActiveRagdollRig.TotalGameFalls}/{ActiveRagdollRig.TotalGameFallsLetGo}/{ActiveRagdollRig.TotalNotHeld} real knockdowns(rule/in the game/ended early)={(Staggers.Deciding ? "on" : "off")}/{Staggers.Knockdowns}/{Staggers.Early} " +
            $"thread-guard refusals={world.GuardViolations} exceptions={s_exceptions} on={s_settings?.Enabled} debug={s_settings?.DebugView}");
        (s_lastKos, s_lastExits, s_lastHandoffs, s_lastDespawns) = (s_kos, s_collapseExits, s_handoffs, s_despawns);
        (s_lastHits, s_lastReactions, s_lastCapped, s_lastPoseWrites, s_lastSkips, s_lastSteps) =
            (s_hitCount, s_reactions, s_capped, poseWrites, skips, steps);
    }

    public static Dictionary<string, int> GetBoneMap(SkeletonRig rig) =>
        s_boneMaps.GetValue(rig, static r =>
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var bones = r.Skeleton.Bones;
            for (int i = 0; i < bones.Count; i++)
                map[bones[i].Name] = bones[i].Handle;
            return map;
        });
}
