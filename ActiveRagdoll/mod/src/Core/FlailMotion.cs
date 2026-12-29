// PZA's Active Ragdoll for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.18.0: flailing arms and a wobble that saves itself, for any character on any pose (ActiveRagdollApi.Flail and Wobble). Only arms, back and
// head: legs and hips stay where the animation or the calling mod has them. No game types here: directions in, turns out.
//
// The arms circle about the axis the body tips round, the way it tips: that is what turns a body back upright (what the arms gain in spin the
// trunk loses), so falling backward they go up and back, tipping to a side they sweep across.
// 0.22.0: the wobble is a body that keeps its balance (BalanceRules): a push gives it speed, the feet press against it as far as they reach, back and
// arms swing with the fall for the rest. How far, how hard and how long follow from the balance error; before, a pendulum ran down by its clock.
// A mod that knows a body's balance error hands it over instead (ActiveRagdollApi.Balance).
using System.Numerics;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou.Core;

/// <summary>What one character's upper body does this frame. World directions; <see cref="Arms"/> 0 to 1, <see cref="Bend"/> radians toward <see cref="Lean"/>.</summary>
public readonly record struct FlailPose(Vector3 Lean, float Arms, Vector3 Bend, float Phase, int Hands)
{
    public bool Shows => Arms > 0.004f || Bend.LengthSquared() > 1e-4f;
}

/// <summary>One character's flail and wobble over time. Stepped on one thread; what it returns is handed out by value.</summary>
public sealed class FlailMotion
{
    /// <summary>A flail lasts this long after the last call for it, game seconds: ask again every tick.</summary>
    public const float HoldSeconds = 0.2f;
    /// <summary>What the arms gain and lose a second: up in a bit over a quarter of a second, down in a bit under half a one (eased at both ends).</summary>
    const float UpRate = 3.6f, DownRate = 2.6f;
    /// <summary>The most the back bends (rad): the swing and the body's own lean.</summary>
    public const float MostBend = 0.55f;
    /// <summary>A push of strength 1, m/s: the hardest that is still caught.</summary>
    public const float HardestPush = BalanceRules.Caught * BalanceRules.Omega;
    /// <summary>How fast the back follows an error handed over, 1/s.</summary>
    const float Follow = 9f;

    readonly float _beat;
    /// <summary>How fast the tipping way the arms work against may come round, rad/s: a sway that swings back never throws the arms about.</summary>
    const float LeanRate = 5f;
    Vector3 _lean = new(0, 0, -1), _asked = new(0, 0, -1), _error, _bend, _rate;
    BalanceState _body;
    float _want, _arms, _left, _known, _phase;
    int _hands = 3;

    public FlailMotion(long key) => _beat = (key & 7L) * 0.8f;

    /// <summary>Nothing left to show or to wait for.</summary>
    public bool Over => _left <= 0f && _known <= 0f && _arms < 0.02f && _bend.LengthSquared() < 1e-4f && _rate.LengthSquared() < 1e-2f && _body.Still;

    /// <summary>The arms windmill at <paramref name="strength"/> (0 to 1) against a tip toward <paramref name="lean"/> (level part counts; zero: as it was).</summary>
    public void Flail(Vector3 lean, float strength, int hands)
    {
        _want = Math.Clamp(strength, 0f, 1f); _left = HoldSeconds; _hands = hands & 3;
        lean.Y = 0f;
        float l = lean.Length();
        if (l > 1e-3f) _asked = lean / l;
    }

    /// <summary>The balance error, measured by somebody else: its way, and its size in parts of what the feet can hold (1: at their edge). Arms and back answer
    /// it, however large; ask again every tick.</summary>
    public void Balance(Vector3 error, int hands)
    {
        error.Y = 0f;
        float l = error.Length();
        _error = l > 3f ? error * (3f / l) : error;
        _known = HoldSeconds; _hands = hands & 3;
        _body = default;                 // one judge of the balance at a time
    }

    /// <summary>Something else moves the arms now: these settle at their own pace, and no new push counts.</summary>
    public void Rest()
    {
        _want = 0f; _left = 0f; _known = 0f; _rate *= 0.8f; _bend *= 0.8f;
        _body.X *= 0.8f; _body.V *= 0.8f; _body.Swing *= 0.8f; _body.Rate *= 0.8f;
    }

    /// <summary>A push the body catches by itself; a second one adds to the first. Nothing while an error is handed over: the push is in it already.</summary>
    public void Wobble(Vector3 push, float strength)
    {
        push.Y = 0f;
        float l = push.Length();
        if (l < 1e-3f || _known > 0f) return;
        BalanceRules.Push(ref _body, push / l * (Math.Clamp(strength, 0f, 1f) * HardestPush));
        if (_left <= 0f) _hands = 3;
    }

    public FlailPose Step(float dt)
    {
        dt = Math.Clamp(dt, 0f, 0.1f);
        _left -= dt; _known -= dt;
        BalanceRules.Step(ref _body, dt);
        bool told = _known > 0f;
        Vector3 error = told ? _error : _body.Error / BalanceRules.Edge;
        float off = error.Length(), effort = BalanceRules.Effort(off);
        // the back: its swing and the body's lean; for an error handed over it goes where that swing would end
        Vector3 to = told ? (off > 1e-4f ? error / off * (effort * MostBend) : default) : _body.Swing + _body.X / BalanceRules.Height;
        if (to.LengthSquared() > MostBend * MostBend) to *= MostBend / to.Length();
        // critically damped, exact for any step: _bend and _rate are the way still to go and its speed
        float e = MathF.Exp(-Follow * dt);
        Vector3 gap = _bend - to, k = _rate + gap * Follow;
        _bend = to + (gap + k * dt) * e;
        _rate = (_rate - k * (Follow * dt)) * e;
        float asked = _left > 0f ? _want : 0f, want = MathF.Max(asked, effort);
        // while the balance leads, the arms go round with the fall
        if (effort > asked && off > 0.1f) _asked = error / off;
        _lean = _arms < 0.03f ? _asked : Turned(_lean, _asked, LeanRate * dt);
        _arms += Math.Clamp(want - _arms, -DownRate * dt, UpRate * dt);
        _phase += (5.5f + 4.5f * _arms) * dt;
        if (_phase > 64f * MathF.Tau) _phase -= 64f * MathF.Tau;
        return new FlailPose(_lean, SmoothStep(_arms), _bend, _phase + _beat, _hands);
    }

    /// <summary>A level direction turned toward another, at most <paramref name="most"/> radians.</summary>
    static Vector3 Turned(Vector3 a, Vector3 b, float most)
    {
        float angle = MathF.Atan2(a.Z * b.X - a.X * b.Z, a.X * b.X + a.Z * b.Z), by = Math.Clamp(angle, -most, most);
        var (s, c) = MathF.SinCos(by);
        return Vector3.Normalize(new Vector3(a.X * c + a.Z * s, 0f, a.Z * c - a.X * s));
    }

    static float SmoothStep(float x) { x = Math.Clamp(x, 0f, 1f); return x * x * (3f - 2f * x); }

    /// <summary>
    /// Where a hand goes, from its shoulder, in arm lengths, body space (+X left, +Y up, +Z ahead). The two arms run half a turn apart when the body
    /// tips to a side and nearly together when it tips ahead or back, each a little at its own pace.
    /// </summary>
    public static Vector3 Hand(bool left, Vector3 lean, float phase)
    {
        float s = left ? 1f : -1f, ahead = MathF.Abs(lean.Z);
        float a = phase * (left ? 1f : 0.93f) + (left ? 0f : 0.9f * ahead + MathF.PI * (1f - ahead));
        float r = 0.46f + 0.08f * MathF.Sin(phase * 0.61f + s);
        var at = new Vector3(s * 0.62f, 0.16f, 0.04f) + r * (Vector3.UnitY * MathF.Cos(a) + lean * MathF.Sin(a));
        at.X = s * MathF.Max(0.22f, s * at.X);       // never through the chest
        float l = at.Length();
        return l > 0.96f ? at * (0.96f / l) : at;
    }

    /// <summary>The bend that puts the hand at <paramref name="to"/> (from the shoulder) with bones <paramref name="upper"/> and <paramref name="fore"/> long: where the elbow is.</summary>
    public static Vector3 Elbow(Vector3 to, float upper, float fore, bool left)
    {
        float d = Math.Clamp(to.Length(), MathF.Abs(upper - fore) + 1e-3f, (upper + fore) * 0.999f);
        var way = to.LengthSquared() > 1e-6f ? Vector3.Normalize(to) : new Vector3(left ? 1 : -1, 0, 0);
        float along = (upper * upper - fore * fore + d * d) / (2f * d), off = MathF.Sqrt(MathF.Max(0f, upper * upper - along * along));
        var pole = new Vector3(left ? 0.5f : -0.5f, -1f, -0.7f);
        pole -= way * Vector3.Dot(pole, way);
        if (pole.LengthSquared() < 1e-4f) pole = Vector3.Cross(way, Vector3.UnitX);
        return way * along + Vector3.Normalize(pole) * off;
    }

    /// <summary>The turn that tips something upright by <paramref name="bend"/> (radians, toward its own direction, body space).</summary>
    public static Quaternion Tip(Vector3 bend, float share)
    {
        float a = bend.Length();
        return a < 1e-5f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(Vector3.UnitY, bend / a)), a * share);
    }

    /// <summary>The shortest turn from one direction to another.</summary>
    public static Quaternion Between(Vector3 from, Vector3 to)
    {
        float a = from.Length(), b = to.Length();
        if (a < 1e-5f || b < 1e-5f) return Quaternion.Identity;
        from /= a; to /= b;
        float d = Vector3.Dot(from, to);
        if (d < -0.9999f)
        {
            var side = Vector3.Cross(from, MathF.Abs(from.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(side), MathF.PI);
        }
        var c = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(c, 1f + d));
    }
}
