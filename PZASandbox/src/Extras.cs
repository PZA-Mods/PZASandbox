// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Everybody and everything else in a scene: people and animals who stand about or go somewhere at their own times, and props.

using System.Numerics;
using System.Text.Json;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;

namespace PZA.Sandbox;

/// <summary>Someone beside the fighters, as a scene keeps it.</summary>
public sealed class SceneExtra
{
    /// <summary>The CHARACTER or ANIMAL_CHARACTER record.</summary>
    public string Record { get; set; } = "";
    public string Name { get; set; } = "";
    public int Seed { get; set; } = 1;
    /// <summary>What it plays while it stands; null: the game's own idle.</summary>
    public string? Clip { get; set; }
    /// <summary>The clip runs once and holds its end.</summary>
    public bool Once { get; set; }
    /// <summary>It is dead: it falls where it stands and stays down. A person falls as Active Ragdoll lets it fall; an animal by the game's own fall
    /// and lying clips. <see cref="Clip"/> then names a lying clip for whoever plays the scene without knowing this.</summary>
    public bool Dead { get; set; }
    /// <summary>Second, right, forward: beside the middle of the scene. In between it walks or runs, whichever the game would at that speed. One key: it stays there.
    /// A fourth number: on a building's floor, that high over the middle of the scene.</summary>
    public List<float[]> Path { get; set; } = [];
    /// <summary>Which way it looks while it stands, in degrees: 0 to the eye, 90 to the right of the picture; null: the way it came.</summary>
    public float? Facing { get; set; }
    /// <summary>An animal's age, which is its size: 1 is grown up. Nothing for people.</summary>
    public float Age { get; set; } = 1;
    /// <summary>How bloody it is, 0..1.</summary>
    public float Blood { get; set; }
}

/// <summary>A thing of the game's that stands in a scene.</summary>
public sealed class SceneProp
{
    /// <summary>A mesh file of the game, by its name.</summary>
    public string Mesh { get; set; } = "";
    /// <summary>Right, up from the ground, forward: beside the middle of the scene.</summary>
    public float[] At { get; set; } = [0, 0, 0];
    /// <summary>Degrees round the upright.</summary>
    public float Turn { get; set; }
    /// <summary>On a building's floor, that high over the middle of the scene; null: on the ground.</summary>
    public float? Level { get; set; }
    public float Size { get; set; } = 1;
    /// <summary>The middle of the mesh's own bounds, for a player that puts a mesh down by it.</summary>
    public float[]? Centre { get; set; }
}

/// <summary>The same person or animal worked out for a player, as <see cref="SceneFighter"/> is: nothing is left to choose.</summary>
public sealed class SceneActor
{
    public string Name { get; set; } = "";
    public string Record { get; set; } = "";
    public int Seed { get; set; }
    public float Scale { get; set; } = 1;
    public float Blood { get; set; }
    /// <summary>Second, right, forward.</summary>
    public List<float[]> Path { get; set; } = [];
    /// <summary>Second, height over the middle, nothing; null: on the ground.</summary>
    public List<float[]>? Heights { get; set; }
    /// <summary>Second, turn in radians, nothing.</summary>
    public List<float[]> Turns { get; set; } = [];
    public List<SceneLayer> Layers { get; set; } = [];
}

/// <summary>One of them on the stage.</summary>
public sealed class Extra : IDisposable
{
    public required SceneExtra What { get; set; }
    public required Stage Stage { get; init; }
    float _yaw;

    /// <summary>When it has done everything it does.</summary>
    public float End => What.Path.Count > 1 ? What.Path[^1][0] : 0;

    public static Fighter Build(GameData data, SceneExtra what)
    {
        var record = data.Db.Find(what.Record) ?? throw new InvalidDataException($"{what.Name} ({what.Record}) is from a mod that is not in your load order");
        if (record.Type is not (FcsRecordType.Character or FcsRecordType.AnimalCharacter)) throw new InvalidDataException($"{record.Name} is neither a person nor an animal");
        int was = Fighter.Detail.Value;
        Fighter.Detail.Value = 1024;
        try { return Fighter.Build(data, new FighterSpec(null, false, record, what.Seed, null) { Best = false }); }
        finally { Fighter.Detail.Value = was; }
    }

    /// <summary>Puts it where it is at a second of the scene. <paramref name="middle"/>: the scene's middle on the stage.</summary>
    public void Place(GameData data, float t, Vector3 middle)
    {
        if (Stage.Fighter is not { } f || What.Path.Count == 0) return;
        var path = What.Dead ? [What.Path[0]] : What.Path;
        int next = path.FindIndex(k => k[0] > t);
        float gone = 0, speed = 0;
        var way = Vector2.Zero;
        static Vector2 At(float[] k) => new(k[1], k[2]);
        var (at, before, after, part) = (At(next == 0 ? path[0] : path[^1]), next == 0 ? path[0] : path[^1], next == 0 ? path[0] : path[^1], 0f);
        for (int i = 1; i < path.Count && (next < 0 || i <= next); i++)
        {
            var (from, to) = (At(path[i - 1]), At(path[i]));
            float far = Vector2.Distance(from, to), span = MathF.Max(path[i][0] - path[i - 1][0], 0.001f);
            if (far > 0.5f) way = (to - from) / far;
            if (i != next) { gone += far; continue; }
            float u = (t - path[i - 1][0]) / span;
            (at, speed) = (Vector2.Lerp(from, to, u), far / span);
            (before, after, part) = (path[i - 1], path[i], u);
            gone += far * u;
        }
        bool moves = speed > 1;
        var look = !moves && What.Facing is { } deg ? new Vector2(MathF.Sin(deg * MathF.PI / 180), MathF.Cos(deg * MathF.PI / 180)) : way != Vector2.Zero ? way : new Vector2(0, 1);
        float want = Show.Facing(Stage, new Vector3(look.X, 0, look.Y)), turn = MathF.IEEERemainder(want - _yaw, MathF.Tau);
        // It turns round over a few steps, not at once; at the start of the scene it already looks the right way.
        _yaw = t < 0.05f || MathF.Abs(t - _last) > 0.2f ? want : _yaw + turn * (1 - MathF.Exp(-8 * MathF.Max(0, t - _last)));
        _last = t;
        Stage.Yaw = _yaw;
        var p = middle + new Vector3(at.X, 0, at.Y);
        float Height(float[] k, Vector3 q) => k.Length > 3 ? k[3] : Ground(Stage, q);
        Stage.Position = p with { Y = before.Length > 3 || after.Length > 3 ? float.Lerp(Height(before, middle + new Vector3(before[1], 0, before[2])), Height(after, middle + new Vector3(after[1], 0, after[2])), part) : Ground(Stage, p) };
        Stage.Blood = What.Blood;
        float size = Stage.Scale = f.Look.Animal is { } kind && AnimalData.From(kind) is { } species ? MathF.Max(0.05f, species.Scale(What.Age)) : 1;
        Stage.WeaponDrawn = false;

        var layers = new List<ActiveLayer>();
        if (What.Dead && Fallen(data, f, t) is { } down) layers.AddRange(down);
        else if (moves) layers.AddRange(Steps(Gait(data, f, speed, size), gone, size));
        else if (What.Clip is { } name && f.Plain(name) is { } own)
            layers.Add(new ActiveLayer(own, own.Clip.Length <= Fighter.HeldPose ? 0 : What.Once ? MathF.Min(t, own.Clip.Length * 0.9999f) : t, 1) { Loops = !What.Once && own.Clip.Length > Fighter.HeldPose });
        else if (Idle(data, f) is { } idle) layers.Add(new ActiveLayer(idle, idle.Clip.Length <= Fighter.HeldPose ? 0 : t + What.Seed % 7, 1) { Loops = idle.Clip.Length > Fighter.HeldPose });
        foreach (var (def, time) in f.Setup.Fixed) layers.Add(new ActiveLayer(def, time, 1));
        Stage.Own = [.. layers];
    }

    /// <summary>The name of a clip in which this body lies, if it has one.</summary>
    public static string? LyingClip(GameData data, SceneExtra what, Fighter f)
    {
        var lib = data.Library;
        if (lib.Animal(what.Record) is { } animal)
            return animal.Lying.Select(i => lib.Definitions[i].Clip).FirstOrDefault(c => f.Plain(c) is not null);
        return f.Plain(AnimationLibrary.AnimalLyingRecord) is not null ? AnimationLibrary.AnimalLyingRecord : null;
    }

    /// <summary>
    /// What a dead one plays. A person stands for a moment and is knocked out for good: the fall is Active Ragdoll's. An animal has no such body there,
    /// so it plays the game's own fall once and then lies still; null: it has neither clip.
    /// </summary>
    List<ActiveLayer>? Fallen(GameData data, Fighter f, float t)
    {
        var lib = data.Library;
        if (lib.Animal(What.Record) is not { } animal)
        {
            if (!Stage.Down)
            {
                float a = What.Seed * 2.4f;
                Stage.KnockOut(new Vector3(MathF.Sin(a), -0.2f, MathF.Cos(a)), 90, false);
            }
            return Idle(data, f) is { } idle ? [new ActiveLayer(idle, 0, 1)] : [];
        }
        LayerDef? First(int[] some) => some.Select(i => f.Plain(lib.Definitions[i].Clip)).FirstOrDefault(d => d is not null);
        var (fall, lying) = (First(animal.Fall), First(animal.Lying));
        // Its fall, held at the end: what the game calls lying is sleep, head up.
        if (fall is not null) return [new ActiveLayer(fall, MathF.Min(t, fall.Clip.Length * 0.9999f), 1) { Loops = false }];
        return lying is null ? null : [new ActiveLayer(lying, 0, 1)];
    }

    /// <summary>The ground under a spot: near the scene's own height first, then from far up.</summary>
    internal static float Ground(Stage on, Vector3 p)
    {
        float y = on.GroundUnder(p + new Vector3(0, 5, 0));
        if (!float.IsFinite(y)) y = on.GroundUnder(p + new Vector3(0, 1000, 0));
        return float.IsFinite(y) ? y : p.Y;
    }

    /// <summary>Plays the whole scene once and writes down what was to be seen.</summary>
    /// <param name="raised">The scene stands on a building: every height is written down.</param>
    public SceneActor Write(GameData data, float length, Vector3 middle, bool raised = false)
    {
        const float Step = 1 / 30f;
        var a = new SceneActor { Name = What.Name, Record = What.Record, Seed = What.Seed, Blood = What.Blood };
        List<float[]> path = [], turns = [], heights = [];
        var open = new Dictionary<(string, bool), SceneLayer>();
        float turn = 0;
        Restart();
        int count = (int)MathF.Ceiling(length / Step);
        for (int k = 0; k <= count; k++)
        {
            float t = MathF.Min(k * Step, length);
            Place(data, t, middle);
            path.Add([t, Stage.Position.X - middle.X, Stage.Position.Z - middle.Z]);
            heights.Add([t, Stage.Position.Y, 0]);
            turn = k == 0 ? Stage.Yaw : turn + MathF.IEEERemainder(Stage.Yaw - turn, MathF.Tau);
            turns.Add([t, turn, 0]);
            var now = Stage.Own!.Where(x => !Stage.Fighter!.Setup.Fixed.Any(q => ReferenceEquals(q.Item1, x.Def))).DistinctBy(x => (x.Def.Clip.Name, x.Loops)).ToList();
            foreach (var key in open.Keys.Where(o => !now.Any(n => (n.Def.Clip.Name, n.Loops) == o)).ToList()) open.Remove(key);
            foreach (var x in now)
            {
                float at = x.Time, own = x.Def.Clip.Length;
                // One who stands all the time and goes round and round comes out even at the end of the scene.
                if (x.Loops && What.Path.Count < 2) at = What.Seed % 7 + t * MathF.Max(1, MathF.Round(length / own)) * own / length;
                if (!open.TryGetValue((x.Def.Clip.Name, x.Loops), out var layer)) a.Layers.Add(open[(x.Def.Clip.Name, x.Loops)] = layer = new SceneLayer { Clip = x.Def.Clip.Name, Length = MathF.Round(own, 3), Loops = x.Loops });
                layer.Keys.Add([t, at, x.Weight]);
            }
        }
        a.Scale = MathF.Round(Stage.Scale, 4);
        (a.Path, a.Turns) = (Show.Fewer(path, 0.02f), Show.Fewer(turns, 0.005f));
        if (raised || What.Path.Any(k => k.Length > 3)) a.Heights = Show.Fewer(heights, 0.05f);
        foreach (var l in a.Layers)
        {
            float end = l.Keys[^1][0];
            l.Keys = Show.Fewer(l.Keys, 0.004f);
            if (end < length - 0.001f) l.Keys.Add([MathF.Round(end + Step, 4), l.Keys[^1][1], l.Keys[^1][2]]);
        }
        Restart();
        return a;
    }

    float _last;
    /// <summary>It has been told something new: at once, no slow turn.</summary>
    public void Restart() => _last = -1;
    static readonly AnimationStance s_calm = new();
    readonly Dictionary<int, List<(LayerDef, float, float, float)>> _gaits = [];
    (LayerDef? Def, bool Known) _idle;

    /// <summary>The game's own choice of clips at a speed, with the units one second of each clip covers.</summary>
    /// <summary>
    /// The clips of a gait after so many units of way, as the game times them: all of them share one step, which goes on by the way covered times their
    /// play speed (weighed), and each clip is at that part of its own length, shifted by its own offset. A larger body steps slower.
    /// </summary>
    internal static IEnumerable<ActiveLayer> Steps(List<(LayerDef Def, float Play, float Weight, float Offset)> gait, float gone, float size)
    {
        float all = gait.Sum(g => g.Weight);
        if (all <= 0) yield break;
        float step = gone * gait.Sum(g => g.Play * g.Weight) / all / MathF.Max(size, 0.05f);
        foreach (var (def, _, weight, offset) in gait)
        {
            float part = step + offset;
            yield return new ActiveLayer(def, def.Clip.Length * (part - MathF.Floor(part)), weight) { Loops = true };
        }
    }

    List<(LayerDef Def, float Play, float Weight, float Offset)> Gait(GameData data, Fighter f, float speed, float size)
    {
        int key = (int)MathF.Round(speed) * 1000 + (int)(size * 50);
        if (_gaits.TryGetValue(key, out var known)) return known;
        var lib = data.Library;
        var picks = new List<(int Index, float Weight)>();
        if (lib.Animal(What.Record) is { } animal) lib.Movement(animal.Movement, speed, size, picks);
        else { lib.Movement(AnimationArea.Lower, speed, s_calm, picks); lib.Movement(AnimationArea.Upper, speed, s_calm, picks); }
        var list = new List<(LayerDef, float, float, float)>();
        foreach (var (i, w) in picks)
            if (w > 0.02f && lib.Definitions[i] is var d && f.Plain(d.Clip) is { } def && !list.Any(x => ReferenceEquals(x.Item1, def))) list.Add((def, MathF.Abs(d.PlaySpeed), w, d.SynchOffset));
        return _gaits[key] = list;
    }

    LayerDef? Idle(GameData data, Fighter f)
    {
        if (_idle.Known) return _idle.Def;
        var lib = data.Library;
        var picks = lib.Animal(What.Record) is { } a ? a.Idles : lib.Idles(s_calm);
        _idle = (picks.OrderByDescending(p => p.Weight).Select(p => f.Plain(lib.Definitions[p.Index].Clip)).FirstOrDefault(d => d is not null), true);
        return _idle.Def;
    }

    public void Dispose() => Stage.Dispose();
}

/// <summary>A prop on the stage.</summary>
public sealed class Prop
{
    public required SceneProp What { get; set; }
    public required FighterPart Part { get; init; }
    public Matrix4x4 World { get; private set; } = Matrix4x4.Identity;

    public static Prop Build(GameData data, SceneProp what)
    {
        string path = data.Assets.FindMesh(what.Mesh) ?? throw new FileNotFoundException($"the game has no mesh {what.Mesh}");
        var part = Fighter.Thing(data, path);
        var (low, high) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        foreach (var v in part.Vertices) (low, high) = (Vector3.Min(low, v.Position), Vector3.Max(high, v.Position));
        if (part.Vertices.Length == 0) (low, high) = (default, default);
        var c = (low + high) / 2;
        what.Centre = [MathF.Round(c.X, 3), MathF.Round(c.Y, 3), MathF.Round(c.Z, 3)];
        return new Prop { What = what, Part = part, Low = low, High = high };
    }

    /// <summary>The corners of its own bounds.</summary>
    public Vector3 Low { get; private init; }
    public Vector3 High { get; private init; }

    /// <summary>Another one of it, there.</summary>
    public Prop Copy(Matrix4x4 world, FighterPart? part = null) => new() { What = What, Part = part ?? Part, Low = Low, High = High, World = world };

    public void Place(Stage on, Vector3 middle)
    {
        var p = middle + new Vector3(What.At[0], 0, What.At[2]);
        p.Y = (What.Level ?? Extra.Ground(on, p)) + What.At[1];
        World = Matrix4x4.CreateScale(What.Size) * Matrix4x4.CreateRotationY(What.Turn * MathF.PI / 180) * Matrix4x4.CreateTranslation(p);
    }
}
