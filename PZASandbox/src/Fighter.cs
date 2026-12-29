// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// One dressed, armed character: its meshes and textures made ready for the viewport, and its pose.

using System.Numerics;
using System.Runtime.InteropServices;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Ogre;
using Meitou.Data.Textures;

namespace PZA.Sandbox;

[StructLayout(LayoutKind.Sequential)]
public struct Vertex
{
    public Vector3 Position, Normal;
    public Vector2 Uv;
    public uint Bones;
    public Vector4 Weights;
}

/// <summary>What the player asked to see.</summary>
/// <param name="Race">Null: the race the outfit's owner has in the game.</param>
public sealed record FighterSpec(GameRecord? Race, bool Female, GameRecord? Outfit, int Seed, GameRecord? Weapon, LeafChoice? Leaf = null)
{
    /// <summary>Slot by slot what is worn instead of the outfit's own: a record's id, or empty for nothing.</summary>
    public IReadOnlyDictionary<string, string>? Gear { get; init; }
    /// <summary>Everything at the best quality there is.</summary>
    public bool Best { get; init; } = true;
}

/// <summary>One mesh with its one texture.</summary>
public sealed class FighterPart
{
    public required string Name;
    public required Vertex[] Vertices;
    public required uint[] Indices;
    public RgbaImage? Image;
    /// <summary>Fragments whose texture alpha is below this are not drawn; 0 draws all.</summary>
    public float Cut;
    /// <summary>The bone a stiff part hangs on, with its place there; -1 for a part that bends with the body.</summary>
    public int Bone = -1;
    public Matrix4x4 Offset = Matrix4x4.Identity;
    public GameRecord? WeaponRecord;
    public WeaponShown Shown;
    /// <summary>A stiff part's attachment point, its own turn there, its file, and the game's record field it comes from.</summary>
    public string? Point, MeshPath, Field;
    public Matrix4x4 Local = Matrix4x4.Identity;
}

public sealed partial class Fighter
{
    public required FighterSpec Spec { get; init; }
    public required CharacterAppearance Look { get; init; }
    public required CharacterPoseSetup Setup { get; init; }
    public required List<FighterPart> Parts { get; init; }
    public GameRecord? Weapon { get; init; }
    /// <summary>Things that could not be shown, in words.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>LEAF's part of this fighter; null when nothing moves. Items: everything LEAF could move, still or not.</summary>
    public LeafLook? Leaf { get; private set; }
    public IReadOnlyList<LeafItem> LeafItems { get; private set; } = [];

    /// <summary>Straight ahead in the fighter's own space: from the ankle to the toes.</summary>
    public Vector3 Ahead => Rig.Skeleton.Bones.FirstOrDefault(b => b.Name == "Bip01 L Toe0") is { } toe && Rig.Skeleton.Bones.FirstOrDefault(b => b.Name == "Bip01 L Foot") is { } foot
        ? Vector3.Normalize((Rig.BindPosition[toe.Handle] - Rig.BindPosition[foot.Handle]) * new Vector3(0, 0, 1)) : Vector3.UnitZ;

    /// <summary>Whether weapons that are put away swing where they hang.</summary>
    public bool GearSwings { get; private set; }

    public SkeletonRig Rig => Setup.Rig;
    public Dictionary<string, int> BoneMap { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Quaternion[] RestRotation { get; private set; } = [];
    public Vector3[] RestPosition { get; private set; } = [];
    /// <summary>The rest pose with this body's sliders (height, limb lengths).</summary>
    public Vector3[] ShapedRestPosition { get; private set; } = [];

    // ---- Building -----------------------------------------------------------------------------------------------------------------------

    public static Fighter Build(GameData data, FighterSpec spec)
    {
        // An outfit is worn by the race the player picked, whatever race the record rolls in the game.
        var who = spec.Outfit ?? spec.Race ?? data.Races[0].Record!;
        if (who.Type == FcsRecordType.AnimalCharacter) return Finish(data, spec, CharacterAppearance.BuildAnimal(data.Db, data.Install.Root, who), null);
        var loadout = CharacterGenerator.Generate(data.Db, data.Install.Root, who, spec.Seed, spec.Female, null,
            spec.Race is { } race ? [new GameReference(race.StringId, new ReferenceValues(100, 0, 0))] : null);
        if (spec.Weapon is { } pick)
        {
            // The game's own rule: what does not fit the 7 x 1 hip slot hangs on the back. The ragdoll holds those with both hands.
            bool big = pick.GetInt("inventory footprint width", 1) > 7 || pick.GetInt("inventory footprint height", 1) > 1;
            loadout.Weapons.Clear();
            loadout.Crossbow = null;
            loadout.Weapons.Add(new LoadoutWeapon(pick) { Section = big ? "back" : "hip" });
        }
        data.Dress(loadout, spec);
        // Not "drawn": then the appearance holds each weapon both ways, in the hand and put away, and the view shows one.
        var look = CharacterAppearance.Build(data.Db, data.Install.Root, who.StringId, new CharacterOptions { Female = spec.Female, Loadout = loadout });
        return Finish(data, spec, look, spec.Leaf);
    }

    /// <summary>Somebody in exactly this kit.</summary>
    public static Fighter Of(GameData data, GameRecord body, Loadout kit) =>
        Finish(data, new FighterSpec(null, kit.Female, body, 1, null), CharacterAppearance.Build(data.Db, data.Install.Root, body.StringId, new CharacterOptions { Female = kit.Female, Loadout = kit }), null);

    /// <summary>Meitou's title screen wanderer, in the clothes and the build the title gives him.</summary>
    public static Fighter Wanderer(GameData data, GameRecord body)
    {
        string[] gear = [.. new[] { "Iron Hat", "Dustcoat", "Drifter's Leather Pants", "Drifter's Boots", "Katana", "Small Backpack" }.Where(n => data.Db.Records.Values.Any(r => r.BaseName == n))];
        var look = CharacterAppearance.Build(data.Db, data.Install.Root, body.StringId, new CharacterOptions { Female = false, Naked = true, Equip = gear });
        var shape = CharacterShape.InputFor(data.Db, look);
        look.Shape = shape with
        {
            Muscle = 0.6f,
            Sliders = new Dictionary<string, float>(shape.Sliders, StringComparer.Ordinal) { ["Shoulders"] = 111, ["Frame"] = 105, ["Chest"] = 106, ["Arm bulk"] = 110, ["Neck width"] = 106, ["Waist"] = 99 },
        };
        return Finish(data, new FighterSpec(null, false, body, 1, null), look, null);
    }

    static Fighter Finish(GameData data, FighterSpec spec, CharacterAppearance look, LeafChoice? cloth)
    {
        var setup = data.Rigs.For(look) ?? throw new InvalidDataException($"{look.BodyMesh}: its skeleton did not load");
        var leafItems = new List<LeafItem>();
        var leafNotes = new List<string>();
        var leaf = cloth is { } wanted ? LeafDoor.Extend(data, look, setup, wanted, leafItems, leafNotes) : null;
        if (leaf is not null) setup = leaf.Setup;
        var weapon = spec.Weapon ?? look.Parts.FirstOrDefault(p => p.Slot == AttachSlot.Weapon && p.Record.Type == FcsRecordType.Weapon)?.Record;
        var notes = new System.Collections.Concurrent.ConcurrentBag<string>();

        var jobs = new List<Func<FighterPart?>> { () => Body(data, look, setup.Rig) };
        jobs.AddRange(look.Parts.Select(p => (Func<FighterPart?>)(() => Item(data, look, setup.Rig, p, leaf))));
        if (leaf is not null) jobs.AddRange(leaf.Sashes.Select(x => (Func<FighterPart?>)(() => { var p = Mesh(x.Drawn, x.Worn.Record.Name, setup.Rig, null, null); Paint(data, look, x.Worn, x.Source, p); return p; })));
        var made = new FighterPart?[jobs.Count];
        Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
        {
            try { made[i] = jobs[i](); }
            catch (Exception e) when (GameData.BadFile(e)) { notes.Add(e.Message); }
        });

        var f = new Fighter { _db = data.Db, Spec = spec, Look = look, Setup = setup, Breathing = setup.Rig.Layer(data.Db, "breathing noarms"), Weapon = weapon, Parts = [.. made.Where(p => p is not null).Select(p => p!)] };
        f.Notes.AddRange(notes);
        f.Notes.AddRange(leafNotes);
        if (GearSwing.There && f.Parts.Any(GearSwing.Hangs))
        {
            leafItems.Add(new LeafItem("Weapons that are put away", "Meitou's own swing", "stowed weapons"));
            f.GearSwings = spec.Leaf is { On: true } swing && !swing.Still.Contains("stowed weapons");
        }
        (f.Leaf, f.LeafItems) = (leaf, leafItems);
        foreach (var b in setup.Rig.Skeleton.Bones) f.BoneMap[b.Name] = b.Handle;
        var scratch = setup.Rig.Rent();
        scratch.PoseDerived(null, default, overrides: null, pitch: (0f, 0f));
        f.RestRotation = (Quaternion[])scratch.DerivedRotation.Clone();
        f.RestPosition = (Vector3[])scratch.DerivedPosition.Clone();
        scratch.PoseDerived(setup.Shape, default, overrides: null, pitch: (0f, 0f));
        f.ShapedRestPosition = (Vector3[])scratch.DerivedPosition.Clone();
        setup.Rig.Return(scratch);
        f.Stance(data);
        return f;
    }

    static FighterPart Body(GameData data, CharacterAppearance c, SkeletonRig rig)
    {
        var path = data.Assets.FindMesh(c.BodyMesh) ?? throw new FileNotFoundException($"body mesh {c.BodyMesh} not found");
        var hidden = c.HiddenParts != 0 && Image(data, c.PartMap) is { } map ? (Func<Vector2, bool>)(uv => (PartBit(map, uv) & c.HiddenParts) != 0) : null;
        var part = Mesh(path, "body", rig, c, hidden);
        if (c.Animal is not null) { part.Image = Opaque(Image(data, c.BodyTexture)); return part; }   // an animal's head is part of its body's picture
        part.Image = BodyImage(data, c);
        // The picture holds the head above the body: v -1..0 is the head's half.
        foreach (ref var v in part.Vertices.AsSpan()) v.Uv.Y = (v.Uv.Y + 1) * 0.5f;
        return part;
    }

    static FighterPart? Item(GameData data, CharacterAppearance c, SkeletonRig rig, CharacterPart p, LeafLook? leaf)
    {
        if (data.Assets.FindMesh(p.Mesh) is not { } path) throw new FileNotFoundException($"{p.Record.Name}: mesh {p.Mesh} not found");
        string drawn = p.Mode == AttachMode.SharedSkeleton && leaf is not null && leaf.MeshFor.TryGetValue(Path.GetFileName(path), out var moving) ? moving : path;
        var part = Mesh(drawn, p.Record.Name, rig, null, null);
        Paint(data, c, p, path, part);
        if (p.Slot == AttachSlot.Weapon) (part.WeaponRecord, part.Shown) = (p.Record, p.Shown);
        (part.MeshPath, part.Field) = (path, p.Field);
        if (p.Mode == AttachMode.SharedSkeleton) return part;

        // A stiff part: held by a bone where the binding pose has it, or at one of the race's attachment points.
        int root = rig.Skeleton.Bones.FirstOrDefault(b => b.Parent is null)?.Handle ?? 0;
        if (p.BindPose is { } held)
        {
            part.Bone = rig.Handle(held.Bone) ?? root;
            part.Offset = held.Pose * Matrix4x4.CreateTranslation(-rig.BindPosition[part.Bone]) * Matrix4x4.CreateFromQuaternion(rig.BindRotationInverse[part.Bone]);
            part.Offset.Translation /= rig.BindScale[part.Bone].Y;
            return part;
        }
        var point = p.Point is { } name && c.AttachmentPoints.TryGetValue(name, out var a) ? a : null;
        part.Bone = (point is null ? null : rig.Handle(point.Bone)) ?? root;
        part.Point = point is null ? null : p.Point;
        if (point is not null) part.Offset = Matrix4x4.CreateFromQuaternion(point.Rotation) * Matrix4x4.CreateTranslation(point.Position + p.PointOffset);
        if (p.Local is { } local) (part.Local, part.Offset) = (local, local * part.Offset);
        return part;
    }

    /// <summary>A mesh of the game by itself, with its own picture.</summary>
    public static FighterPart Thing(GameData data, string path)
    {
        var part = Mesh(path, Path.GetFileName(path), null, null, null);
        var name = OgreMeshReader.ReadFile(path).SubMeshes.FirstOrDefault()?.MaterialName ?? "";
        part.Image = Opaque(Image(data, data.Materials.Candidates(path, new OgreSubMesh { MaterialName = name }).FirstOrDefault()?.Diffuse));
        return part;
    }

    static FighterPart Mesh(string path, string name, SkeletonRig? rig, CharacterAppearance? morphs, Func<Vector2, bool>? hidden)
    {
        var mesh = OgreMeshReader.ReadFile(path);
        var verts = new List<Vertex>();
        var indices = new List<uint>();
        int shared = -1;
        for (int s = 0; s < mesh.SubMeshes.Count; s++)
        {
            var sub = mesh.SubMeshes[s];
            if (sub.Operation != OgreOperationType.TriangleList || (sub.UseSharedVertices ? mesh.SharedVertexData : sub.VertexData) is not { } data) continue;
            int start = verts.Count;
            if (sub.UseSharedVertices && shared >= 0) start = shared;
            else
            {
                if (sub.UseSharedVertices) shared = start;
                var set = Read(data, sub.UseSharedVertices ? mesh.BoneAssignments : sub.BoneAssignments, rig?.BoneCount ?? 0);
                if (morphs is not null) Morph(mesh, s, set, morphs);
                verts.AddRange(set);
            }
            var ix = sub.Indices.Indices;
            for (int i = 0; i + 2 < ix.Length; i += 3)
            {
                uint a = ix[i], b = ix[i + 1], c = ix[i + 2];
                if (Math.Max(a, Math.Max(b, c)) >= data.VertexCount) continue;
                if (hidden is not null && hidden(verts[start + (int)a].Uv) && hidden(verts[start + (int)b].Uv) && hidden(verts[start + (int)c].Uv)) continue;
                indices.AddRange([a + (uint)start, b + (uint)start, c + (uint)start]);
            }
        }
        if (verts.Count == 0) throw new InvalidDataException($"{Path.GetFileName(path)} holds no triangles");
        return new FighterPart { Name = name, Vertices = [.. verts], Indices = [.. indices] };
    }

    static Vertex[] Read(OgreVertexData data, List<OgreBoneAssignment> bones, int boneCount)
    {
        var pos = data.ReadPositions() ?? throw new InvalidDataException("a mesh without positions");
        var ne = data.Find(OgreVertexSemantic.Normal);
        var ue = data.Find(OgreVertexSemantic.TextureCoordinates);
        var n = ne is null ? null : data.ReadFloats(ne);
        var u = ue is null ? null : data.ReadFloats(ue);
        int nc = ne is null ? 0 : n!.Length / pos.Length, uc = ue is null ? 0 : u!.Length / pos.Length;
        var result = new Vertex[pos.Length];
        for (int i = 0; i < pos.Length; i++)
            result[i] = new Vertex
            {
                Position = pos[i], Normal = nc >= 3 ? new(n![i * nc], n[i * nc + 1], n[i * nc + 2]) : Vector3.UnitY,
                Uv = uc >= 2 ? new(u![i * uc], u[i * uc + 1]) : default,
            };
        foreach (var g in bones.Where(b => b.VertexIndex < pos.Length && b.BoneIndex < boneCount && b.BoneIndex < 256).GroupBy(b => b.VertexIndex))
        {
            var top = g.OrderByDescending(b => b.Weight).Take(4).ToArray();
            float sum = top.Sum(b => b.Weight);
            if (sum <= 1e-6f) continue;
            ref var v = ref result[g.Key];
            for (int k = 0; k < top.Length; k++) { v.Bones |= (uint)top[k].BoneIndex << (8 * k); v.Weights[k] = top[k].Weight / sum; }
        }
        foreach (ref var v in result.AsSpan()) if (v.Weights == Vector4.Zero) v.Weights = Vector4.UnitX;
        return result;
    }

    /// <summary>The face and body sliders' mesh shapes.</summary>
    static void Morph(OgreMesh mesh, int sub, Vertex[] verts, CharacterAppearance c)
    {
        foreach (var pose in mesh.Poses)
        {
            if (pose.Target != sub + 1 || !c.PoseWeights.TryGetValue(pose.Name, out float stored)) continue;
            if (CharacterShape.BakeWeight(pose.Name, stored, false) is not { } weight) continue;
            foreach (var v in pose.Vertices) if (v.Index < verts.Length) verts[v.Index].Position += v.Offset * weight;
        }
    }

    // ---- Textures -----------------------------------------------------------------------------------------------------------------------

    const int FullSide = 2048;
    /// <summary>
    /// How large the pictures of whoever is being built may be, on their longer side; 0: full size. The people of a scene are many and stand further
    /// off: at full size each of them held about 140 MB, a location's nine more than a GB.
    /// </summary>
    public static readonly AsyncLocal<int> Detail = new();
    static int MaxSide => Detail.Value is > 0 and var side ? side : FullSide;

    static RgbaImage? Image(GameData data, string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var path = File.Exists(name) ? name : data.Assets.Find(name);
        if (path is null) return null;
        var levels = TextureLoader.LoadFile(path).Levels;
        return levels.FirstOrDefault(l => Math.Max(l.Width, l.Height) <= MaxSide) ?? levels[^1];
    }

    static string? Field(GameRecord? r, string field) => r?.GetPath(field) is { Length: > 0 } p ? p : null;

    static Vector4 Sample(RgbaImage? image, float u, float v, Vector4 none)
    {
        if (image is null) return none;
        int x = Math.Clamp((int)(u * image.Width), 0, image.Width - 1), y = Math.Clamp((int)(v * image.Height), 0, image.Height - 1);
        int i = (y * image.Width + x) * 4;
        var p = image.Pixels;
        return new Vector4(p[i], p[i + 1], p[i + 2], p[i + 3]) / 255f;
    }

    static RgbaImage Bake(int w, int h, Func<float, float, Vector4> colour)
    {
        var pixels = new byte[w * h * 4];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                var c = Vector4.Clamp(colour((x + 0.5f) / w, (y + 0.5f) / h), Vector4.Zero, Vector4.One) * 255f + new Vector4(0.5f);
                int i = (y * w + x) * 4;
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)c.X, (byte)c.Y, (byte)c.Z, (byte)c.W);
            }
        });
        return new RgbaImage(w, h, pixels);
    }

    static Vector4 Mix(Vector4 a, Vector3 b, float t) => new(Vector3.Lerp(new(a.X, a.Y, a.Z), b, t), a.W);
    static Vector3 Rgb(Vector4 c) => new(c.X, c.Y, c.Z);

    /// <summary>Skin tone, shirts painted on the body, the head and its shaved-hair shadow, in one picture: the head above, the body below.</summary>
    static RgbaImage BodyImage(GameData data, CharacterAppearance c)
    {
        string f = c.Female ? " female" : "";
        RgbaImage? body = Image(data, c.BodyTexture), mask = Image(data, c.BodyMask), head = Image(data, Field(c.Head, "texture map")), headMask = Image(data, Field(c.Head, "mask map"));
        var layers = c.BodyLayers.Select(l => (Diffuse: Image(data, l.Diffuse), Cover: Image(data, l.Normal), Map: l.Colour is null ? null : Image(data, l.ColourMap),
            Colour: l.Colour is null ? Vector3.One : CharacterAppearance.Rgb(l.Colour.GetInt("color 1")))).Where(l => l.Diffuse is not null).ToArray();
        var bare = new Vector4(0.7f, 0.6f, 0.5f, 1);
        int side = Math.Clamp(Math.Max(body?.Width ?? 0, head?.Width ?? 0), 256, MaxSide);
        return Bake(side, side * 2, (u, v) =>
        {
            bool isHead = v < 0.5f;
            float vv = isHead ? v * 2 : v * 2 - 1;
            var skin = Sample(isHead ? head : body, u, vv, bare);
            float tone = Sample(isHead ? headMask : mask, u, vv, default).X;
            var rgb = Rgb(skin) * (Vector3.One - c.SkinToneParameter * tone);
            if (!isHead)
                foreach (var l in layers)
                {
                    var cloth = Rgb(Sample(l.Diffuse, u, vv, default));
                    if (l.Map is not null) cloth = Vector3.Lerp(cloth, l.Colour * ((cloth.X + cloth.Y + cloth.Z) / 3), Sample(l.Map, u, vv, default).X);
                    rgb = Vector3.Lerp(rgb, cloth, Sample(l.Cover, u, vv, Vector4.One).W);
                }
            return new Vector4(rgb, 1);
        });
    }

    static void Paint(GameData data, CharacterAppearance c, CharacterPart p, string path, FighterPart part)
    {
        var item = p.Record;
        string f = c.Female ? " female" : "";
        if (item.Type == FcsRecordType.Attachment && p.BindPose is null)
        {
            // Hair and beards: one channel is the brightness, one the strands' alpha.
            if (Image(data, Field(item, "texture map" + f) ?? Field(item, "texture map")) is not { } t) return;
            int bright = Math.Clamp(item.GetInt("hair diffuse channel"), 0, 3), alpha = Math.Clamp(item.GetInt("hair alpha channel"), 0, 3);
            part.Image = Bake(t.Width, t.Height, (u, v) => { var s = Sample(t, u, v, default); return new Vector4(c.HairColour * s[bright], s[alpha]); });
            part.Cut = Math.Clamp(item.GetInt("alpha rejection", 128) / 255f, 0.02f, 0.95f);
            return;
        }

        var refs = item.GetReferences(c.Female && item.GetReferences("material female").Count > 0 ? "material female" : "material");
        var spec = refs.OrderByDescending(r => r.Values.Value0).Select(r => data.Db.Find(r.TargetStringId))
            .FirstOrDefault(s => s is { Type: FcsRecordType.MaterialSpecsClothing or FcsRecordType.MaterialSpec or FcsRecordType.MaterialSpecsWeapon });
        if (p.Material is { Type: FcsRecordType.MaterialSpecsClothing } chosen && !(c.Female && item.GetReferences("material female").Count > 0)) spec = chosen;
        if (p.BindPose is not null) spec = p.Material;
        spec ??= p.Material is { Type: FcsRecordType.MaterialSpecsWeapon } model && Field(model, "texture map") is not null ? model : null;

        if (spec is null)
        {
            if (item.Type == FcsRecordType.LimbReplacement) { part.Image = Image(data, c.BodyTexture); return; }
            var name = OgreMeshReader.ReadFile(path).SubMeshes.FirstOrDefault()?.MaterialName ?? "";
            var found = data.Materials.Candidates(path, new OgreSubMesh { MaterialName = name }).FirstOrDefault();
            part.Image = Opaque(Image(data, found?.Diffuse));
            return;
        }

        var diffuse = Image(data, Field(spec, "texture map"));
        if (diffuse is null) return;
        var cut = p.Mode == AttachMode.SharedSkeleton ? Image(data, Field(spec, "normal map")) : null;   // worn cloth has its holes in the normal map's alpha
        var dye = p.Colour is null ? null : Image(data, Field(spec, "color map"));
        Vector4 One(string colour, string factor) => new(CharacterAppearance.Rgb(p.Colour!.GetInt(colour)), item.GetFloat(factor));
        Vector4 c1 = dye is null ? default : One("color 1", "paint factor 1"), c2 = dye is null ? default : One("color 2", "paint factor 2");
        part.Cut = cut is null ? 0 : 0.6f;
        part.Image = Bake(diffuse.Width, diffuse.Height, (u, v) =>
        {
            var d = Sample(diffuse, u, v, default);
            if (dye is not null)
            {
                float grey = (d.X + d.Y + d.Z) / 3;
                var m = Sample(dye, u, v, default);
                d = Mix(d, Rgb(c1) * float.Lerp(grey, 1, c1.W), m.X);
                d = Mix(d, Rgb(c2) * float.Lerp(grey, 1, c2.W), m.Y);
            }
            d.W = cut is null ? 1 : Sample(cut, u, v, Vector4.One).W;
            return d;
        });
    }

    static RgbaImage? Opaque(RgbaImage? i) => i is null ? null : Bake(i.Width, i.Height, (u, v) => { var s = Sample(i, u, v, default); s.W = 1; return s; });

    /// <summary>The hide-parts bit of the part map's colour under a point.</summary>
    static int PartBit(RgbaImage map, Vector2 uv)
    {
        var s = Sample(map, uv.X, uv.Y, default) * 255f;
        if (s.W < 1) return 0;
        return ((int)s.X << 16 | (int)s.Y << 8 | (int)s.Z) switch
        {
            0xFFFFFF => 0x1, 0xFF0000 => 0x2, 0x00FF00 => 0x4, 0x0000FF => 0x8, 0xFFFF00 => 0x10, 0xFF00FF => 0x20, 0x00FFFF => 0x40, 0xFF8000 => 0x80,
            0x8000FF => 0x100, 0x008080 => 0x200, _ => 0,
        };
    }

    // ---- Posing -------------------------------------------------------------------------------------------------------------------------

    /// <summary>A clip ready to play on this fighter; null when the fighter's skeleton cannot play it.</summary>
    public LayerDef? Clip(GameData data, ClipRef clip)
    {
        if (clip.File is null) return Rig.Layer(data.Db, clip.Name) is { } own ? WithHold(own) : null;
        var file = GameData.ReadSkeleton(clip.File);
        var linked = new SkeletonRig(Rig.Skeleton, [new Lazy<OgreSkeleton?>(file)]);
        return linked.BoneCount == Rig.BoneCount && linked.Layer(data.Db, clip.Name) is { } read ? WithHold(read) : null;
    }

    /// <summary>A clip this short is a pose the game holds (the standing idles are two keys, 1/30 s apart): looping it would shake.</summary>
    public const float HeldPose = 0.05f;

    /// <summary>
    /// The layers of a moment: the clip, the fixed posture the race and its gear hold, and over a held standing pose the game's breathing at half weight.
    /// </summary>
    public ActiveLayer[] Layers(LayerDef? clip, float time, bool loops, float breath, LayerDef? old = null, float oldTime = 0, float mix = 1)
    {
        var layers = new List<ActiveLayer>();
        bool held = clip is not null && (clip.Clip.Length <= HeldPose || Still(clip));
        // Blocks move the upper body alone and gaits often the lower: the fighting stance has the rest.
        foreach (var (part, w) in new[] { (clip, mix), (old, 1 - mix) })
            if (part is not null && w > 0.001f && !Ready(part))
            {
                if (_ready is { } r && !Moves(part, "Bip01 L Thigh")) layers.Add(new ActiveLayer(_legs.GetOrAdd((r, part), x => Without(x.Item1, x.Item2)), Still(r) ? 0 : breath, w));
                else if (WeaponOut && _guard is { } g && !Moves(part, "Bip01 R UpperArm")) layers.Add(new ActiveLayer(_legs.GetOrAdd((g, part), x => Without(x.Item1, x.Item2)), breath, w));
            }
        float up = _guard is null || !WeaponOut ? 0 : (Ready(clip) ? mix : 0) + (Ready(old) ? 1 - mix : 0);
        (clip, old) = (AsHeld(clip), AsHeld(old));
        if (clip is not null) layers.Add(new ActiveLayer(clip, held ? 0 : time, mix) { Loops = loops && !held });
        if (old is not null && mix < 1) layers.Add(new ActiveLayer(old, Still(old) ? 0 : oldTime, 1 - mix) { Loops = false });
        // Standing or stepping with the weapon out: the arms hold the game's guard for that weapon.
        if (up > 0.001f) layers.Add(new ActiveLayer(_guard!, breath, up));
        if (held && Breathing is { } b) layers.Add(new ActiveLayer(b, breath, 0.5f));
        foreach (var (def, t) in Setup.Fixed) layers.Add(new ActiveLayer(def, t, 1));
        return [.. layers];
    }

    /// <summary>A clip as the game reads it by its name alone.</summary>
    public LayerDef? Plain(string name) => Rig.Layer(_db!, name);

    LayerDef? Breathing { get; init; }

    /// <summary>Whether a weapon part shows: the held weapon in the hand or away, any other weapon always away.</summary>
    public bool Visible(FighterPart p, bool drawn)
    {
        if (p.WeaponRecord is null || p.Shown == WeaponShown.Always) return true;
        bool inHand = drawn && ReferenceEquals(p.WeaponRecord, Weapon);
        return inHand ? p.Shown is WeaponShown.Drawn or WeaponShown.BackDrawn : p.Shown is WeaponShown.Sheathed or WeaponShown.BackSheathed or WeaponShown.RangedSheathed;
    }
}
