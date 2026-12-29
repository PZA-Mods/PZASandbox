// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The fighter goes round by the game's own gaits, so that what Active Ragdoll does to somebody who moves can be seen: the lean into a turn, the hips
// that trail, the feet that find the ground.

using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay;

namespace PZA.Sandbox;

public sealed partial class MainForm
{
    Choices _lapPick = null!;
    /// <summary>0: stands; 1: walks an eight; 2: runs an eight; 3: runs a square, with sharp corners.</summary>
    int _lap;
    Stage? _lapOn;
    Arena? _lapArena;
    Vector3 _lapFrom;
    float _lapFromYaw, _lapGone, _lapYaw;
    readonly Dictionary<(Fighter, int), List<(LayerDef Def, float Play, float Weight, float Offset)>> _lapGaits = [];
    static readonly AnimationStance s_lapCalm = new();

    const float LapRound = 40, LapSide = 80;

    /// <summary>For the checks: what the mod's layers do to the fighter now.</summary>
    public string Moving => $"{_stage.State}; lean {_stage.Turning.Lean:0.0} hips {_stage.Turning.Hips:0.0} deg; pelvis {_stage.Feet.Pelvis:0.00} left {_stage.Feet.Left:0.00} right {_stage.Feet.Right:0.00}; at {_stage.Position.X:0},{_stage.Position.Y:0.0},{_stage.Position.Z:0}";

    public void SetLap(int kind)
    {
        if (_lapOn is { } was) { (was.Own, was.Position, was.Yaw) = (null, _lapFrom, _lapFromYaw); was.Settle(); _lapOn = null; }
        _lap = kind;
        if (kind != 0 && _steerOn is { } steered) { (steered.Own, steered.Motion, _steerOn, _show.Free[0], _show.Free[1]) = (null, default, null, false, false); }
        if (_lapPick.Selected != kind) _lapPick.Select(kind);
        if (kind == 0) { Say("Standing. Walk, Run and Square send the fighter round, so that the lean into a turn shows"); return; }
        Say(kind switch
        {
            1 => "Walking an eight: a left turn, then a right one",
            2 => "Running an eight: it leans into each turn, and the hips trail the chest",
            _ => "Running a square: sharp corners, where the hips turn after the chest",
        } + ". Hits still land. Ground: try a slope");
    }

    /// <summary>Where the way is after so many units, and which way it goes there.</summary>
    (Vector2 At, Vector2 Way) LapAt(float gone)
    {
        if (_lap == 3)
        {
            float s = gone % (LapSide * 4);
            int side = (int)(s / LapSide);
            float u = s - side * LapSide;
            return side switch
            {
                0 => (new(u, 0), new(1, 0)),
                1 => (new(LapSide, -u), new(0, -1)),
                2 => (new(LapSide - u, -LapSide), new(-1, 0)),
                _ => (new(0, u - LapSide), new(0, 1)),
            };
        }
        float round = MathF.Tau * LapRound, along = gone % (round * 2), a = along % round / LapRound;
        return along < round ? (new(LapRound * MathF.Sin(a), LapRound * (MathF.Cos(a) - 1)), new(MathF.Cos(a), -MathF.Sin(a)))
            : (new(LapRound * MathF.Sin(a), LapRound * (1 - MathF.Cos(a))), new(MathF.Cos(a), MathF.Sin(a)));
    }

    void Lap(float dt)
    {
        if (_lap == 0 || _showing || _stage.Fighter is not { } f) { if (_lapOn is not null && (_showing || _stage.Fighter is null)) SetLap(0); return; }
        if (_lapOn != _stage || _lapArena != _stage.Arena)
        {
            if (_lapOn is { } other && other != _stage) { (other.Own, other.Position, other.Yaw) = (null, _lapFrom, _lapFromYaw); other.Settle(); }
            (_lapOn, _lapArena, _lapGone) = (_stage, _stage.Arena, 0);
            (_lapFrom, _lapFromYaw) = (_stage.Position, _stage.Yaw);
            _lapYaw = float.NaN;
            _stage.Settle();
        }
        float speed = _lap == 1 ? 16 : 55;
        _lapGone += speed * dt;
        var (at, way) = LapAt(_lapGone);
        var p = _lapFrom + new Vector3(at.X, 0, at.Y);
        _stage.Position = p with { Y = Extra.Ground(_stage, p with { Y = _stage.Position.Y }) };
        float want = PZA.Sandbox.Show.Facing(_stage, new Vector3(way.X, 0, way.Y));
        // It turns round over a few steps, not at once, as the game turns its people.
        _lapYaw = float.IsNaN(_lapYaw) ? want : _lapYaw + MathF.IEEERemainder(want - _lapYaw, MathF.Tau) * (1 - MathF.Exp(-8 * dt));
        _stage.Yaw = _lapYaw;

        if (!_lapGaits.TryGetValue((f, _lap), out var gait))
        {
            var lib = _data.Library;
            var picks = new List<(int Index, float Weight)>();
            lib.Movement(AnimationArea.Lower, speed, s_lapCalm, picks);
            lib.Movement(AnimationArea.Upper, speed, s_lapCalm, picks);
            gait = [];
            foreach (var (i, w) in picks)
                if (w > 0.02f && lib.Definitions[i] is var d && f.Plain(d.Clip) is { } def && !gait.Any(x => ReferenceEquals(x.Def, def)))
                    gait.Add((def, MathF.Abs(d.PlaySpeed), w, d.SynchOffset));
            _lapGaits[(f, _lap)] = gait;
        }
        if (gait.Count == 0) { SetLap(0); Say("This body has no clips of the game to walk or run with"); return; }
        List<ActiveLayer> layers = [.. Extra.Steps(gait, _lapGone, 1)];
        foreach (var (def, time) in f.Setup.Fixed) layers.Add(new ActiveLayer(def, time, 1));
        _stage.Own = [.. layers];
    }
}
