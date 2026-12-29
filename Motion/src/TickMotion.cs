// PZA's Motion for Meitou: how fast something moves, read from positions the game steps 30 times a second. Author: PZA. Licence: GPLv3 or later.
// The display runs faster than the game's ticks. A speed taken as (position now - position last frame) / frame time reads 0 on every frame
// between two ticks and several times too much on the frame a tick lands: a sprinting character counted as standing still most of the time
// (2026-12-22). Here a speed is only taken when a new tick is on screen, over the tick's own time, and held until the next.
using System.Numerics;

namespace PZA.Motion.Meitou;

public struct TickMotion
{
    /// <summary>Seconds of game time in one tick (Meitou: 30 ticks per game second).</summary>
    public const float TickSeconds = 1f / 30f;
    /// <summary>Ticks between two readings above which the old reading says nothing (one game second).</summary>
    public const int MaxGapTicks = 30;
    /// <summary>A speed no walker, runner or jumper has (units / s; 60 m/s): a teleport, a load, a carrier.</summary>
    public const float MaxSpeed = 600f;

    public bool Initialized;
    public long Tick;
    public Vector3 Position;
    /// <summary>Units per game second over the last tick.</summary>
    public Vector3 Velocity;
    /// <summary>The change of <see cref="Velocity"/> over the last tick (units / s^2).</summary>
    public Vector3 Acceleration;

    public readonly float GroundSpeed => new Vector2(Velocity.X, Velocity.Z).Length();

    /// <summary>Takes the position shown at <paramref name="tick"/>. The same tick again changes nothing.</summary>
    public void Update(long tick, Vector3 position)
    {
        if (!float.IsFinite(position.X + position.Y + position.Z)) return;
        if (Initialized && tick == Tick) return;

        long gap = tick - Tick;
        var velocity = Vector3.Zero;
        bool known = Initialized && gap > 0 && gap <= MaxGapTicks;
        if (known)
        {
            velocity = (position - Position) / (gap * TickSeconds);
            float speed = velocity.Length();
            if (!float.IsFinite(speed) || speed > MaxSpeed) known = false;
        }

        if (!known) velocity = Vector3.Zero;
        Acceleration = known ? (velocity - Velocity) / (gap * TickSeconds) : Vector3.Zero;
        Velocity = velocity;
        Position = position;
        Tick = tick;
        Initialized = true;
    }
}
