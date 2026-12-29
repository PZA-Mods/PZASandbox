// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Every location has its own scene: who belongs there comes by itself, and what was made there is there again when one comes back.

using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.World;

namespace PZA.Sandbox;

public sealed partial class MainForm
{
    /// <summary>A scene that waits in its location.</summary>
    sealed record Kept(Snap Now, List<Snap> Undo, Show.Kept Lanes, bool Fighters);
    readonly Dictionary<string, Kept> _kept = [];
    /// <summary>The location whose own people have come (or that needs none).</summary>
    string? _settled;
    string Here => _camera.Place?.Place.Name ?? Studio;

    Kept? Keep() => Here == Studio || _settled == Here || _cast.Count + _props.Count > 0 || _show.LastEnd > 0 ? new(Now(""), [.. _undo], _show.Keep(), _fightersOn.Checked) : null;

    /// <summary>The window has gone from one place to another: the scene of the one waits there, the scene of the other is back.</summary>
    /// <returns>Whether there was one.</returns>
    bool Swap(string from, Kept? left)
    {
        if (left is null) _kept.Remove(from); else _kept[from] = left;
        _asleep.Remove(from);
        _lately.Remove(from);
        if (left is not null) _lately.Add(from);
        _undo.Clear(); _redo.Clear();
        SetCast([], []);
        _kept.TryGetValue(Here, out var mine);
        if (mine is null && _asleep.Remove(Here, out var slept)) _kept[Here] = mine = Woken(slept);
        ToSleep();
        // A fight that was made in the studio may be taken to a location; one that was made in a location stays there.
        bool takes = from == Studio && mine is null or { Lanes.Any: false } && left?.Lanes.Any is true;
        if (!takes) _show.Bring(mine?.Lanes, _all);
        _settled = mine is null ? null : Here;
        if (mine is not null)
        {
            _undo.AddRange(mine.Undo);
            Bring(mine.Now);
            _sel = [];
        }
        _fightersOn.Set(Here == Studio || (takes || mine is null ? _show.LastEnd > 0 : mine.Fighters));
        CastChanged();
        _show.Seek(0, Stages);
        _news.Text = "";
        return mine is not null;
    }

    // ---- Memory: only the last few locations keep their people's models; the others keep what they were and where, and are made again ----------

    /// <summary>A scene put away without its models: who and what was there, and where.</summary>
    sealed record Asleep(Kept Shell, List<SceneExtra> Cast, List<SceneProp> Props);
    readonly Dictionary<string, Asleep> _asleep = [];
    /// <summary>The locations with a scene, the one left last at the end.</summary>
    readonly List<string> _lately = [];
    const int KeptAwake = 2;

    void ToSleep()
    {
        bool any = false;
        foreach (var name in _lately.Take(Math.Max(0, _lately.Count - KeptAwake)).Where(n => n != Here && n != Studio).ToList())
        {
            if (!_kept.Remove(name, out var k)) continue;
            _asleep[name] = new(k with { Now = k.Now with { Cast = [], Props = [] }, Undo = [] }, [.. k.Now.Cast.Select(c => c.What)], [.. k.Now.Props.Select(p => p.What)]);
            any = true;
        }
        Tidy(any);
    }

    /// <summary>
    /// Gives memory back once the program holds a lot of it. Models and photographs are large blocks; the room an old one leaves is not given back by
    /// itself for a long time, and a window left open for an hour of dressing and travelling grew to several GB.
    /// </summary>
    void Tidy(bool now = false)
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        if (!now && me.PrivateMemorySize64 < 2500L << 20) return;
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect();
    }

    Kept Woken(Asleep a)
    {
        var cast = new List<(SceneExtra What, Fighter Look)>();
        var props = new List<(Prop Thing, SceneProp What)>();
        foreach (var what in a.Cast)
            try { cast.Add((what, Extra.Build(_data, what))); } catch (Exception e) when (GameData.BadFile(e)) { }
        foreach (var what in a.Props)
            try { props.Add((Prop.Build(_data, what), what)); } catch (Exception e) when (GameData.BadFile(e)) { }
        return a.Shell with { Now = a.Shell.Now with { Cast = cast, Props = props } };
    }

    /// <summary>The location as it was at first: its own people, and nothing else.</summary>
    public async Task StartOver(bool wait = false)
    {
        if (_camera.Place is not { } here) { Say("Pick a Location first: this brings back who belongs there"); return; }
        if (_cast.Count + _props.Count > 0) Mark("starting over");
        SetCast([], []);
        _settled = null;
        Say("Everybody who belongs here is coming. Ctrl+Z brings the others back");
        await BringMobs(here.Place, wait);
    }

    /// <summary>One who comes with a location, before he is there.</summary>
    sealed record Comer(TitlePlace.Mob Of, int Number, SceneExtra What, Fighter Look) { public Extra? Is; }

    /// <summary>Whoever belongs to the location comes, when its scene has not been touched yet.</summary>
    public async Task BringMobs(TitlePlace place, bool wait = false)
    {
        if (_settled == place.Name || _cast.Count + _props.Count > 0) return;
        if (place.Mobs is not { Count: > 0 } mobs) { _settled = place.Name; return; }
        try
        {
            List<Comer> Make()
            {
                var list = new List<Comer>();
                int k = 0, all = mobs.Sum(m => m.Count);
                foreach (var m in mobs)
                    for (int i = 0; i < m.Count; i++, k++)
                    {
                        var names = m.Creature.Split('|');
                        string name = names[i % names.Length];
                        if ((_data.Db.OfType(FcsRecordType.AnimalCharacter).FirstOrDefault(r => r.BaseName == name) ?? _data.Db.OfType(FcsRecordType.Character).FirstOrDefault(r => r.BaseName == name)) is not { } record) continue;
                        float right = ((k + 0.5f) / all - 0.5f) * 130, back = -45 - k * 37 % 50;
                        var what = new SceneExtra { Record = record.StringId, Name = record.ShownName(), Seed = 1 + k, Path = [[0, MathF.Round(right), back]], Facing = k * 97 % 180 - 90, Clip = null };
                        var look = Extra.Build(_data, what);
                        what.Clip = m.Clip?.Split('|') is { } clips && clips[(i + (m.Kind == "brawl" ? 1 : 0)) % clips.Length] is var c && !c.Contains('+') && look.Plain(c) is not null ? c : null;
                        list.Add(new(m, i, what, look));
                    }
                return list;
            }
            var made = wait ? Make() : await Task.Run(Make);
            var floors = wait ? Floors.Of(_data, place).GetAwaiter().GetResult() : await Floors.Of(_data, place);
            if (IsDisposed || _camera.Place?.Place != place || _settled == place.Name || _cast.Count + _props.Count > 0) return;
            foreach (var c in made)
            {
                // Round the scene until it stands on dry ground.
                var at = c.What.Path[0];
                for (int turn = 0; turn < 11 && !(_stage.GroundUnder(new(at[1], 1000, at[2])) + _camera.Place!.Origin.Y > WorldWater.Height); turn++)
                    (at[1], at[2]) = (at[1] * 0.866f - at[2] * 0.5f, at[1] * 0.5f + at[2] * 0.866f);
                AddToCast(c.What, c.Look);
                c.Is = _cast[^1];
            }
            Lay(made, floors);
            _settled = place.Name;
            CastChanged();
            _show.Seek(0, Stages);
            if (!_playing && !_quiet) TogglePlay();
            Say($"{place.Name}: {string.Join(", ", made.GroupBy(x => x.What.Name).Select(g => $"{g.Count()} {g.Key}"))}. Drag: move them. Drag beside them: a box to choose several. Right-drag: turn. Delete: remove");
        }
        catch (Exception e) when (GameData.BadFile(e)) { Say("Its creatures did not come: " + e.Message); }
    }

    // ---- What they do there -------------------------------------------------------------------------------------------------------------

    /// <summary>Everybody to where he can be seen, those who belong together beside each other, and those who go somewhere on their way.</summary>
    void Lay(List<Comer> all, Floors? floors)
    {
        // Who stands beside somebody else follows him; who runs across has no place of his own.
        Comer? Leader(Comer c) => c.Of.Kind switch
        {
            "chat" when c.Number % 2 == 1 => all.FirstOrDefault(o => o.Of == c.Of && o.Number == c.Number - 1),
            "brawl" when c.Of.Side == "b" => all.FirstOrDefault(o => o.Of is { Kind: "brawl", Side: "a" } && o.Number == c.Number),
            "feeding" => all.FirstOrDefault(o => o.Of.Kind == "corpse"),
            _ => null,
        };
        if (floors is not null) OutOfHiding(floors, x => all.First(c => c.Is == x) is var c && (Leader(c) is not null || c.Of.Move == "cross"));
        foreach (var c in all)
        {
            if (Leader(c) is not { } first) continue;
            var by = c.Of.Kind == "feeding" ? Vector3.Transform(new Vector3(0, 0, -(c.Of.Radius ?? 17)), Quaternion.CreateFromAxisAngle(Vector3.UnitY, (c.Number - 1) * 1.3f))
                : new Vector3(c.Of.Kind == "brawl" ? 13 : 10, 0, 0);
            c.What.Path = [Beside(first.What.Path[0], ref by)];
            (float to, float back) = (MathF.Atan2(-by.X, -by.Z) * 180 / MathF.PI, MathF.Atan2(by.X, by.Z) * 180 / MathF.PI);
            c.What.Facing = MathF.Round(to);
            if (c.Of.Kind != "feeding") first.What.Facing = MathF.Round(back);
        }
        foreach (var group in all.Where(c => c.Of.Move is not null).GroupBy(c => c.Of))
            switch (group.Key.Move)
            {
                case "cross": Cross([.. group], group.Key, floors); break;
                case "wander": foreach (var c in group) Wander(c); break;
                case "comego": foreach (var c in group) ComeAndGo(c); break;
            }
        foreach (var c in all) c.Is!.Restart();
    }

    float HeightOf(float[] k) => k.Length > 3 ? k[3] : Extra.Ground(_stage, new(k[1], 0, k[2]));
    bool Dry(float[] k) => k.Length > 3 || _camera.Place is { } view && HeightOf(k) + view.Origin.Y > WorldWater.Height + 1;

    /// <summary>A place beside another at about its height; on the other side when that is a drop, a wall or water.</summary>
    float[] Beside(float[] at, ref Vector3 by)
    {
        float y = HeightOf(at);
        foreach (var way in new[] { by, -by, new Vector3(by.Z, 0, by.X), new Vector3(-by.Z, 0, -by.X) })
            if (Moved(at, way, default) is var k && MathF.Abs(HeightOf(k) - y) < 5 && Dry(k)) { by = way; return k; }
        return Moved(at, by, default);
    }

    /// <summary>A few steps, a while, and back.</summary>
    void Wander(Comer c)
    {
        var from = c.What.Path[0];
        float far = c.Of.Radius ?? 30, pace = (c.Of.Speed ?? 16) * (0.85f + c.Number % 3 * 0.1f), y = HeightOf(from);
        for (int k = 0; k < 8; k++)
        {
            float a = (c.What.Seed * 3 + k) * MathF.Tau / 8;
            var by = new Vector3(MathF.Sin(a), 0, MathF.Cos(a)) * far;
            // All the way at about one height: no wall to climb and no edge to fall from.
            if (Enumerable.Range(1, 5).Any(i => Moved(from, by * i / 5, default) is var step && (MathF.Abs(HeightOf(step) - y) > 6 || step.Length != from.Length || !Dry(step)))) continue;
            var to = Moved(from, by, default);
            if (Hides(to)) continue;
            float t = 0.6f + c.Number * 1.7f, walk = far / pace;
            c.What.Path = [from, At(from, t), At(to, t + walk), At(to, t + walk + 2.5f), At(from, t + walk * 2 + 2.5f)];
            c.What.Facing = MathF.Round(a * 180 / MathF.PI % 360 > 180 ? a * 180 / MathF.PI % 360 - 360 : a * 180 / MathF.PI % 360);
            return;
        }
    }
    static float[] At(float[] k, float t) => [R(t), .. k[1..]];

    /// <summary>From beside the picture to his place, a while there, and off again.</summary>
    void ComeAndGo(Comer c)
    {
        var stop = c.What.Path[0];
        if (stop.Length > 3 || _camera.Place is not { } view) return;     // up on a floor: there is no way out of the picture
        float half = HalfWide(view, view.Eye.Z - stop[2], HeightOf(stop));
        float[] outside = [0, R(view.Eye.X + half), stop[2]];
        float far = MathF.Abs(outside[1] - stop[1]), pace = MathF.Max((c.Of.Speed ?? 16) * (0.95f + c.Number * 0.12f), MathF.Min(far / 9, 45)), walk = far / pace, t = 1 + c.What.Seed % 5 * 1.9f, stay = c.Of.Pause ?? 5;
        c.What.Path = [outside, At(outside, t), At(stop, t + walk), At(stop, t + walk + stay), At(outside, t + walk * 2 + stay)];
        c.What.Facing = null;
    }

    /// <summary>Half the picture's width, and some more, at a distance ahead.</summary>
    static float HalfWide(PlaceView view, float ahead, float height)
    {
        var flat = new Vector2(view.Forward.X, view.Forward.Z).Length();
        float deep = ahead * flat + (height - view.Eye.Y) * view.Forward.Y;
        return MathF.Max(20, deep) * MathF.Tan(KenshiCamera.FieldOfView / 2) * 16 / 9 * 1.2f;
    }

    /// <summary>Nothing of a building and no hill between the eye and somebody there.</summary>
    bool Hides(float[] k)
    {
        if (_camera.Place is not { } view) return false;
        var to = new Vector3(k[1], HeightOf(k) + 11, k[2]);
        if (!float.IsFinite(to.Y) || Behind(to with { Y = to.Y - 11 })) return true;
        if (Floors.Now(view.Place) is { } floors && !floors.Free(view.ToWorld(view.Eye), view.ToWorld(to))) return true;
        for (int i = 4; i < 38; i++)
            if (Vector3.Lerp(view.Eye, to, i / 40f) is var p && _stage.GroundUnder(p) is var y && float.IsFinite(y) && y > p.Y + 0.5f) return true;
        return false;
    }

    /// <summary>On the title screen somebody there shows from head to foot, clear of its lower edge.</summary>
    bool InFrame(Vector3 feet)
    {
        if (_camera.Place is not { } view) return false;
        var c = Vector4.Transform(new Vector4(feet, 1), view.ViewProjection(16f / 9));
        return c.W > 1 && c.Y / c.W is > -0.84f and < 0.8f;
    }

    /// <summary>A pack runs through the whole picture, where the most of its way is to be seen.</summary>
    void Cross(List<Comer> pack, TitlePlace.Mob of, Floors? floors)
    {
        if (_camera.Place is not { } view) return;
        float first = of.Far ?? 260;
        (float Seen, float Z, float Half) best = (-1, 0, 0);
        foreach (float far in new[] { first, first * 1.15f, first * 0.85f, first * 1.3f, first * 0.7f, first * 0.55f, first * 1.6f, first * 2f, first * 2.5f })
        {
            float z = view.Eye.Z - far, y = Extra.Ground(_stage, new(view.Eye.X, 0, z)), half = HalfWide(view, far, float.IsFinite(y) ? y : 0);
            int seen = 0;
            for (int i = 0; i < 13; i++)
            {
                var p = new Vector3(view.Eye.X + half / 1.2f * (i - 6) / 6.5f, 0, z);
                if (float.IsFinite(_stage.GroundUnder(p with { Y = 1000 })) && Dry([0, p.X, p.Z]) && InFrame(p with { Y = Extra.Ground(_stage, p) }) && !Hides([0, p.X, p.Z])) seen++;
            }
            if (seen > best.Seen) best = (seen, z, half);
            if (seen >= 11) break;
        }
        if (best.Seen < 11 && LongestRun(view, first) is { } way)
        {
            // Broken ground: along what is to be seen of it instead.
            foreach (var c in pack)
            {
                float pace = (of.Speed ?? 48) * (0.92f + c.Number * 37 % 5 * 0.04f), t = c.Number * 0.8f + c.Number * 13 % 4 * 0.2f;
                var aside = new Vector3(0, 0, c.Number * 29 % 5 * 3 - 6);
                List<float[]> path = [Moved(way[0], aside, default)];
                if (t > 0) path.Add(At(path[0], t));
                for (int i = 1; i < way.Count; i++) path.Add(At(Moved(way[i], aside, default), t += Apart(way[i - 1], way[i]) / pace));
                (c.What.Path, c.What.Facing, c.What.Clip) = (path, null, null);
            }
            return;
        }
        foreach (var c in pack)
        {
            float pace = (of.Speed ?? 48) * (0.92f + c.Number * 37 % 5 * 0.04f), t = c.Number * 0.8f + c.Number * 13 % 4 * 0.2f, z = R(best.Z + c.Number * 29 % 5 * 6 - 12);
            float[] from = [0, R(view.Eye.X + best.Half), z], to = [0, R(view.Eye.X - best.Half), z];
            c.What.Path = [from, .. t > 0 ? new[] { At(from, t) } : [], At(to, t + best.Half * 2 / pace)];
            (c.What.Facing, c.What.Clip) = (null, null);
        }
    }

    static float Apart(float[] a, float[] b) => new Vector2(a[1] - b[1], a[2] - b[2]).Length();

    /// <summary>What can be stood on at a point of the title's whole picture, with how far it is from the eye.</summary>
    (float[] Key, float Y, float Far)? OnTitle(PlaceView view, float x, float row)
    {
        float zoom = view.Zoom;
        view.Zoom = 1;
        var ray = view.Ray(x, row, 16f / 9);
        view.Zoom = zoom;
        if (SpotUnder(ray) is not { } s || !s.Floor && s.At.Y + view.Origin.Y < WorldWater.Height + 1) return null;
        return (s.Floor ? [0, R(s.At.X), R(s.At.Z), R(s.At.Y)] : [0, R(s.At.X), R(s.At.Z)], s.At.Y, Vector3.Distance(s.At, view.Eye));
    }

    (PlaceView? Of, Meitou.Data.Gameplay.Construction.ResourceNode? Rock) _cover;

    /// <summary>The wanderer's own ledge is between the eye and somebody there.</summary>
    bool Behind(Vector3 feet)
    {
        if (_camera.Place is not { } view || _fightersOn.Checked) return false;
        if (_cover.Of != view) _cover = (view, view.OnFloor is null ? Wanderer.Rock(_data, view) : null);
        var way = feet + new Vector3(0, 11, 0) - view.Eye;
        return _cover.Rock is { } rock && rock.RayHit(view.Eye, Vector3.Normalize(way)) is { } far && far < way.Length() - 5;
    }

    /// <summary>
    /// The longest way that is seen without a gap and without a gully or an edge on it, from the picture's right to its left; where it begins or ends inside
    /// the picture it goes on until something hides who runs there. Null: there is none.
    /// </summary>
    List<float[]>? LongestRun(PlaceView view, float wanted)
    {
        const int Steps = 32, Rows = 26;
        var on = new ((float[] Key, float Y, float Far) At, bool Is)[Steps + 1, Rows];
        for (int i = 0; i <= Steps; i++)
            for (int r = 0; r < Rows; r++)
                if (OnTitle(view, 1.07f - i * 1.14f / Steps, 0.5f + r * 0.0175f) is { Far: > 65 and < 1500 } p && !Hides(p.Key)) on[i, r] = (p, true);

        var found = new List<(float Worth, List<float[]> Way, bool FromEdge, bool ToEdge)>();
        for (int right = 0; right < Rows; right++)
            for (int left = Math.Max(0, right - 7); left < Math.Min(Rows, right + 8); left++)
            {
                var way = new List<float[]>();
                float sum = 0;
                int began = 0;
                (float Y, float Far) last = default;
                void Done(int end)
                {
                    if (way.Count > 5) found.Add((way.Count * MathF.Pow(Math.Clamp(wanted / (sum / way.Count), 0.05f, 1), 1.4f), way, began == 0, end > Steps));
                    (way, sum) = ([], 0);
                }
                for (int i = 0; i <= Steps; i++)
                {
                    var (p, there) = on[i, (int)MathF.Round(right + (left - right) * i / (float)Steps)];
                    if (way.Count > 0 && (!there || MathF.Abs(p.Y - last.Y) > MathF.Max(6, Apart(way[^1], p.Key) * 0.7f) || MathF.Max(p.Far, last.Far) / MathF.Min(p.Far, last.Far) > 1.3f)) Done(i);
                    if (!there) continue;
                    if (way.Count == 0) began = i;
                    way.Add(p.Key);
                    sum += p.Far;
                    last = (p.Y, p.Far);
                }
                Done(Steps + 1);
            }
        foreach (var (_, way, fromEdge, toEdge) in found.OrderByDescending(f => f.Worth).Take(60))
        {
            if (!fromEdge) { way.Reverse(); if (!Vanish(way)) continue; way.Reverse(); }
            if (toEdge || Vanish(way)) return way;
        }
        return null;

        bool Vanish(List<float[]> way)
        {
            Vector2 P(int back) => new(way[^back][1], way[^back][2]);
            var end = P(1);
            var away = Vector2.Normalize(end - new Vector2(view.Eye.X, view.Eye.Z));
            var ahead = Vector2.Normalize(end - P(4));
            foreach (float turn in new[] { 0, 0.4f, 1, -0.4f, 2 })
            {
                var more = new List<float[]> { way[^1] };
                for (int i = 0; i < 12; i++)
                {
                    var by = Vector2.Normalize(ahead + away * turn) * 14;
                    var next = Moved(more[^1], new(by.X, 0, by.Y), default);
                    if (!float.IsFinite(HeightOf(next)) || !Dry(next) || MathF.Abs(HeightOf(next) - HeightOf(more[^1])) > 16) break;
                    more.Add(next);
                    if (i < 1 || !Hides(next) || !Hides(more[^2])) continue;
                    way.AddRange(more.Skip(1));
                    return true;
                }
            }
            return false;
        }
    }

    public string Went => string.Join("; ", _cast.Where(x => x.What.Path.Count > 1).Select(x => $"{x.What.Name} {string.Join(" > ", x.What.Path.Select(k => $"{k[0]:0.0}s {k[1]:0},{k[2]:0}"))}"));
}
