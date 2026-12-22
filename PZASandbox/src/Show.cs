// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Two lanes of clips on one line of time, and the fight: who swings when, from where, and what the blade really touches.

using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay.Combat;

namespace PZA.Sandbox;

/// <summary>A clip on a lane.</summary>
public sealed class Block(ClipRef clip, float start, float length)
{
    public readonly ClipRef Clip = clip;
    public float Start = start;
    public float Length = length;
    public float End => Start + Length;
    /// <summary>Where the fighter must stand when it starts; null: where the clip before left it.</summary>
    public Vector3? Place;
    /// <summary>The weapon is up to stop a blow.</summary>
    public bool Guards;
    /// <summary>This swing has touched somebody.</summary>
    public bool Struck;
}

/// <summary>What the lanes ask of a fighter at one moment.</summary>
public sealed class Show(GameData data)
{
    public const float Fade = 0.18f, Shortest = 0.3f;
    public readonly List<Block>[] Lanes = [[], []];
    public float Time;
    public bool Fighting { get; private set; }
    /// <summary>What just happened, in words.</summary>
    public string? News;

    readonly Vector3[] _base = new Vector3[2];
    readonly float[] _health = [Full, Full];
    readonly (Vector3 Low, Vector3 Tip)?[] _blade = new (Vector3, Vector3)?[2];
    float _down;
    int _lead;
    const float Full = 260;
    Random _dice = new(7);

    public float Length => Lanes.SelectMany(l => l).Select(b => b.End).DefaultIfEmpty(0).Max();
    public Block? At(int lane, float t) => Lanes[lane].FirstOrDefault(b => t >= b.Start && t < b.End);

    /// <summary>Puts the two fighters face to face, the first on the left.</summary>
    public void Line(Stage[] stages, float apart = 17)
    {
        var middle = stages[0].Arena.Spawn;
        for (int i = 0; i < 2; i++)
        {
            _base[i] = middle + new Vector3(stages.Length < 2 ? 0 : i == 0 ? -apart / 2 : apart / 2, 0, 0);
            float ground = stages[0].GroundUnder(_base[i] + new Vector3(0, 5, 0));
            if (float.IsFinite(ground)) _base[i].Y = ground;
            if (i >= stages.Length) continue;
            stages[i].Position = _base[i];
            if (stages.Length < 2) { stages[i].Yaw = 0; continue; }
            stages[i].Yaw = Facing(stages[i], new Vector3(i == 0 ? 1 : -1, 0, 0));
        }
    }

    /// <summary>The yaw that makes a fighter look along a direction.</summary>
    static float Facing(Stage s, Vector3 way)
    {
        if (s.Fighter is not { } f) return s.Yaw;
        var at = Vector3.TransformNormal(f.Ahead, CharacterRigs.Placement(f.Setup, Vector3.Zero, 0, 1));
        float turn = MathF.Atan2(way.X, way.Z) - MathF.Atan2(at.X, at.Z);
        var tried = Vector3.TransformNormal(f.Ahead, CharacterRigs.Placement(f.Setup, Vector3.Zero, turn, 1));
        return Vector3.Dot(Vector3.Normalize(tried), way) > 0.9f ? turn : -turn;
    }

    // ---- Changing the lanes -------------------------------------------------------------------------------------------------------------

    /// <summary>Puts a clip on a lane; what is in the way moves on.</summary>
    public void Put(int lane, Block b)
    {
        var l = Lanes[lane];
        l.Remove(b);
        b.Start = Math.Max(0, b.Start);
        // Dropped on the later half of another clip: after it. On its first half: before it.
        if (l.FirstOrDefault(o => b.Start >= o.Start && b.Start < o.End) is { } on) b.Start = b.Start > on.Start + on.Length / 2 ? on.End : on.Start;
        l.Add(b);
        l.Sort((x, y) => x.Start != y.Start ? x.Start.CompareTo(y.Start) : ReferenceEquals(x, b) ? -1 : ReferenceEquals(y, b) ? 1 : 0);
        for (int i = 1; i < l.Count; i++) l[i].Start = Math.Max(l[i].Start, l[i - 1].End);
        Fighting = false;
    }

    public void Remove(Block b) { foreach (var l in Lanes) l.Remove(b); Fighting = false; }

    public void Clear(Stage[] stages)
    {
        foreach (var l in Lanes) l.Clear();
        (Time, Fighting, _down) = (0, false, 0);
        Rewind(stages);
    }

    /// <summary>To a moment: every swing after it may land again.</summary>
    public void Seek(float t, Stage[] stages)
    {
        if (t < Time) foreach (var s in stages) s.Reset();
        Time = Math.Max(0, t);
        foreach (var b in Lanes.SelectMany(l => l)) if (b.End > Time) b.Struck = false;
        (_blade[0], _blade[1]) = (null, null);
    }

    /// <summary>The fighters back on their own spots, for playing one clip by itself.</summary>
    public void Home(Stage[] stages) { for (int i = 0; i < stages.Length; i++) stages[i].Position = _base[i]; }

    public void Rewind(Stage[] stages)
    {
        Seek(0, stages);
        (_health[0], _health[1]) = (Full, Full);
        foreach (var s in stages) s.Reset();
    }

    public void Fight(Stage[] stages)
    {
        Clear(stages);
        Line(stages);
        _dice = new Random();
        (Fighting, _lead) = (true, _dice.Next(2));
    }

    // ---- Time ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>Moves on and tells each stage what to show. <paramref name="loop"/>: start again at the end.</summary>
    public void Before(Stage[] stages, float dt, bool loop)
    {
        Time += dt;
        if (Fighting && stages.Length == 2) Direct(stages, dt);
        else if (Length > 0 && Time > Length + Fade)
        {
            if (loop) Rewind(stages); else Time = Length + Fade;
        }
        for (int i = 0; i < stages.Length; i++) Place(stages[i], i);
    }

    void Place(Stage s, int lane)
    {
        if (s.Fighter is not { } f) return;
        if (s.Down) return;   // the ragdoll has it
        var stance = f.Stance(data);
        var turn = CharacterRigs.Placement(f.Setup, Vector3.Zero, s.Yaw, 1);
        Vector3 Root(LayerDef? d, float t) => d is null ? default : Vector3.TransformNormal(f.Root(d, t), turn) with { Y = 0 };
        LayerDef? Def(Block b) => f.Known(data, b.Clip);

        var at = _base[lane];
        Block? last = null, now = null, next = null;
        foreach (var b in Lanes[lane])
        {
            if (b.Start > Time) { next = b; break; }
            if (b.Place is { } spot) at = spot;
            if (Time < b.End) { now = b; break; }
            if (Def(b) is { } gone) at += Root(gone, gone.Clip.Length) - Root(gone, 0);
            last = b;
        }

        LayerDef? def, old = null;
        float time, oldTime = 0, mix = 1;
        if (now is not null)
        {
            (def, time) = (Def(now), Time - now.Start);
            if (time < Fade) (old, oldTime, mix) = last is not null && now.Start - last.End < 0.02f ? (Def(last), last.Length, time / Fade) : (stance, Time, time / Fade);
        }
        else
        {
            float since = Time - (last?.End ?? -1);
            (def, time) = (stance, Time);
            if (next?.Place is { } to)
            {
                // Steps to where the next blow needs it.
                float from = last?.End ?? 0, span = Math.Max(0.01f, next.Start - from), u = Math.Clamp((Time - from) / span, 0, 1), far = Vector3.Distance(at with { Y = 0 }, to with { Y = 0 });
                if (far > 3 && f.Steps(data) is { } steps) def = steps;
                at = Vector3.Lerp(at, to, u * u * (3 - 2 * u));
            }
            if (last is not null && since < Fade) (old, oldTime, mix) = (Def(last), last.Length, since / Fade);
        }
        // The clips carry the body away from where the fighter stands; two that overlap must agree on where that is.
        var p = at - Root(def, 0);
        if (old is not null) p += (1 - mix) * (Root(def, Loop(def, time)) - Root(old, Loop(old, oldTime)));
        float ground = s.GroundUnder(p with { Y = p.Y + 5 });
        s.Position = p with { Y = float.IsFinite(ground) ? ground : p.Y };
        s.Drive(def, Loop(def, time), old, Loop(old, oldTime), mix, now is null);
    }

    static float Loop(LayerDef? d, float t) => d is null || d.Clip.Length <= Fighter.HeldPose ? 0 : t <= d.Clip.Length ? t : t % d.Clip.Length;

    /// <summary>After the poses: what the weapons went through on the way.</summary>
    public void After(Stage[] stages, float dt, float damage)
    {
        if (stages.Length < 2 || dt <= 0) return;
        for (int i = 0; i < 2; i++)
        {
            var (me, foe) = (stages[i], stages[1 - i]);
            var was = _blade[i];
            var now = me.Blade();
            _blade[i] = now;
            if (now is not { } b || was is not { } a || At(i, Time) is not { Struck: false, Guards: false } swing || me.Down || foe.Down || foe.Fighter is not { } f) continue;
            var speed = (b.Tip - a.Tip) / dt;
            if (speed.Length() is < 28 or > 1500) continue;
            for (int k = 1; k <= 5 && !swing.Struck; k++)
            {
                Vector3 low = Vector3.Lerp(a.Low, b.Low, k / 5f), tip = Vector3.Lerp(a.Tip, b.Tip, k / 5f);
                (string Bone, float Off)? best = null;
                foreach (var (spec, p, q) in foe.Segments(f, foe.BonePosition))
                    if (Apart(low, tip, p, q) - spec.Radius is < 0.25f and var off && (best is null || off < best.Value.Off)) best = (spec.BoneName, off);
                if (best is not { } hit) continue;
                swing.Struck = true;
                bool stopped = At(1 - i, Time) is { Guards: true };
                float force = damage * (stopped ? 0.3f : 1);
                foe.Hit(new Blow(hit.Bone, speed, force, false));
                News = $"{Name(i)} {(stopped ? "is blocked by" : "hits")} {Name(1 - i)}{(stopped ? "" : " in the " + Part(hit.Bone))}";
                if ((_health[1 - i] -= force) > 0) continue;
                foe.KnockOut(speed, force);
                (_down, News) = (3.5f, $"{Name(1 - i)} is knocked out");
            }
        }
    }

    static string Name(int i) => i == 0 ? "Fighter A" : "Fighter B";
    static string Part(string bone) => bone.Replace("Bip01 ", "") switch
    {
        "Head" => "head", "Neck" => "neck", "Pelvis" => "hip", "Spine" => "belly", "Spine1" or "Spine2" => "chest",
        var b => (b.StartsWith("L ") ? "left " : b.StartsWith("R ") ? "right " : "") + b.TrimStart('L', 'R', ' ').ToLowerInvariant() switch { "upperarm" => "arm", "thigh" => "thigh", "calf" => "shin", var x => x },
    };

    /// <summary>The shortest way between two segments.</summary>
    static float Apart(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        Vector3 u = b - a, v = d - c, w = a - c;
        float uu = u.LengthSquared(), uv = Vector3.Dot(u, v), vv = v.LengthSquared(), uw = Vector3.Dot(u, w), vw = Vector3.Dot(v, w), den = uu * vv - uv * uv;
        float s = den < 1e-6f ? 0 : Math.Clamp((uv * vw - vv * uw) / den, 0, 1), t = vv < 1e-6f ? 0 : Math.Clamp((uv * s + vw) / vv, 0, 1);
        if (uu > 1e-6f) s = Math.Clamp((uv * t - uw) / uu, 0, 1);
        return Vector3.Distance(a + u * s, c + v * t);
    }

    // ---- The fight ----------------------------------------------------------------------------------------------------------------------

    /// <summary>Plans the next exchange when the last one is over.</summary>
    void Direct(Stage[] stages, float dt)
    {
        if (_down > 0)
        {
            if ((_down -= dt) > 0) return;
            for (int i = 0; i < 2; i++) if (stages[i].Down) { stages[i].GetUp(); _health[i] = Full; }
        }
        if (Time < Length) return;
        // Long gone: the lanes start again from where the two stand now.
        if (Time > 24)
        {
            for (int i = 0; i < 2; i++) { _base[i] = Standing(i, stages[i]); Lanes[i].Clear(); }
            Time = 0;
        }
        int first = _lead = _dice.NextDouble() < 0.7 ? 1 - _lead : _lead;
        var (me, foe) = (stages[first], stages[1 - first]);
        if (me.Fighter is not { } f || foe.Fighter is not { } g) return;
        var there = Standing(1 - first, foe);
        var way = new Vector3(first == 0 ? 1 : -1, 0, 0);
        for (int tries = 0; tries < 24; tries++)
        {
            var moves = f.Moves(data);
            if (moves.Count == 0) { News = $"{Name(first)} knows no attack with that weapon"; return; }
            var pick = moves[_dice.Next(moves.Count)];
            var clip = new ClipRef(pick.Name, pick.AnimName);
            if (f.Known(data, clip) is not { } def || def.Clip.Length is < 0.4f or > 3.5f || f.Reach(def, me.Yaw) is not { } reach) continue;
            float far = Vector3.Dot(reach.Point, way);
            if (far is < 11 or > 40 || MathF.Abs(reach.Point.Z) > 5 || reach.Point.Y is < 4 or > 20) continue;
            var spot = there - reach.Point with { Y = 0 };
            // Nobody ends up inside the other.
            var carried = Vector3.TransformNormal(f.Root(def, def.Clip.Length) - f.Root(def, 0), CharacterRigs.Placement(f.Setup, Vector3.Zero, me.Yaw, 1));
            if (Vector3.Dot(there - spot - carried, way) < 9) continue;
            float start = Time + 0.35f + (float)_dice.NextDouble() * 0.4f + Math.Min(Vector3.Distance(spot, Standing(first, me)) / 30f, 1.2f);
            Lanes[first].Add(new Block(clip, start, def.Clip.Length) { Place = spot });
            var guards = g.Guards(data);
            if (guards.Count > 0 && _dice.NextDouble() < 0.4 && g.Known(data, guards[_dice.Next(guards.Count)]) is { } guard && (g.Root(guard, guard.Clip.Length) - g.Root(guard, 0)).Length() < 3)
            {
                float hold = Math.Max(0.7f, guard.Clip.Length);
                Lanes[1 - first].Add(new Block(new ClipRef(guard.Clip.Name, guard.Clip.Name), Math.Max(Time + 0.05f, start + reach.Time - 0.35f), hold) { Guards = true });
            }
            return;
        }
    }

    /// <summary>Where a fighter stands once its lane is over.</summary>
    Vector3 Standing(int lane, Stage s)
    {
        if (s.Fighter is not { } f) return _base[lane];
        var turn = CharacterRigs.Placement(f.Setup, Vector3.Zero, s.Yaw, 1);
        var at = _base[lane];
        foreach (var b in Lanes[lane])
        {
            if (b.Place is { } p) at = p;
            if (f.Known(data, b.Clip) is { } d) at += Vector3.TransformNormal(f.Root(d, d.Clip.Length) - f.Root(d, 0), turn) with { Y = 0 };
        }
        return at;
    }
}
