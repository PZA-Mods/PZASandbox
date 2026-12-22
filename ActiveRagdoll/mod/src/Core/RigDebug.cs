// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// Immutable pictures of a rig for the debug view (built on the world-changing thread, read by the draw).

using System.Numerics;

namespace PZA.ActiveRagdoll.Meitou.Core;

/// <summary>One physics body: its capsule in the world, its muscle strength, and where the animation wants it.</summary>
public readonly record struct DebugBody(string Bone, Vector3 Position, Quaternion Orientation, float Radius, float Length,
    int Parent, float Muscle, Vector3 TargetPosition, float Pin = -1f, Vector3 TargetCentre = default);

/// <summary>One rig as the debug view draws it.</summary>
public sealed record RigDebugSnapshot(long Key, Vector3 Root, string State, float Blend, DebugBody[] Bodies,
    Vector3 HitDirection, float HitStrength, float HitAge, int HitBody);
