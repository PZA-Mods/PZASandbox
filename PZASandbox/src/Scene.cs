// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// A sequence as a file: who the fighters are, the clips on their lanes (to open and change again), and the same thing worked out for a player:
// which clip runs at which of its seconds and how strongly, and where each fighter stands. Names and numbers only; nothing of the game is copied.

using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meitou.Data;
using Meitou.Data.Characters;

namespace PZA.Sandbox;

/// <summary>A saved sequence. The units are the game's: ten to a metre, seconds, turns in radians.</summary>
public sealed class SceneFile
{
    public const string Kind = "PZA scene", Extension = ".scene.json";
    public string Format { get; set; } = Kind;
    public int Version { get; set; } = 1;
    public string Name { get; set; } = "";
    /// <summary>Seconds; then it starts again.</summary>
    public float Length { get; set; }
    /// <summary>The mods and loose files it needs beside the game itself; empty: vanilla.</summary>
    public List<string> Needs { get; set; } = [];
    public List<SceneFighter> Fighters { get; set; } = [];
    /// <summary>The title screen location it is staged at; null: anywhere.</summary>
    public ScenePlace? Place { get; set; }
    public List<SceneHit> Hits { get; set; } = [];
    /// <summary>Everybody else, and the things that stand about; null: nobody.</summary>
    public List<SceneExtra>? Extras { get; set; }
    public List<SceneProp>? Props { get; set; }
    /// <summary>The extras worked out for a player.</summary>
    public List<SceneActor>? Cast { get; set; }
    /// <summary>Only the others are to be seen.</summary>
    public bool? NoFighters { get; set; }
    /// <summary>Every blow has its answer on the lanes; no ragdoll is meant to join in.</summary>
    public bool Written { get; set; }

    static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string Text()
    {
        // Each key on a line of its own, not each number.
        string s = JsonSerializer.Serialize(this, s_json).Replace("\r\n", "\n");
        return System.Text.RegularExpressions.Regex.Replace(s, @"\[\s+(-?[\d.eE+-]+(?:,\s+-?[\d.eE+-]+)*)\s+\]", m => "[" + System.Text.RegularExpressions.Regex.Replace(m.Groups[1].Value, @",\s+", ", ") + "]") + "\n";
    }

    public static SceneFile Read(string path)
    {
        SceneFile? s;
        try { s = JsonSerializer.Deserialize<SceneFile>(File.ReadAllText(path), s_json); }
        catch (JsonException e) { throw new InvalidDataException($"{Path.GetFileName(path)} is not a scene: {e.Message}"); }
        if (s is null || s.Format != Kind || s.Fighters is not { Count: 1 or 2 }) throw new InvalidDataException($"{Path.GetFileName(path)} is not a scene of the sandbox");
        if (s.Version > 1) throw new InvalidDataException($"{Path.GetFileName(path)} was made by a newer sandbox");
        foreach (var b in s.Fighters.SelectMany(f => f?.Blocks ?? throw new InvalidDataException("a fighter has no lane")))
            if (b is null || string.IsNullOrEmpty(b.Clip) || !float.IsFinite(b.Start + b.Length) || b.Start < 0 || b.Length <= 0 || b.Start + b.Length > 3600 || b.Place is { Length: not 2 }) throw new InvalidDataException("a clip on a lane does not read");
        foreach (var x in s.Extras ?? [])
            if (x is null || string.IsNullOrEmpty(x.Record) || x.Path is not { Count: > 0 and < 200 } || x.Path.Any(k => k is not { Length: 3 or 4 } || k.Any(v => !float.IsFinite(v)) || k[0] is < 0 or > 3600)
                || x.Path.Zip(x.Path.Skip(1)).Any(p => p.Second[0] < p.First[0])) throw new InvalidDataException("somebody's way through the scene does not read");
        foreach (var x in s.Props ?? []) if (x is null || string.IsNullOrEmpty(x.Mesh) || x.At is not { Length: 3 } || x.At.Any(v => !float.IsFinite(v)) || !(x.Size is > 0 and < 1000)) throw new InvalidDataException("a prop does not read");
        if (s.Extras is { Count: > 24 } || s.Props is { Count: > 100 }) throw new InvalidDataException("that is more than the sandbox can show: 24 extras, 100 props");
        return s;
    }
}

/// <summary>Where a scene stands: a title screen view by its camera code, and the scene's middle there.</summary>
public sealed class ScenePlace
{
    public string Name { get; set; } = "";
    public string Camera { get; set; } = "";
    public float? Hour { get; set; }
    public string? Weather { get; set; }
    /// <summary>The middle in the world, x and z, and how far the scene is turned there (radians).</summary>
    public float[] At { get; set; } = [];
    public float Turn { get; set; }
    /// <summary>The middle's height in the world: what every height of the scene is counted from.</summary>
    public float? Height { get; set; }
    /// <summary>The middle is on a building's floor.</summary>
    public bool? Raised { get; set; }
    /// <summary>Where the title's wanderer stands in the world when a building's floor is under him; null: on the title's own rock.</summary>
    public float[]? Wanderer { get; set; }
    /// <summary>Which way he looks there, radians in the world (0: +Z), when the player put him there; null: as the title turns him.</summary>
    public float? WandererYaw { get; set; }
    /// <summary>The title's rock came with him.</summary>
    public bool? WandererRock { get; set; }
    /// <summary>Where that is in a 16:9 picture, 0..1 from its top left.</summary>
    public float[] Screen { get; set; } = [];
}

public sealed class SceneFighter
{
    public string Name { get; set; } = "";
    /// <summary>The choices in the sandbox.</summary>
    public Person Person { get; set; } = new();
    public bool Best { get; set; } = true;
    /// <summary>The record it is made from, its race and what it wears and holds, by record id.</summary>
    public string Record { get; set; } = "";
    public string Race { get; set; } = "";
    public List<SceneItem> Wears { get; set; } = [];
    public SceneItem? Backpack { get; set; }
    public List<SceneWeapon> Weapons { get; set; } = [];
    public float Yaw { get; set; }
    /// <summary>The weapon is in the hand.</summary>
    public bool Drawn { get; set; } = true;
    /// <summary>Second, right, forward: beside the middle of the scene. In between: a straight line.</summary>
    public List<float[]> Path { get; set; } = [];
    /// <summary>Second, height over the middle, nothing; null: on the ground.</summary>
    public List<float[]>? Heights { get; set; }
    public List<SceneLayer> Layers { get; set; } = [];
    public List<SceneBlock> Blocks { get; set; } = [];
}

public sealed class SceneItem { public string Id { get; set; } = ""; public int Quality { get; set; } public string? Material { get; set; } public string? Colour { get; set; } }
public sealed class SceneWeapon { public string Id { get; set; } = ""; public string? Maker { get; set; } public string? Model { get; set; } public int Level { get; set; } public string Section { get; set; } = "hip"; }
/// <summary>A clip that runs for a while. Keys: the scene's second, the clip's second, how strong. A looping clip's second goes on past its end.</summary>
public sealed class SceneLayer { public string Clip { get; set; } = ""; /* the clip's own seconds, to tell when a mod has put another in its place */ public float Length { get; set; } public bool Loops { get; set; } public List<float[]> Keys { get; set; } = []; }
public sealed class SceneBlock { public string Clip { get; set; } = ""; public string? Label { get; set; } public string? File { get; set; } public float Start { get; set; } public float Length { get; set; } public float Rate { get; set; } = 1; public float[]? Place { get; set; } public bool Guards { get; set; } public bool Hurt { get; set; } }
/// <summary>A blow that lands: the second, on which fighter, how much blood it adds (0..1) and the way it flies, right and forward.</summary>
public sealed class SceneHit { public float Time { get; set; } public int On { get; set; } public float Blood { get; set; } public float[] Way { get; set; } = []; }

public sealed partial class Show
{
    /// <summary>Writes the lanes down. <paramref name="source"/>: where a lane's clip comes from.</summary>
    public SceneFile Save(Stage[] stages, Person[] people, bool best, string name, Func<int, ClipRef, string> source, out float apart, List<string>? jolts = null)
    {
        const float Step = 1 / 60f;
        Settle(stages);
        var file = new SceneFile { Name = name, Length = MathF.Round(Length, 3), Written = Written };
        var middle = (_base[0] + (stages.Length > 1 ? _base[1] : _base[0])) / 2;
        var needs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        void Need(string id) { if (GameData.SourceOf(id) is var from && from != GameData.Vanilla) needs.Add(from); }
        (float time, apart) = (Time, 0);
        for (int i = 0; i < stages.Length; i++)
        {
            var s = stages[i];
            if (s.Fighter is not { } f || f.Look.Loadout is not { } l) throw new InvalidDataException("the fighter is not dressed yet");
            var p = new SceneFighter
            {
                Name = (l.Character ?? l.Race).ShownName(), Person = people[i], Best = best, Record = (f.Spec.Outfit ?? f.Spec.Race ?? l.Race).StringId, Race = l.Race.StringId, Yaw = MathF.Round(s.Yaw, 4), Drawn = s.WeaponDrawn,
                Wears = [.. l.Clothing.Select(Item)], Backpack = l.Backpack is { } b ? Item(b) : null,
                Weapons = [.. l.Weapons.Select(w => new SceneWeapon { Id = w.Weapon.StringId, Maker = w.Manufacturer?.StringId, Model = w.Model?.StringId, Level = w.Level, Section = w.Section })],
                Blocks = [.. Lanes[i].Select(x => new SceneBlock { Clip = x.Clip.Name, Label = x.Clip.Label == x.Clip.Name ? null : x.Clip.Label, File = x.Clip.File, Start = R(x.Start), Length = R(x.Length), Rate = R(x.Rate), Guards = x.Guards, Hurt = x.Hurt, Place = x.Place is { } at ? [R(at.X - middle.X), R(at.Z - middle.Z)] : null })],
            };
            Need(p.Record); Need(p.Race);
            foreach (var w in p.Wears) Need(w.Id);
            foreach (var w in p.Weapons) { Need(w.Id); if (w.Maker is { } m) Need(m); if (w.Model is { } o) Need(o); }
            foreach (var x in Lanes[i]) if ((x.Clip.File is { } loose ? Path.GetFileName(loose) : source(i, x.Clip)) is var from && from != GameData.Vanilla) needs.Add(from.Length > 0 ? from : x.Clip.Name);

            // Every 1/60 s: the layers the stage would show, by their names.
            var path = new List<float[]>();
            var open = new Dictionary<(string, bool, int), SceneLayer>();
            var last = new Dictionary<(string, bool, int), float>();
            int count = (int)MathF.Ceiling(Length / Step);
            Vector3 wasHip = default, wasSpeed = default;
            var (mine, theirs) = (f.Rig.Rent(), f.Rig.Rent());
            for (int k = 0; k <= count; k++)
            {
                float t = Math.Min(k * Step, Length);
                Time = t;
                Place(s, i);
                path.Add([t, s.Position.X - middle.X, s.Position.Z - middle.Z]);
                var now = new List<(string Name, float Length, float Time, float Weight, bool Loops, int Twin)>();
                foreach (var x in s.LayersAt(t))
                {
                    if (f.Setup.Fixed.Any(q => ReferenceEquals(q.Item1, x.Def))) continue;   // the game holds those by itself
                    float at = x.Time;
                    // What goes round and round comes out even at the end of the scene.
                    if (x.Loops && x.Def.Clip.Length > Fighter.HeldPose) at = t * MathF.Max(1, MathF.Round(Length / x.Def.Clip.Length)) * x.Def.Clip.Length / Length;
                    // One clip twice at the same second is one clip twice as strong; at two different seconds it is two.
                    int same = now.FindIndex(n => n.Name == x.Def.Clip.Name && n.Loops == x.Loops && MathF.Abs(n.Time - at) < 0.0001f);
                    if (same >= 0) now[same] = now[same] with { Weight = now[same].Weight + x.Weight };
                    else now.Add((x.Def.Clip.Name, x.Def.Clip.Length, at, x.Weight, x.Loops, now.Count(n => n.Name == x.Def.Clip.Name && n.Loops == x.Loops)));
                }
                foreach (var key in open.Keys.Where(o => !now.Any(n => (n.Name, n.Loops, n.Twin) == o)).ToList()) open.Remove(key);
                foreach (var n in now)
                {
                    var key = (n.Name, n.Loops, n.Twin);
                    if (open.TryGetValue(key, out var layer) && !n.Loops && n.Time < last[key] - 0.001f) open.Remove(key);
                    if (!open.TryGetValue(key, out layer)) p.Layers.Add(open[key] = layer = new SceneLayer { Clip = n.Name, Length = R(n.Length), Loops = n.Loops });
                    layer.Keys.Add([t, n.Time, n.Weight]);
                    last[key] = n.Time;
                }
                if (jolts is not null)
                {
                    mine.PoseDerived(f.Setup.Shape, s.LayersAt(t), overrides: null, pitch: (0f, 0f));
                    var hip = s.Position + Vector3.TransformNormal(mine.DerivedPosition[f.Rig.Handle("Bip01 Pelvis") ?? 0], CharacterRigs.Placement(f.Setup, Vector3.Zero, s.Yaw, 1));
                    var speed = (hip - wasHip) / Step;
                    if (k > 1 && k < count && Vector3.Distance(speed, wasSpeed) > 60) jolts.Add($"{p.Name} {t:0.00} s: the hips go from {wasSpeed.Length():0} to {speed.Length():0} a second in one picture");
                    (wasHip, wasSpeed) = (hip, speed);
                }
                if (k % 6 != 0) continue;
                // The same moment by names alone, as a player poses it.
                mine.PoseDerived(f.Setup.Shape, s.LayersAt(t), overrides: null, pitch: (0f, 0f));
                var plain = new List<ActiveLayer>();
                foreach (var x in s.LayersAt(t)) plain.Add(f.Setup.Fixed.Any(q => ReferenceEquals(q.Item1, x.Def)) ? x : f.Plain(x.Def.Clip.Name) is { } d ? x with { Def = d } : x with { Weight = 0 });
                theirs.PoseDerived(f.Setup.Shape, plain.ToArray(), overrides: null, pitch: (0f, 0f));
                for (int h = 0; h < mine.DerivedPosition.Length; h++) apart = Math.Max(apart, Vector3.Distance(mine.DerivedPosition[h], theirs.DerivedPosition[h]));
            }
            f.Rig.Return(mine); f.Rig.Return(theirs);
            p.Path = Fewer(path, 0.02f);
            foreach (var layer in p.Layers)
            {
                var end = layer.Keys[^1];
                layer.Keys = Fewer(layer.Keys, 0.004f);
                // It is there until the next picture, not only up to its last one.
                if (end[0] < Length - 0.001f) layer.Keys.Add([R(end[0] + Step), layer.Keys[^1][1], layer.Keys[^1][2]]);
            }
            file.Fighters.Add(p);
        }
        for (int i = 0; i < stages.Length; i++)
            foreach (var b in Lanes[i].Where(b => b.Hurt))
            {
                Time = b.Start + 0.05f;
                for (int k = 0; k < stages.Length; k++) Place(stages[k], k);
                var way = stages.Length > 1 ? stages[i].Position - stages[1 - i].Position : Vector3.UnitZ;
                way = way with { Y = 0 } is var flat && flat.Length() > 0.01f ? Vector3.Normalize(flat) : Vector3.UnitX;
                file.Hits.Add(new SceneHit { Time = R(Time), On = i, Blood = BloodOfAHit, Way = [R(way.X), R(way.Z)] });
            }
        file.Hits.Sort((a, b) => a.Time.CompareTo(b.Time));
        file.Needs = [.. needs];
        Seek(time, stages);
        return file;

        static float R(float x) => MathF.Round(x, 3);
        static SceneItem Item(LoadoutItem x) => new() { Id = x.Record.StringId, Quality = x.Quality, Material = x.Material?.StringId, Colour = x.Colour?.StringId };
    }

    /// <summary>Leaves out the keys a straight line between the others gives anyway.</summary>
    internal static List<float[]> Fewer(List<float[]> keys, float off)
    {
        if (keys.Count < 3) return [.. keys.Select(Round)];
        var keep = new bool[keys.Count];
        keep[0] = keep[^1] = true;
        var todo = new Stack<(int, int)>([(0, keys.Count - 1)]);
        while (todo.TryPop(out var span))
        {
            var (a, b) = span;
            (int at, float most) = (-1, off);
            for (int i = a + 1; i < b; i++)
            {
                float u = (keys[i][0] - keys[a][0]) / (keys[b][0] - keys[a][0]);
                for (int c = 1; c < keys[i].Length; c++) if (MathF.Abs(keys[a][c] + (keys[b][c] - keys[a][c]) * u - keys[i][c]) is var d && d > most) (at, most) = (i, d);
            }
            if (at < 0) continue;
            keep[at] = true;
            todo.Push((a, at)); todo.Push((at, b));
        }
        return [.. keys.Where((_, i) => keep[i]).Select(Round)];
        static float[] Round(float[] k) => [.. k.Select(x => MathF.Round(x, 4))];
    }

    /// <summary>Puts a file's clips on the lanes. Gives the clips a fighter does not have.</summary>
    public List<string> Open(SceneFile file, Stage[] stages)
    {
        Clear(stages);
        Line(stages);
        var middle = (_base[0] + (stages.Length > 1 ? _base[1] : _base[0])) / 2;
        var gone = new List<string>();
        for (int i = 0; i < stages.Length && i < file.Fighters.Count; i++)
            foreach (var b in file.Fighters[i].Blocks.OrderBy(b => b.Start))
            {
                var clip = new ClipRef(b.Label ?? b.Clip, b.Clip, b.File);
                if (stages[i].Fighter is not { } f || f.Known(data, clip) is null) { gone.Add(b.Clip); continue; }
                Lanes[i].Add(new Block(clip, b.Start, b.Length) { Rate = float.IsFinite(b.Rate) && b.Rate is > 0.05f and < 20 ? b.Rate : 1, Guards = b.Guards, Hurt = b.Hurt, Place = b.Place is { } p ? middle + new Vector3(p[0], 0, p[1]) : null });
            }
        Written = file.Written;
        Settle(stages);
        return gone;
    }
}
