// PZA Sandbox: the title screen's wanderer. Meitou draws the first character of the newest save there, his feet on one point of the picture, on a
// rock ledge of its own; where that point is a building's floor he stands on the floor instead. Saves are only read. Author: PZA. GPLv3 or later.
using System.Numerics;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Ogre;
using Meitou.Data.Save;
using Meitou.Data.Textures;
using Meitou.Data.World;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Saving;

namespace PZA.Sandbox;

public static class Wanderer
{
    /// <summary>The player's own, from the newest save; else the title's stand-in.</summary>
    public static Fighter Build(GameData data)
    {
        try { if (Saved(data) is { } own) return own; }
        catch (Exception e) when (GameData.BadFile(e) || e is KeyNotFoundException or ArgumentException or InvalidOperationException or NullReferenceException) { }
        return Fighter.Wanderer(data, StandIn(data.Db));
    }

    static Fighter? Saved(GameData data)
    {
        var db = data.Db;
        if (SaveCatalog.Scan(QuickSave.DefaultRoot, [data.Install.SaveDirectory, .. data.Install.UserSaveDirectories]).FirstOrDefault() is not { } slot) return null;
        var save = SaveGame.Load(slot.Folder);
        if (save.PlayerFaction is not { } faction) return null;
        var squads = save.Platoons.Where(p => p.FactionId == faction.Id && p.File is not null && p.Characters.Count > 0).OrderBy(p => p.Record.Ints.GetValueOrDefault("squad index", int.MaxValue)).ToArray();
        var all = squads.SelectMany(p => p.Characters.Where(c => db.Find(c.RecordId)?.Type == FcsRecordType.Character && c.Medical?.Bools.GetValueOrDefault("dead") != true).Select(c => (Squad: p, One: c))).ToArray();
        if (all.Length == 0) return null;
        var first = StartingRecords(db, squads[0].SquadTemplate);
        if (first.Count > 0) all = [.. all.Where(c => first.Contains(c.One.RecordId))];
        if (all.Length == 0) return null;
        var (squad, one) = all.OrderBy(c => c.Squad.Record.Ints.GetValueOrDefault("squad index", int.MaxValue)).ThenBy(c => c.One.Handle.I).First();
        var items = one.Inventory is { } bag && squad.File is { } file ? SaveInventory.Read(file, bag) : [];
        var hidden = SavedKit.ReadHiddenSlots(one.GameState);
        if (SavedKit.LoadoutOf(one.Appearance, items, db, one.Handle.S & 0x7FFFFFFF, null, hidden) is not { } kit) return null;
        if (one.Medical is { } medical && squad.File is { } limbs) SavedKit.SetLimbs(kit, limbs, medical, db, hidden);
        return Fighter.Of(data, db.Find(one.RecordId)!, kit);
    }

    static HashSet<string> StartingRecords(GameDatabase db, string start)
    {
        var (found, seen) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        void Add(string id)
        {
            if (id.Length == 0 || !seen.Add(id) || db.Find(id) is not { } r) return;
            if (r.Type is FcsRecordType.Character or FcsRecordType.AnimalCharacter) { found.Add(id); return; }
            if (r.Type == FcsRecordType.NewGameStartoff) { foreach (var m in NewGameStart.From(r).Squad) Add(m.Id); return; }
            if (r.Type is not (FcsRecordType.SquadTemplate or FcsRecordType.UniqueSquadTemplate)) return;
            foreach (var s in NewGameStart.LoadAll(db).Where(s => s.Squad.Any(m => m.Id == id))) foreach (var m in s.Squad) Add(m.Id);
            var t = SquadTemplate.From(r);
            if (t.Leader is { } leader) Add(leader.Id);
            foreach (var m in t.Squad.Concat(t.Squad2).Concat(t.ChooseFrom).Concat(t.Animals).Concat(t.Animals2)) Add(m.Id);
        }
        Add(start);
        return found;
    }

    /// <summary>The first of the default start's squad.</summary>
    static GameRecord StandIn(GameDatabase db)
    {
        foreach (var link in NewGameStart.Find(NewGameStart.LoadAll(db), NewGameStart.DefaultName)?.Squad ?? [])
        {
            if (db.Find(link.Id) is not { } record) continue;
            if (!SquadFactory.IsTemplate(record)) return record;
            var plan = SquadFactory.Plan(db, SquadTemplate.From(record), 1, 0, 0, IWorldStates.None);
            if (plan.Members.FirstOrDefault(m => !m.IsAnimal) is { } member && db.Find(member.RecordId) is { } one) return one;
        }
        return db.Records.Values.First(r => r.Type == FcsRecordType.Character && r.BaseName == "Greenlander");
    }

    static readonly (string Mesh, Vector2 Screen, float Yaw, float Scale, float Sink)[] s_pieces =
    [
        ("Mesa_Zone_ScreeStones01.mesh", new(0.16f, 0.97f), 140, 0.03f, 0.5f), ("Rock_MenhirStone_01.mesh", new(0.24f, 0.88f), 40, 0.09f, 0.25f),
    ];
    static readonly Dictionary<string, (Prop Prop, RockShape Shape)?> s_known = [];

    static Matrix4x4 At(Vector3 p, float turn, float size) => WorldObjectLayout.InstanceTransform(p, Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn), new Vector3(size));

    /// <summary>The rock of the ledge where the title has it, for rays, in the stage's numbers.</summary>
    public static ResourceNode? Rock(GameData data, PlaceView place)
    {
        if (Piece(data, "FLatTop_Pillar01.mesh") is not { } rock) return null;
        var above = new Vector3(-30, rock.Shape.Max.Y + 1, -42);
        if (rock.Shape.Hit(above, -Vector3.UnitY) is not { } drop) return null;
        var world = At(Vector3.Zero, WorldCameraCodeYaw(place) - place.Turn + MathF.PI, 0.35f);     // the stage is turned in the world
        world.Translation = place.OnLedge - Vector3.Transform(above - Vector3.UnitY * drop, world);
        return new ResourceNode(world.Translation, 0, 0, Shape: rock.Shape, Transform: world);
    }

    /// <summary>The ledge the title puts under him, with its two stones, in the stage's numbers.</summary>
    public static List<Prop> Ledge(GameData data, PlaceView place, Vector3 feet)
    {
        var moved = Matrix4x4.CreateTranslation(feet - place.OnLedge);
        var made = new List<Prop>();
        if (Rock(data, place) is not { Transform: { } world } top || Piece(data, "FLatTop_Pillar01.mesh") is not { } rock) return made;
        float yaw = WorldCameraCodeYaw(place) - place.Turn;
        var ground = Patch(place.Photo);
        made.Add(rock.Prop.Copy(world * moved, Covered(rock.Prop.Part, world, ground)));
        foreach (var (mesh, screen, turn, size, sink) in s_pieces)
        {
            var ray = place.TitleRay(screen);
            if (top.RayHit(place.Eye, ray) is not { } far || Piece(data, mesh) is not { } piece) continue;
            var at = place.Eye + ray * far;
            float low = piece.Shape.Min.Y;
            at.Y -= (low + (piece.Shape.Max.Y - low) * sink) * size;
            var there = At(at, yaw + turn * MathF.PI / 180, size);
            made.Add(piece.Prop.Copy(there * moved, Covered(piece.Prop.Part, there, ground)));
        }
        return made;
    }

    /// <summary>A piece of the photograph's own ground, mirrored so that it repeats without a seam: the game covers the ledge with the land's textures.</summary>
    static RgbaImage? Patch(RgbaImage? photo)
    {
        if (photo is null) return null;
        int n = photo.Height / 6, x0 = (int)(photo.Width * 0.5f), y0 = photo.Height - n - photo.Height / 40;
        var made = new byte[n * n * 16];
        for (int y = 0; y < 2 * n; y++)
            for (int x = 0; x < 2 * n; x++)
                Buffer.BlockCopy(photo.Pixels, ((y0 + (y < n ? y : 2 * n - 1 - y)) * photo.Width + x0 + (x < n ? x : 2 * n - 1 - x)) * 4, made, (y * 2 * n + x) * 4, 4);
        for (int i = 0; i < made.Length; i++) if (i % 4 != 3) made[i] = (byte)(made[i] * 0.72f);     // the light is in the photograph already
        return new RgbaImage(2 * n, 2 * n, made);
    }

    static FighterPart Covered(FighterPart part, Matrix4x4 world, RgbaImage? ground)
    {
        var points = (Vertex[])part.Vertices.Clone();
        for (int i = 0; i < points.Length; i++)
        {
            var p = Vector3.Transform(points[i].Position, world);
            points[i].Uv = new Vector2(p.X + p.Y * 0.6f, p.Z + p.Y * 0.6f) / 24;
        }
        return new FighterPart { Name = part.Name, Vertices = points, Indices = part.Indices, Image = ground };
    }

    static float WorldCameraCodeYaw(PlaceView place) => Meitou.Game.Rendering.Frame.WorldCameraCode.Decode(place.Place.Code)!.Value.Yaw;

    static (Prop Prop, RockShape Shape)? Piece(GameData data, string mesh)
    {
        lock (s_known)
        {
            if (s_known.TryGetValue(mesh, out var known)) return known;
            (Prop, RockShape)? made = null;
            try
            {
                if (data.Assets.FindMesh(mesh) is { } path && RockShape.Of(OgreMeshReader.ReadFile(path)) is { } shape) made = (Prop.Build(data, new SceneProp { Mesh = mesh, At = [0, 0, 0] }), shape);
            }
            catch (Exception e) when (GameData.BadFile(e)) { }
            return s_known[mesh] = made;
        }
    }
}
