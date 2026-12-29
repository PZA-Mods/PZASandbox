// PZA's Active Ragdoll for Meitou: a knock-out goes on from the pose on screen (0.17.0, 2026-12-27; found with a 13 m fall).
// Author: PZA. Licence: GPLv3 or later.
// Meitou builds the ragdoll of a knocked-out character from the character's animated pose. A body this mod (or a mod with a claim) was drawing
// is somewhere else by then: it jumped to a standing pose for the first picture. Here the ragdoll's bodies start where the drawn bones were.
// Only the start pose changes: speed, joints, damage and everything after are Meitou's own.
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Simulation;
using Meitou.Simulation.Ragdolls;

namespace PZA.ActiveRagdoll.Meitou;

public static class KnockoutPose
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    static MethodInfo? s_remask, s_animated;
    static FieldInfo? s_id, s_setup, s_definition;
    static PropertyInfo? s_inScene, s_rig;
    static Func<CharacterId, DrawnPose?>? s_drawn;
    static Func<bool>? s_enabled;
    static Action<string>? s_log;
    static long s_kept, s_errors;

    /// <summary>The pose for the ragdoll being built on this thread; null at all other times.</summary>
    [ThreadStatic] static DrawnPose? t_pose;

    /// <summary>Knock-outs that went on from the drawn pose, and failures (each of those started as Meitou starts it).</summary>
    public static (long Kept, long Errors) Counters => (Interlocked.Read(ref s_kept), Interlocked.Read(ref s_errors));

    /// <summary>Finds Meitou's own members; returns what is missing (nothing: it fits). Patches nothing.</summary>
    public static List<string> Probe()
    {
        var missing = new List<string>();
        var system = typeof(RagdollSystem);
        var ragdoll = system.GetNestedType("Ragdoll", Any);
        if (ragdoll is null) { missing.Add("RagdollSystem.Ragdoll"); return missing; }
        s_remask = Only(system, "Remask", ragdoll, typeof(RigidTransform[]), "wanted", "restore");
        s_animated = Only(system, "Animated", ragdoll, typeof(RigidTransform[]), "placement");
        s_id = ragdoll.GetField("Id", Any); s_setup = ragdoll.GetField("Setup", Any); s_definition = ragdoll.GetField("Definition", Any);
        s_inScene = ragdoll.GetProperty("InScene", Any);
        s_rig = s_setup?.FieldType.GetProperty("Rig", Any);
        if (s_remask is null) missing.Add("RagdollSystem.Remask");
        if (s_animated is null) missing.Add("RagdollSystem.Animated");
        if (s_id?.FieldType != typeof(CharacterId)) missing.Add("Ragdoll.Id");
        if (s_definition?.FieldType != typeof(RagdollDefinition)) missing.Add("Ragdoll.Definition");
        if (s_inScene?.PropertyType != typeof(bool)) missing.Add("Ragdoll.InScene");
        if (s_rig is null || !typeof(SkeletonRig).IsAssignableFrom(s_rig.PropertyType)) missing.Add("Ragdoll.Setup.Rig");
        return missing;
    }

    static MethodInfo? Only(Type on, string name, Type ragdoll, Type returns, params string[] parameters)
    {
        var found = on.GetMethods(Any).Where(m => m.Name == name && m.ReturnType == returns && m.GetParameters() is var p
            && p.Any(x => x.Name == "r" && x.ParameterType == ragdoll) && parameters.All(n => p.Any(x => x.Name == n))).ToArray();
        return found.Length == 1 ? found[0] : null;
    }

    /// <param name="drawn">The pose on screen now of a body a mod draws; null when the game draws it.</param>
    public static string Apply(Harmony harmony, Func<bool> enabled, Func<CharacterId, DrawnPose?> drawn, Action<string> log)
    {
        var missing = Probe();
        if (missing.Count > 0) return "knock-outs start from the animation, as without this mod (not found in this Meitou: " + string.Join(", ", missing) + ")";
        (s_enabled, s_drawn, s_log) = (enabled, drawn, log);
        harmony.Patch(s_animated!, postfix: new HarmonyMethod(typeof(KnockoutPose), nameof(AnimatedPostfix)));
        harmony.Patch(s_remask!, prefix: new HarmonyMethod(typeof(KnockoutPose), nameof(RemaskPrefix)), finalizer: new HarmonyMethod(typeof(KnockoutPose), nameof(RemaskFinalizer)));
        return "a knock-out goes on from the pose on screen (RagdollSystem.Remask, Animated)";
    }

    /// <summary>A new whole-body ragdoll that is not carried and not from a save: its pose, when one is on screen.</summary>
    static void RemaskPrefix(object r, RagdollPart wanted, object? restore)
    {
        t_pose = null;
        try
        {
            if (restore is not null || (wanted & RagdollPart.Whole) == 0 || (wanted & RagdollPart.CarryMode) != 0 || s_enabled?.Invoke() != true) return;
            if ((bool)s_inScene!.GetValue(r)!) return;   // a limb ragdoll or a carried body: its bodies are the game's already
            t_pose = s_drawn?.Invoke((CharacterId)s_id!.GetValue(r)!);
        }
        catch (Exception e) { Failed(e); }
    }

    static void AnimatedPostfix(object r, Matrix4x4 placement, ref RigidTransform[] __result)
    {
        if (t_pose is not { } pose) return;
        try
        {
            if (s_rig!.GetValue(s_setup!.GetValue(r)) is not SkeletonRig rig || !ReferenceEquals(rig, pose.Rig)) return;
            if (Bodies((RagdollDefinition)s_definition!.GetValue(r)!, pose.Rot, pose.Pos, WhereDrawn(placement, pose.Place)) is not { } bodies || bodies.Length != __result.Length) return;
            float hand = 0f;
            for (int b = 0; b < bodies.Length; b++) hand = MathF.Max(hand, Vector3.Distance(bodies[b].Position, __result[b].Position));
            __result = bodies;
            if (Interlocked.Increment(ref s_kept) <= 20)
                s_log?.Invoke($"ActiveRagdoll: knock-out of character slot {((CharacterId)s_id!.GetValue(r)!).Slot} goes on from the pose on screen (the animation was up to {hand * 10f:0} cm away)");
        }
        catch (Exception e) { Failed(e); }
    }

    static void RemaskFinalizer() => t_pose = null;

    static void Failed(Exception e)
    {
        t_pose = null;
        if (Interlocked.Increment(ref s_errors) <= 5) s_log?.Invoke("ActiveRagdoll: a knock-out started from the animation: " + e.Message);
    }

    /// <summary>
    /// A body that falls by itself (after a hard landing) is where it is in the world, not where its character is this tick; set down there it could
    /// start in the ground, and Meitou then lifts all of it out: it jumped. Any other body goes with its character.
    /// </summary>
    public static Matrix4x4 WhereDrawn(Matrix4x4 placement, Vector3? place)
    {
        if (place is { } at && Vector3.DistanceSquared(at, placement.Translation) < 30f * 30f) placement.Translation = at;
        return placement;
    }

    /// <summary>
    /// Every body where the drawn pose has its bone, as Meitou places them on the animated pose: the bones in the character's own space, set down at
    /// the character's <paramref name="placement"/> of this tick. Null for a pose that does not fit or is not finite.
    /// </summary>
    public static RigidTransform[]? Bodies(RagdollDefinition definition, Quaternion[] rot, Vector3[] pos, Matrix4x4 placement)
    {
        if (!Matrix4x4.Decompose(placement, out _, out var turn, out _)) return null;
        turn = Quaternion.Normalize(turn);
        var bodies = new RigidTransform[definition.Bodies.Length];
        for (int b = 0; b < bodies.Length; b++)
        {
            int h = definition.Bodies[b].Bone;
            if (h < 0 || h >= rot.Length || h >= pos.Length) return null;
            var at = Vector3.Transform(pos[h], placement);
            var to = Quaternion.Normalize(turn * rot[h]);
            if (!float.IsFinite(at.X + at.Y + at.Z + to.X + to.Y + to.Z + to.W)) return null;
            bodies[b] = definition.Bodies[b].BoneInBody.Inverse().Then(new RigidTransform(at, to));
        }
        return bodies;
    }
}
