// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Stowed weapons that swing where they hang: Meitou's own spring (its Gear Sway setting), called in Meitou itself. Here is only what it is asked
// to swing: per attachment point the weapon's length, and the place on it nearest the body, which it hangs from.

using System.Numerics;
using System.Reflection;
using Meitou.Data.Characters;

namespace PZA.Sandbox;

public sealed class GearSwing
{
    static readonly Type? s_type = typeof(global::Meitou.Modding.IMod).Assembly.GetType("Meitou.Game.Rendering.Characters.GearSway");
    static readonly MethodInfo? s_update = s_type?.GetMethod("Update", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
    static readonly object? s_spring = s_type?.GetField("Weapon", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
    /// <summary>Whether this Meitou has the spring in the shape known here.</summary>
    public static bool There => s_spring is not null && s_update?.GetParameters() is { Length: 6 } p && s_update.ReturnType == typeof(Quaternion)
        && p[1].ParameterType.GetElementType() == typeof(Matrix4x4) && p[2].ParameterType == typeof(Vector3) && p[3].ParameterType == typeof(float) && p[5].ParameterType == typeof(Vector3);

    /// <summary>A weapon part that is put away, not in the hand.</summary>
    public static bool Hangs(FighterPart p) => p is { WeaponRecord: not null, Point: not null and not "hands" };

    sealed class Hanging
    {
        public required int Bone;
        public required Matrix4x4 Point;
        public Vector3 Centre, Pivot, Lever;
        public float Radius;
        public object?[] Ask = [];
        public Quaternion Turn = Quaternion.Identity;
    }

    readonly Dictionary<int, Hanging> _byPart = [];
    readonly List<Hanging> _all = [];

    public GearSwing(Fighter f)
    {
        var points = new Dictionary<string, Hanging>();
        for (int i = 0; i < f.Parts.Count; i++)
        {
            var p = f.Parts[i];
            if (!Hangs(p) || p.Vertices.Length == 0) continue;
            var at = Matrix4x4.Invert(p.Local, out var undo) ? undo * p.Offset : p.Offset;
            if (!points.TryGetValue(p.Point!, out var h)) _all.Add(points[p.Point!] = h = new Hanging { Bone = p.Bone, Point = at });
            _byPart[i] = h;
            Vector3 low = new(float.MaxValue), high = new(float.MinValue);
            foreach (ref var v in p.Vertices.AsSpan()) (low, high) = (Vector3.Min(low, v.Position), Vector3.Max(high, v.Position));
            if ((high - low).Length() / 2 is var radius && radius > h.Radius) (h.Radius, h.Centre) = (radius, Vector3.Transform((low + high) / 2, p.Local));
        }
        var s = f.Rig.Rent();
        try
        {
            s.PoseDerived(f.Setup.Shape, default, overrides: null, pitch: (0f, 0f));
            foreach (var h in _all)
            {
                float length = h.Centre.Length();
                if (length < 1e-3f || !Matrix4x4.Invert(s.TagTransform(h.Bone, h.Point), out var toPoint)) continue;
                var axis = h.Centre / length;
                var body = Vector3.Transform(s.DerivedPosition[h.Bone], toPoint);
                h.Pivot = axis * Math.Clamp(Vector3.Dot(body, axis), Math.Min(0, length - h.Radius), length + h.Radius);
                var lever = h.Centre - h.Pivot;
                // A rod swings as a point farther out than its middle.
                if (lever.LengthSquared() is > 1e-6f and var l2) h.Lever = lever * ((0.336f * h.Radius * h.Radius + l2) / l2);
                h.Ask = [Activator.CreateInstance(s_update!.GetParameters()[0].ParameterType.GetElementType()!), null, h.Lever, 0f, s_spring, null];
            }
        }
        finally { f.Rig.Return(s); }
        _all.RemoveAll(h => h.Lever == default);
    }

    /// <summary>Moves the swings on, from the pose in <paramref name="s"/>.</summary>
    public void Step(PoseScratch s, in Matrix4x4 place, float dt)
    {
        foreach (var h in _all)
        {
            var world = Matrix4x4.CreateTranslation(h.Pivot) * s.TagTransform(h.Bone, h.Point) * place;
            var mass = Vector3.Transform(h.Lever, world);
            var arm = mass - world.Translation;
            var inward = Vector3.Transform(s.DerivedPosition[h.Bone], place) - mass;
            if (arm.LengthSquared() > 1e-6f) inward -= arm * (Vector3.Dot(inward, arm) / arm.LengthSquared());
            (h.Ask[1], h.Ask[3], h.Ask[5]) = (world, dt, inward.LengthSquared() > 1e-8f ? Vector3.Normalize(inward) : Vector3.Zero);
            h.Turn = (Quaternion)s_update!.Invoke(null, h.Ask)!;
        }
    }

    /// <summary>Where a part hangs on its bone now.</summary>
    public Matrix4x4 Offset(int part, FighterPart p) => _byPart.TryGetValue(part, out var h) && !h.Turn.IsIdentity
        ? p.Local * Matrix4x4.CreateTranslation(-h.Pivot) * Matrix4x4.CreateFromQuaternion(h.Turn) * Matrix4x4.CreateTranslation(h.Pivot) * h.Point : p.Offset;
}
