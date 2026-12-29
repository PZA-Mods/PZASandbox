// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.18.0: lays the flail and the wobble over the drawn pose through IPoseModifier.AdjustPose, which Meitou has from 0.49.0. An older Meitou has
// neither that method nor PosedSkeleton, and a type that named them would keep this whole DLL from loading there. So the one method that does is
// made at run time and hands the pose to Lay below.
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using Meitou.Modding;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

/// <summary>Runs after the mods that pose the body (priority 100), so it lies over whatever they show.</summary>
public abstract class FlailModifier : IPoseModifier
{
    public int Priority => 100;
    public bool NeedsRepose(long characterKey) => FlailDriver.TryGet(characterKey & HitBridge.KeyMask, out _);
}

public static class FlailBridge
{
    public delegate int? BoneOf(object pose, string name);
    public delegate Vector3 PositionOf(object pose, int bone);
    public delegate void TurnOf(object pose, int bone, Quaternion turn);

    static BoneOf s_bone = null!;
    static PositionOf s_position = null!;
    static TurnOf s_turn = null!;

    static readonly string[] Spine = ["Bip01 Spine", "Bip01 Spine1", "Bip01 Spine2"];
    static readonly float[] Share = [0.3f, 0.35f, 0.35f];
    static readonly (string Upper, string Fore, string Hand)[] Arms =
        [("Bip01 L UpperArm", "Bip01 L Forearm", "Bip01 L Hand"), ("Bip01 R UpperArm", "Bip01 R Forearm", "Bip01 R Hand")];

    /// <summary>The modifier for this Meitou; null and why when it has no AdjustPose.</summary>
    public static (FlailModifier? Modifier, string Note) Make()
    {
        var door = typeof(IPoseModifier).GetMethod("AdjustPose");
        var parameters = door?.GetParameters();
        if (door is null || parameters is not { Length: 2 } || parameters[0].ParameterType != typeof(PoseModifierContext).MakeByRefType())
            return (null, "flailing arms and wobble: off, this Meitou has no AdjustPose (0.49.0 and newer have it)");
        var skeleton = parameters[1].ParameterType;
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("PZAMeitouActiveRagdoll.Flail"), AssemblyBuilderAccess.RunAndCollect);
        var type = assembly.DefineDynamicModule("Flail").DefineType("PZA.ActiveRagdoll.Meitou.FlailLayer",
            TypeAttributes.Public | TypeAttributes.Sealed, typeof(FlailModifier), [typeof(IPoseModifier)]);

        // void AdjustPose(in PoseModifierContext context, PosedSkeleton pose) => FlailBridge.Lay(in context, pose, context.IsRagdoll);
        var method = type.DefineMethod("AdjustPose", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            CallingConventions.HasThis, typeof(void), null, null, [parameters[0].ParameterType, skeleton],
            [parameters[0].GetRequiredCustomModifiers(), parameters[1].GetRequiredCustomModifiers()], [parameters[0].GetOptionalCustomModifiers(), parameters[1].GetOptionalCustomModifiers()]);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        if (skeleton.IsValueType) il.Emit(OpCodes.Box, skeleton);
        if (typeof(PoseModifierContext).GetProperty("IsRagdoll")?.GetMethod is { } ragdoll) { il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Call, ragdoll); }
        else il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, typeof(FlailBridge).GetMethod(nameof(Lay))!);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(method, door);

        Pass(type, skeleton, "Bone", typeof(string));
        Pass(type, skeleton, "Position", typeof(int));
        Pass(type, skeleton, "Turn", typeof(int), typeof(Quaternion));
        var made = type.CreateType();
        s_bone = made.GetMethod("PassBone")!.CreateDelegate<BoneOf>();
        s_position = made.GetMethod("PassPosition")!.CreateDelegate<PositionOf>();
        s_turn = made.GetMethod("PassTurn")!.CreateDelegate<TurnOf>();
        return ((FlailModifier)Activator.CreateInstance(made)!, "flailing arms and wobble: on (IPoseModifier.AdjustPose, priority 100)");
    }

    /// <summary>static R PassX(object pose, ...) => ((PosedSkeleton)pose).X(...);</summary>
    static void Pass(TypeBuilder type, Type skeleton, string name, params Type[] takes)
    {
        var target = skeleton.GetMethod(name, takes) ?? throw new MissingMethodException(skeleton.Name, name);
        var pass = type.DefineMethod("Pass" + name, MethodAttributes.Public | MethodAttributes.Static, target.ReturnType, [typeof(object), .. takes]);
        var il = pass.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(skeleton.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, skeleton);
        for (int i = 1; i <= takes.Length; i++) il.Emit(OpCodes.Ldarg_S, (byte)i);
        il.Emit(skeleton.IsValueType ? OpCodes.Call : OpCodes.Callvirt, target);
        il.Emit(OpCodes.Ret);
    }

    public static string Register(ModContext context)
    {
        try
        {
            var (modifier, note) = Make();
            if (modifier is not null) context.AddPoseModifier(modifier);
            FlailDriver.Available = modifier is not null;
            return note;
        }
        catch (Exception e)
        {
            return $"flailing arms and wobble: off, {e.GetType().Name}: {e.Message}";
        }
    }

    /// <summary>Called on the pose workers for every character drawn. A body the game or a reaction throws about is left alone.</summary>
    public static void Lay(in PoseModifierContext context, object pose, bool ragdoll)
    {
        if (!FlailDriver.Any || context.IsPortrait || ragdoll) return;
        long key = context.CharacterKey & HitBridge.KeyMask;
        if (!FlailDriver.TryGet(key, out var flail)) return;
        if (ActiveRagdollMod.Driver is { } driver && driver.IsActive(key) && !driver.IsUprightPose(key)) return;
        if (!Matrix4x4.Decompose(context.World, out _, out var stands, out _)) return;
        Bend(pose, flail, stands);
        FlailDriver.NoteDrawn();
    }

    /// <summary>The arithmetic of it: <paramref name="stands"/> is the character's rotation in the world.</summary>
    public static void Bend(object pose, in FlailPose flail, Quaternion stands)
    {
        var back = Quaternion.Conjugate(stands);
        Vector3 lean = Level(Vector3.Transform(flail.Lean, back)), bend = Vector3.Transform(flail.Bend, back);
        bend.Y = 0f;
        bend -= lean * (0.2f * flail.Arms * (1f - MathF.Min(1f, bend.Length() / 0.2f)));     // flailing on a balanced trunk: it leans away a little
        for (int i = 0; i < Spine.Length; i++)
            if (s_bone(pose, Spine[i]) is { } s) s_turn(pose, s, FlailMotion.Tip(bend, Share[i]));
        if (s_bone(pose, "Bip01 Head") is { } head) s_turn(pose, head, FlailMotion.Tip(-bend, 0.6f));

        for (int side = 0; side < 2; side++)
        {
            float w = (flail.Hands & (1 << side)) != 0 ? flail.Arms : 0f;
            if (w < 0.004f) continue;
            if (s_bone(pose, Arms[side].Upper) is not { } upper || s_bone(pose, Arms[side].Fore) is not { } fore || s_bone(pose, Arms[side].Hand) is not { } hand) continue;
            Vector3 a = s_position(pose, upper), b = s_position(pose, fore), c = s_position(pose, hand);
            float ab = (b - a).Length(), bc = (c - b).Length();
            if (ab < 1e-3f || bc < 1e-3f) continue;
            var to = FlailMotion.Hand(side == 0, lean, flail.Phase) * (ab + bc);
            var elbow = FlailMotion.Elbow(to, ab, bc, side == 0);
            // by way of the side: an arm that hangs goes up past the side, never through the body, and never flips when up is just opposite of down
            var side1 = new Vector3(side == 0 ? 1f : -1f, 0f, 0f);
            Vector3 now = (b - a) / ab, way = now * (1f - w) + elbow / ab * w + side1 * (0.8f * w * (1f - w));
            s_turn(pose, upper, Quaternion.Normalize(FlailMotion.Between(side1, way) * FlailMotion.Between(now, side1)));
            Vector3 b2 = s_position(pose, fore), c2 = s_position(pose, hand);
            s_turn(pose, fore, Part(FlailMotion.Between(c2 - b2, to - elbow), w));
        }
    }

    static Quaternion Part(Quaternion turn, float share) => Quaternion.Slerp(Quaternion.Identity, turn, Math.Clamp(share, 0f, 1f));

    static Vector3 Level(Vector3 v)
    {
        v.Y = 0f;
        float l = v.Length();
        return l > 1e-3f ? v / l : -Vector3.UnitZ;
    }
}
