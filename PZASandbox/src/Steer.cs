// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The fighter goes where the keys send it: over the ground it stands on, up and down stairs, and off a ledge. Low drops are landed on as PZA's Motion
// grades a landing, high ones are a tumble by Meitou's own ragdoll, thrown as PZA's WASD Control throws whoever walks off a lip in the game.

using System.Numerics;
using System.Runtime.InteropServices;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay;

namespace PZA.Sandbox;

public sealed partial class MainForm
{
    /// <summary>A step up or down the feet take without a fall (35 cm: a stair is 20).</summary>
    const float StepHigh = 3.5f;
    /// <summary>The least drop that is a tumble, the throw outward and its lift, and the share of the throw when the run's speed is in the body already
    /// (PZA's WASD Control, LedgeRules: MinFall, PushSpeed, PushLift, ThrowWithRun).</summary>
    const float TumbleFrom = 15, ThrowOut = 30, ThrowUp = 12, ThrowShare = 0.5f;
    const float WalkSpeed = 16, RunSpeed = 55, Gravity = 98.1f;

    Stage? _steerOn;
    Vector3 _steerSpeed, _steerHome;
    float _steerYaw, _steerGone, _steerHomeYaw, _steerDown, _tumbled = -1;
    bool _steerAir, _steerHas;
    /// <summary>For the checks: keys held without a keyboard (right, ahead, running), and for how long.</summary>
    public (float X, float Y, bool Run, float Left) SteerFor;
    readonly Dictionary<(Fighter, bool), List<(LayerDef Def, float Play, float Weight, float Offset)>> _steerGaits = [];

    [LibraryImport("user32.dll")] private static partial short GetAsyncKeyState(int key);
    static bool Held(Keys k) => (GetAsyncKeyState((int)k) & 0x8000) != 0;

    /// <summary>Where the keys point (right, ahead) and whether Shift makes it a run. Only while this window has the keyboard and no text is typed.</summary>
    (Vector2 Way, bool Run) SteerKeys(float dt)
    {
        if (SteerFor.Left > 0) { SteerFor.Left -= dt; return (new(SteerFor.X, SteerFor.Y), SteerFor.Run); }
        if (_quiet || ActiveForm != this || GetFocused() is TextBox || Held(Keys.ControlKey) || Held(Keys.Menu)) return default;
        float x = (Held(Keys.Right) || Held(Keys.D) ? 1 : 0) - (Held(Keys.Left) || Held(Keys.A) ? 1 : 0);
        float y = (Held(Keys.Up) || Held(Keys.W) ? 1 : 0) - (Held(Keys.Down) || Held(Keys.S) ? 1 : 0);
        return (new(x, y), Held(Keys.ShiftKey));
    }

    /// <summary>Back to where the fighter stood before the keys took it away.</summary>
    public void SteerHome()
    {
        if (_steerOn is not { } s || !_steerHas) { Say("The fighter is where it started"); return; }
        s.Reset();
        (s.Own, s.Position, s.Yaw, s.Motion) = (null, _steerHome, _steerHomeYaw, default);
        s.Settle();
        (_steerOn, _steerHas, _steerAir, _steerSpeed, _tumbled) = (null, false, false, default, -1);
        if (Array.IndexOf(Stages, s) is var l && l is 0 or 1) { _show.Free[l] = false; _show.SetBase(l, s.Position); }
        Say("Back where it started");
    }

    /// <summary>For the checks: where the keys have taken the fighter and what it does there.</summary>
    public string Steered => $"lowest bone {(_stage.BonePosition.Length > 0 ? _stage.BonePosition.Min(b => Vector3.Transform(b, _stage.Placement).Y) : 0):0.0} at {_stage.Position.X:0.0},{_stage.Position.Y:0.0},{_stage.Position.Z:0.0} speed {_steerSpeed.Length():0}{(_steerAir ? " falling" : "")}; {_stage.State}{(_stage.OwnHas ? " (" + _stage.OwnSays + ")" : "")}{(_stage.OwnFault is { } fault ? " FAULT " + fault : "")}; {Moving}";

    void Steer(float dt)
    {
        var s = _stage;
        int lane = Array.IndexOf(Stages, s);
        if (_showing && (lane < 0 || _show.Fighting)) return;
        if (lane is 0 or 1) for (int i = 0; i < 2; i++) _show.Free[i] = i == lane && _steerOn == s;
        s.Stood ??= () => { if (_showing && Array.IndexOf(Stages, s) is >= 0 and var l) _show.SetBase(l, s.Position); };
        SteerOne(s, dt, lane);
        // A scene that plays keeps the fighters on their spots: the spot goes with whoever walked or was thrown.
        if (lane is 0 or 1 && _steerOn == s) { _show.Free[lane] = true; _show.SetBase(lane, s.Position); }
    }

    void SteerOne(Stage s, float dt, int lane)
    {
        if (dt <= 0 || s.Fighter is not { } f) return;
        var (keys, run) = SteerKeys(dt);

        // A tumble off a ledge is no knock-out: it gets up by itself once it lies still (Meitou freezes a ragdoll 2 to 7 s after it starts).
        if (_tumbled >= 0)
        {
            if (!s.OwnHas) _tumbled = -1;
            else if ((_tumbled += dt) > 6 || s.OwnAtRest && _tumbled > 1.2f) { s.GetUp(); _tumbled = -1; }
        }
        if (s.Down || s.OwnHas) { (_steerSpeed, _steerAir, s.Motion) = (default, false, default); if (_steerOn == s) s.Own = null; return; }
        if (_steerOn != s && keys == default) return;
        if (_showing && _show.Lanes[lane].Count > 0) { if (keys != default) Say("This fighter has clips on its lane, which place it: clear the lane to walk it"); return; }
        if (_steerOn != s)
        {
            if (_lap != 0) SetLap(0);
            if (_steerOn is { } other) { other.Own = null; other.Motion = default; }
            (_steerOn, _steerSpeed, _steerYaw, _steerGone, _steerAir) = (s, default, s.Yaw, 0, false);
            if (!_steerHas || _steerArena != s.Arena) (_steerHome, _steerHomeYaw, _steerHas, _steerArena) = (s.Position, s.Yaw, true, s.Arena);
            Say("Arrow keys or W A S D walk the fighter, Shift runs. It climbs stairs, drops off low steps and tumbles off a ledge. Home: back where it started");
        }

        // Where the keys point, as the picture shows it.
        var ahead = _camera.Forward with { Y = 0 };
        ahead = ahead.LengthSquared() > 1e-6f ? Vector3.Normalize(ahead) : Vector3.UnitZ;
        var right = Vector3.Normalize(Vector3.Cross(ahead, Vector3.UnitY));
        var way = ahead * keys.Y + right * keys.X;
        if (way.LengthSquared() > 1) way = Vector3.Normalize(way);

        if (_steerAir) { Fall(s, dt); return; }

        var wanted = way * (run ? RunSpeed : WalkSpeed);
        var change = wanted - _steerSpeed;
        float most = (wanted == default ? 160 : 110) * dt;                 // it stops faster than it starts
        _steerSpeed += change.Length() > most ? Vector3.Normalize(change) * most : change;
        float speed = _steerSpeed.Length();
        if (speed < 0.3f && wanted == default)
        {
            (_steerSpeed, s.Motion, s.Own) = (default, default, null);     // standing: the clip that was chosen plays again
            return;
        }

        var step = _steerSpeed * dt;
        var to = s.Position + step;
        float ground = s.Height(to with { Y = s.Position.Y }, StepHigh + 1.5f);
        // A crack between two floors is stepped over.
        if (!float.IsFinite(ground)) ground = s.Height((to + _steerSpeed / speed * 6) with { Y = s.Position.Y }, StepHigh + 1.5f);
        if (!float.IsFinite(ground) || ground > s.Position.Y + StepHigh || s.Blocked(s.Position, _steerSpeed / speed, step.Length() + 2.5f))
        {
            (_steerSpeed, s.Motion) = (default, default);                  // a wall, or nothing to stand on
        }
        else if (s.Position.Y - ground >= TumbleFrom && OverTheLip(s, _steerSpeed / speed, ground))
        {
            // Off a ledge: thrown outward with a little lift, the run's speed with it.
            var dir = _steerSpeed / speed;
            s.Motion = _steerSpeed;
            s.Position = to;
            if (s.Tumble(dir * ThrowOut * ThrowShare + new Vector3(0, ThrowUp, 0))) { _tumbled = 0; Say($"Off the ledge: a {(s.Position.Y - ground) / 10:0.0} m drop, a tumble by Meitou's own ragdoll. It gets up once it lies still"); }
            else { (_steerAir, _steerDown) = (true, 0); Say("Meitou's ragdoll did not start (" + s.OwnFault + "): it falls and lands"); }
            _steerSpeed = default;
            return;
        }
        else if (s.Position.Y - ground > StepHigh)
        {
            (_steerAir, _steerDown) = (true, 0);                           // a low drop: it falls and lands on its feet
            s.Position = to;
        }
        else
        {
            // Up and down by the feet: the root follows the ground a little late, as on the game's own paths, and the feet find the steps.
            float y = s.Position.Y + Math.Clamp(ground - s.Position.Y, -60 * dt, 60 * dt);
            s.Position = to with { Y = y };
        }
        s.Motion = _steerSpeed;
        _steerGone += speed * dt;
        if (speed > 1)
        {
            float want = PZA.Sandbox.Show.Facing(s, _steerSpeed);
            _steerYaw += MathF.IEEERemainder(want - _steerYaw, MathF.Tau) * (1 - MathF.Exp(-8 * dt));
            s.Yaw = _steerYaw;
        }
        Stride(s, f, speed);
    }
    Arena? _steerArena;
    public void KnockOutNow() => _stage.KnockOut(HitDirection(), _damage);
    public void GetUpNow() => _stage.GetUp();

    /// <summary>Whether the drop goes on past the lip: a hole one step wide is stepped over.</summary>
    static bool OverTheLip(Stage s, Vector3 dir, float ground) => !(s.Height(s.Position + dir * 6, StepHigh + 1.5f) > ground + StepHigh);

    void Fall(Stage s, float dt)
    {
        _steerDown += Gravity * dt;
        var to = s.Position + (_steerSpeed with { Y = -_steerDown }) * dt;
        float ground = s.Height(to with { Y = s.Position.Y }, 1);
        if (float.IsFinite(ground) && to.Y > ground) { s.Position = to; s.Motion = _steerSpeed with { Y = -_steerDown }; return; }
        if (!float.IsFinite(ground)) ground = s.Position.Y;
        s.Position = to with { Y = ground };
        string tier = s.Land(_steerSpeed with { Y = -_steerDown });
        Say($"Landed at {_steerDown / 10:0.0} m/s down: {tier switch { "Absorb" => "the knees take it", "Stumble" => "a stumble, run out", "Brace" => "onto the hands and up again", "Knockdown" => "a tumble", "None" => "nothing to take", _ => tier }} (PZA's Motion grades it as in the game)");
        if (tier == "Knockdown" && s.OwnHas) _tumbled = 0;
        (_steerAir, _steerDown) = (false, 0);
        if (tier is "Brace" or "Knockdown") _steerSpeed = default;
    }

    /// <summary>The game's own walk or run for this speed, timed by the way gone as the game times its steps.</summary>
    void Stride(Stage s, Fighter f, float speed)
    {
        bool run = speed > (WalkSpeed + RunSpeed) / 2;
        if (!_steerGaits.TryGetValue((f, run), out var gait))
        {
            var lib = _data.Library;
            var picks = new List<(int Index, float Weight)>();
            lib.Movement(AnimationArea.Lower, run ? RunSpeed : WalkSpeed, s_lapCalm, picks);
            lib.Movement(AnimationArea.Upper, run ? RunSpeed : WalkSpeed, s_lapCalm, picks);
            gait = [];
            foreach (var (i, w) in picks)
                if (w > 0.02f && lib.Definitions[i] is var d && f.Plain(d.Clip) is { } def && !gait.Any(x => ReferenceEquals(x.Def, def)))
                    gait.Add((def, MathF.Abs(d.PlaySpeed), w, d.SynchOffset));
            _steerGaits[(f, run)] = gait;
        }
        if (gait.Count == 0) return;
        List<ActiveLayer> layers = [.. Extra.Steps(gait, _steerGone, 1)];
        foreach (var (def, time) in f.Setup.Fixed) layers.Add(new ActiveLayer(def, time, 1));
        s.Own = [.. layers];
    }

    /// <summary>What is underfoot and in the way in a title screen location beside its land: the buildings and rocks there, once they are read.</summary>
    void GroundOf(Stage s, PlaceView? view)
    {
        if (view is null) { (s.Floor, s.Solid) = (null, null); return; }
        s.Floor = (from, most) => Floors.Now(view.Place) is { } floors && floors.Surface(view.ToWorld(from), most) is { } on
            ? (on.Y - view.Origin.Y, view.ToStage(view.Origin + on.Normal)) : null;
        s.Solid = (lo, hi) =>
        {
            if (Floors.Now(view.Place) is not { } floors) return [];
            Vector3[] corners = [view.ToWorld(new(lo.X, 0, lo.Z)), view.ToWorld(new(lo.X, 0, hi.Z)), view.ToWorld(new(hi.X, 0, lo.Z)), view.ToWorld(new(hi.X, 0, hi.Z))];
            return floors.Solid(corners.Aggregate(Vector3.Min), corners.Aggregate(Vector3.Max)).Select(view.ToStage);
        };
    }
}
