// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The buildings and rocks of a location: their floors to stand on and their walls, from the game's own files. Everything here is in the world's coordinates.

using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Data.Textures;
using Meitou.Game.Rendering.Frame;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.World;
using Meitou.Game;

namespace PZA.Sandbox;

/// <summary>What the buildings before a location's camera are made of.</summary>
public sealed class Floors
{
    /// <summary>How far from the eye buildings count.</summary>
    const float Reach = 1500;
    /// <summary>No more corners than this are kept for drawing what hides people (three a triangle).</summary>
    const int MostSeen = 1_500_000;

    /// <summary>One building: its triangles, three corners each, and the box round them.</summary>
    sealed record Building(string Name, Vector3[] Solid, Vector3 Low, Vector3 High, bool Rock = false);
    readonly List<Building> _all = [];

    /// <summary>What the buildings look like, three corners each: whoever stands behind that is not to be seen.</summary>
    public Vector3[] Seen { get; private set; } = [];
    public int Count => _all.Count(b => !b.Rock);
    public int Rocks => _all.Count(b => b.Rock);
    public string Names => string.Join(", ", _all.GroupBy(b => b.Name).Select(g => $"{g.Count()} {g.Key}"));

    static readonly ConcurrentDictionary<string, Task<Floors?>> s_known = new();
    static readonly Lock s_gate = new();
    static WorldLevelData? s_levels;
    static MapFeatureFile? s_rocks;
    static FoliageCatalog? s_scatter;

    /// <summary>The buildings of a place, read once; null when the game's files do not say.</summary>
    public static Task<Floors?> Of(GameData data, TitlePlace place)
    {
        // The buildings of the last few locations stay; those of the others are read again when one comes back (a second or two).
        lock (s_lately)
        {
            s_lately.Remove(place.Code);
            s_lately.Add(place.Code);
            while (s_lately.Count > 3) { s_known.TryRemove(s_lately[0], out _); s_lately.RemoveAt(0); }
        }
        return s_known.GetOrAdd(place.Code, _ => Task.Run(() => { try { return Read(data, place); } catch (Exception e) when (GameData.BadFile(e)) { return null; } }));
    }
    static readonly List<string> s_lately = [];

    /// <summary>The same, if they are read by now.</summary>
    public static Floors? Now(TitlePlace place) => s_known.TryGetValue(place.Code, out var t) && t.IsCompletedSuccessfully ? t.Result : null;

    static Floors? Read(GameData data, TitlePlace place)
    {
        if (WorldCameraCode.Decode(place.Code) is not { } pose) return null;
        var eye = new WorldCamera { Target = pose.Target, Yaw = pose.Yaw, Pitch = pose.Pitch, Distance = pose.Distance }.Eye;
        var result = new Floors();
        var seen = new List<Vector3>();
        lock (s_gate)
        {
            var levels = s_levels ??= WorldLevelData.Load(data.Install);
            using var land = TerrainHeightmap.Open(data.Install);
            var shapes = new InteriorCollisions(data.Install);
            foreach (var b in levels.Buildings())
            {
                if (new Vector2(b.Position.X - eye.X, b.Position.Z - eye.Z).Length() > Reach) continue;
                if (data.Db.Find(b.BuildingId) is not { Type: FcsRecordType.Building } record) continue;
                var at = b.Position with { Y = b.WorldY ?? land.HeightAt(b.Position.X, b.Position.Z) + b.Position.Y };
                bool ruined = b.DestroyedOverride ?? b.StateIn(levels)?.GetBool("destroyed") ?? false;
                float size = record.GetFloat("scale", 1);
                var node = WorldObjectLayout.InstanceTransform(at, b.Rotation, new Vector3(size > 0 ? size : 1));
                var solid = new List<Vector3>();
                var had = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in WorldObjectLayout.Building(data.Db, record, b.InstanceId, at, b.Rotation, new BuildingState(ruined) { WithInterior = !ruined, Identity = b.Key }))
                {
                    foreach (var v in shapes.RenderTriangles(p.MeshPath)) seen.Add(Vector3.Transform(v, p.Transform));
                    if (p.Owner != record || p.Source.GetBool("passable") || !had.Add(p.Source.StringId) || shapes.Mesh(p.CollisionPath(ruined)) is not { } mesh) continue;
                    foreach (int i in mesh.Indices) solid.Add(Vector3.Transform(mesh.Vertices[i], node));
                }
                if (solid.Count == 0) continue;
                result._all.Add(new(record.BaseName, [.. solid], solid.Aggregate(Vector3.Min), solid.Aggregate(Vector3.Max)));
            }
            // The rocks and cliffs that are models of their own, not terrain. One can be far wider than what is before the eye: only that part counts.
            bool Near(Vector3 a) => new Vector2(a.X - eye.X, a.Z - eye.Z).LengthSquared() < Reach * Reach;
            foreach (var (_, f) in (s_rocks ??= MapFeatureFile.Open(data.Install)).All())
            {
                if (new Vector2(f.Position.X - eye.X, f.Position.Z - eye.Z).Length() > Reach * 4 || WorldObjectLayout.Feature(data.Db, f, "") is not { } p) continue;
                Rock(p.Source, p.MeshPath, p.Transform);
            }
            // And those the game scatters by its rules, ruins among them: in the wilds that is most of what one sees.
            using var wilds = new FoliageWorld(data.Install, data.Db, levels, s_scatter ??= FoliageCatalog.Load(data.Db));
            var (first, last) = (WorldLayout.ZoneOf(eye.X - Reach, eye.Z - Reach), WorldLayout.ZoneOf(eye.X + Reach, eye.Z + Reach));
            for (int zx = first.X; zx <= last.X; zx++)
                for (int zy = first.Y; zy <= last.Y; zy++)
                    foreach (var it in wilds.ZoneMeshes(new ZoneCoordinate(zx, zy)).Instances)
                        if (new Vector2(it.Position.X - eye.X, it.Position.Z - eye.Z).Length() < Reach * 1.5f && it.Mesh.Record.GetPath("collision").EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                            Rock(it.Mesh.Record, null, it.Transform);

            // What hides people is drawn from the model itself for the few large rocks, and from the plain shape one bumps into for what is scattered:
            // a forest's trees with every leaf were several GB.
            void Rock(GameRecord record, string? look, Matrix4x4 at)
            {
                var solid = new List<Vector3>();
                void Take(List<Vector3> to, Vector3 a, Vector3 b, Vector3 c) { if (Near(a) || Near(b) || Near(c)) { to.Add(a); to.Add(b); to.Add(c); } }
                var shown = look is null ? [] : shapes.RenderTriangles(look);
                for (int i = 0; i + 2 < shown.Length && seen.Count < MostSeen; i += 3) Take(seen, Vector3.Transform(shown[i], at), Vector3.Transform(shown[i + 1], at), Vector3.Transform(shown[i + 2], at));
                if (shapes.Mesh(record.GetPath("collision")) is { } mesh)
                    for (int i = 0; i + 2 < mesh.Indices.Length; i += 3)
                        Take(solid, Vector3.Transform(mesh.Vertices[mesh.Indices[i]], at), Vector3.Transform(mesh.Vertices[mesh.Indices[i + 1]], at), Vector3.Transform(mesh.Vertices[mesh.Indices[i + 2]], at));
                if (solid.Count == 0) return;
                if (look is null && seen.Count < MostSeen) seen.AddRange(solid);
                result._all.Add(new(record.BaseName, [.. solid], solid.Aggregate(Vector3.Min), solid.Aggregate(Vector3.Max), true));
            }
        }
        result.Seen = [.. seen];
        return result;
    }

    /// <summary>Whether a triangle can be stood on.</summary>
    static bool Flat(Vector3 a, Vector3 b, Vector3 c) { var n = Vector3.Cross(b - a, c - a); return MathF.Abs(n.Y) > 0.7f * n.Length(); }

    /// <summary>The first thing of a building a ray meets, and whether that can be stood on.</summary>
    public (float Far, bool Floor)? Hit(Vector3 from, Vector3 way, float most, bool rocks = true)
    {
        (float, bool)? best = null;
        foreach (var b in _all)
        {
            if (b.Rock && !rocks || !Meets(b, from, way, most)) continue;
            var t = b.Solid;
            for (int i = 0; i + 2 < t.Length; i += 3)
                if (FloorSurfaces.RayTriangle(from, way, t[i], t[i + 1], t[i + 2]) is { } far && far > 1 && far < most) (best, most) = ((far, Flat(t[i], t[i + 1], t[i + 2])), far);
        }
        return best;
    }

    /// <summary>What is under a point, no farther down than that, when it can be stood on: its height and which way it faces.</summary>
    public (float Y, Vector3 Normal)? Surface(Vector3 from, float most)
    {
        (float, Vector3)? best = null;
        foreach (var b in _all)
        {
            if (from.X < b.Low.X || from.X > b.High.X || from.Z < b.Low.Z || from.Z > b.High.Z || from.Y < b.Low.Y || from.Y - most > b.High.Y) continue;
            var t = b.Solid;
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                if (FloorSurfaces.RayTriangle(from, -Vector3.UnitY, t[i], t[i + 1], t[i + 2]) is not { } far || far >= most) continue;
                var n = Vector3.Normalize(Vector3.Cross(t[i + 1] - t[i], t[i + 2] - t[i]));
                (best, most) = (MathF.Abs(n.Y) > 0.7f ? (from.Y - far, n.Y < 0 ? -n : n) : null, far);
            }
        }
        return best;
    }

    /// <summary>Every triangle of the buildings and rocks that reaches between two corners (X and Z): three points each.</summary>
    public IEnumerable<Vector3> Solid(Vector3 lo, Vector3 hi)
    {
        foreach (var b in _all)
        {
            if (b.High.X < lo.X || b.Low.X > hi.X || b.High.Z < lo.Z || b.Low.Z > hi.Z) continue;
            var t = b.Solid;
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                if (MathF.Max(t[i].X, MathF.Max(t[i + 1].X, t[i + 2].X)) < lo.X || MathF.Min(t[i].X, MathF.Min(t[i + 1].X, t[i + 2].X)) > hi.X
                    || MathF.Max(t[i].Z, MathF.Max(t[i + 1].Z, t[i + 2].Z)) < lo.Z || MathF.Min(t[i].Z, MathF.Min(t[i + 1].Z, t[i + 2].Z)) > hi.Z) continue;
                yield return t[i]; yield return t[i + 1]; yield return t[i + 2];
            }
        }
    }

    /// <summary>The floor under a point, no farther down than that; null: none.</summary>
    public float? Under(Vector3 p, float most, bool rocks = true) => Hit(p + Vector3.UnitY, -Vector3.UnitY, most, rocks) is { Floor: true } h ? p.Y + 1 - h.Far : null;

    /// <summary>
    /// Where somebody stands who is put where a ray points, <paramref name="most"/> being how far the land is along it: on a floor it meets, before a
    /// wall it meets, on what is under that; null: nothing of a building is in its way.
    /// </summary>
    public (Vector3 At, bool Floor)? Stand(Vector3 eye, Vector3 way, float most, Func<Vector3, float> land, bool rocks = true)
    {
        if (Hit(eye, way, most, rocks) is not { } h) return null;
        var p = eye + way * h.Far;
        if (h.Floor && Room(p)) return (p, true);
        p -= Vector3.Normalize(way with { Y = 0 }) * MathF.Min(4, h.Far / 2);
        float ground = land(p);
        return Under(p, 80, rocks) is { } floor && !(ground > floor) && Room(p with { Y = floor }) ? (p with { Y = floor }, true) : (p with { Y = ground }, false);
    }

    /// <summary>Whether two feet fit there: the top of a rail or a wall is no floor.</summary>
    bool Room(Vector3 p)
    {
        int firm = 0;
        for (int k = 0; k < 4; k++) if (Under(p + new Vector3(k < 2 ? 3 : -3, 1, k % 2 == 0 ? 3 : -3), 4) is not null) firm++;
        return firm >= 3;
    }

    /// <summary>Whether nothing of a building is between the eye and a point.</summary>
    public bool Free(Vector3 eye, Vector3 to) => Vector3.Distance(eye, to) is var far && Hit(eye, (to - eye) / far, far - 5) is null;

    /// <summary>The floors round a point, for a stage that stands on one: three corners each, seen from above.</summary>
    public IEnumerable<Vector3> Round(Vector3 p, float wide, float down, float up)
    {
        foreach (var b in _all)
        {
            if (b.High.X < p.X - wide || b.Low.X > p.X + wide || b.High.Z < p.Z - wide || b.Low.Z > p.Z + wide) continue;
            var t = b.Solid;
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                var (x, y, z) = (t[i], t[i + 1], t[i + 2]);
                if (!Flat(x, y, z) || MathF.Max(x.Y, MathF.Max(y.Y, z.Y)) > p.Y + up || MathF.Min(x.Y, MathF.Min(y.Y, z.Y)) < p.Y - down) continue;
                bool over = Vector3.Cross(y - x, z - x).Y > 0;
                yield return x; yield return over ? y : z; yield return over ? z : y;
            }
        }
    }

    static bool Meets(Building b, Vector3 from, Vector3 way, float most)
    {
        float lo = 0, hi = most;
        for (int k = 0; k < 3; k++)
        {
            if (MathF.Abs(way[k]) < 1e-6f) { if (from[k] < b.Low[k] || from[k] > b.High[k]) return false; continue; }
            float t1 = (b.Low[k] - from[k]) / way[k], t2 = (b.High[k] - from[k]) / way[k];
            (lo, hi) = (MathF.Max(lo, MathF.Min(t1, t2)), MathF.Min(hi, MathF.Max(t1, t2)));
        }
        return lo <= hi;
    }
}
