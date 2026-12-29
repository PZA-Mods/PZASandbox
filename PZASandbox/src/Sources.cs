// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Where a thing comes from: the game itself, or which of the player's mods.

using System.Collections.Concurrent;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Ogre;

namespace PZA.Sandbox;

public sealed partial class GameData
{
    public const string Vanilla = "Vanilla";
    static readonly HashSet<string> s_base = new([
        "gamedata.base", "Newwworld.mod", "Dialogue.mod", "rebirth.mod",
        // The files Lo-Fi worked in before they were merged into those four: the ids of the game's own records still carry their names.
        "otto.mod", "nodes_otto.mod", "Cannibals.mod", "furniture_otto.mod", "lights_otto.mod", "Walls2.mod", "TwoStorey.mod", "walls.mod", "D-TwoStorey.mod",
        "small_changes_otto.mod", "new_furniture_otto.mod", "Walls.mod", "changes_otto.mod", "nodes_otto1.mod", "farm.mod", "__Southern hive.mod", "__March 18.mod",
        "Boneyard Wolf.mod", "Copper drill.mod", "TwoStorey.mod.STOCK", "D-TwoStorey.mod.STOCK", "Newwworld.mod.STOCK", "gamedata.base.STOCK", "small_changes_otto.mod.STOCK",
        "Cannibals.mod.STOCK", "gamedata.quack", "chareditor.mod", "Dialogue (10).mod", "Dialogue (11) (2).mod", "Dialogue (7).mod", "Escapes.mod", "D-Dialogue.mod", "arg.mod",
        "october 17.mod", "__Tengu's vault.mod", "__september20.mod", "November.mod", "__december17.mod", "__Mourn.mod", "Mourn.mod", "Spanish swaps.mod", "__May 18.mod",
        "__May 18 2.mod", "__world reactions NE.mod", "__world reactions W.mod", "__world reactions.mod", "__world reactions Shek.mod", "__world reactions Slavers.mod",
        "__November6.mod", "armor_otto.mod", "clothes_v2.mod", "chris_r.mod", "clothes_v1.mod", "BODY", "Newwworld Plus.mod", "limbs.mod", "__Fixes.mod", "hair_fix_otto.mod",
        "Ark Haircuts.mod", "stick_people.mod", "__world reactios swamp.mod", "__SE world states.mod", "__dont commit.mod", "dialogue-01.mod", "D-dialogue-02.mod",
        "D-dialogue-01.mod", "dialogue-02.mod", "mil.mod", "Dialogue (4).mod", "Dialogue (12).mod", "Dialogue (10) (2).mod", "___March 2.mod", "__october 17.mod",
        "__June 18.mod", "__November2.mod", "__November3.mod", "__additions.mod", "Recruits Dialogue.mod", "Dialogue (6).mod", "Portuguese wordswaps.mod", "__october 17 2.mod",
        "__November.mod", "Fixes.mod", "small_changes_otto.mod.TECH.1", "armor_otto.mod.TECH.1", "gamedata.base.TECH.1", "clothes_v2.mod.TECH.1", "chris_r.mod.TECH.1",
        "rebirth.mod.TECH.1", "clothes_v1.mod.TECH.1", "Newwworld.mod.TECH.1", "BODY.TECH.1", "Dialogue.mod.TECH.1", "changes_otto.mod.TECH.1", "Newwworld Plus.mod.TECH.1",
        "animation.mod", "sfx.mod", "Seto.mod", "biome_tweak.mod", "D-otto.mod", "platform_otto.mod", "D-Newwworld.mod", "OutpostFloorSwaps.mod", "Animal Feeder.mod",
        "__Jan18.mod", "__February 18.mod", "__November 4.mod", "__November5.mod", "__November7.mod", "__November8.mod", "__December1.mod", "June 2019.mod", "lanterns_otto.mod",
        "emissive_fix_otto.mod", "gamedata.baseold", "D-clothes_v2.mod", "foodstuff.mod", "squad.mod", "__Pacifier faction.mod", "__Pacifier.mod", "__April 18.mod",
        "color_schemes_otto.mod", "vurt.mod", "D-vurt.mod", "crafting.mod", "weather.mod", "weather_otto.mod", "weather_otto1.mod", "nodes_furniture1_otto.mod"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The mod that made a record: its id ends in the file it was made in. A mod that only changes a vanilla record does not make it its own.</summary>
    public static string SourceOf(string id)
    {
        int dash = id.IndexOf('-');
        string file = dash < 0 ? "" : id[(dash + 1)..];
        return file.Length == 0 || s_base.Contains(file) ? Vanilla : file.EndsWith(".mod", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
    }

    public static Choice Of(GameRecord r) => new(r.ShownName(), r, SourceOf(r.StringId));

    readonly ConcurrentDictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The mod a file lies in; the game's own files are Vanilla.</summary>
    string SourceOfFile(string path)
    {
        string full = Path.GetFullPath(path);
        if (Below(full, Install.DataDirectory) is not null) return Vanilla;
        foreach (var root in new[] { Install.ModsDirectory, Install.WorkshopDirectory })
        {
            if (root is null || Below(full, root) is not { } rest) continue;
            string folder = rest.Split('\\', '/')[0];
            // A Workshop folder is a number: the .mod in it has the name.
            return _folders.GetOrAdd(Path.Combine(root, folder), f => Directory.Exists(f) && Directory.EnumerateFiles(f, "*.mod").FirstOrDefault() is { } mod ? Path.GetFileNameWithoutExtension(mod) : folder);
        }
        return Path.GetFileName(Path.GetDirectoryName(full)) ?? "";
    }

    static string? Below(string path, string folder)
    {
        string root = Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path[root.Length..] : null;
    }

    Dictionary<string, string>? _own;

    /// <summary>The game's own .skeleton files by bare name.</summary>
    Dictionary<string, string> Own => _own ??= Directory.EnumerateFiles(Install.DataDirectory, "*.skeleton", SearchOption.AllDirectories)
        .GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    readonly ConcurrentDictionary<string, Lazy<(string Name, string Source)[]>> _clipSources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The clips in a file with their source. In a mod's copy of a vanilla file, the clips it left as they were stay Vanilla.</summary>
    (string Name, string Source)[] ClipsIn(string path) => _clipSources.GetOrAdd(path, p => new(() =>
    {
        try
        {
            string from = SourceOfFile(p);
            var all = ReadSkeleton(p).Animations;
            if (from == Vanilla || !Own.TryGetValue(Path.GetFileName(p), out var original)) return [.. all.Select(a => (a.Name, from))];
            var before = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in ReadSkeleton(original).Animations) before.TryAdd(a.Name, Mark(a));
            return [.. all.Select(a => (a.Name, before.TryGetValue(a.Name, out long m) && m == Mark(a) ? Vanilla : from))];
        }
        catch (Exception e) when (BadFile(e)) { return []; }
    })).Value;

    /// <summary>The same number for two clips that move the same.</summary>
    static long Mark(OgreAnimation a)
    {
        var h = new HashCode();
        h.Add(a.Length);
        foreach (var t in a.Tracks)
        {
            h.Add(t.Bone); h.Add(t.KeyFrames.Count);
            foreach (var k in t.KeyFrames) { h.Add(k.Time); h.Add(k.Rotation); h.Add(k.Translation); }
        }
        return h.ToHashCode();
    }

    /// <summary>Every clip a character can play by name, from its skeleton and its race's animation files, with where each comes from.</summary>
    public List<ClipRef> ClipsOf(CharacterAppearance c, SkeletonRig rig)
    {
        // The game looks in the animation files first, in their order, then in the skeleton itself.
        var files = AnimationFiles.Of(Db, c.Race, c.Character, c.Female).Select(f => Assets.Find(f)).ToList();
        if (Rigs.FindMesh(c.BodyMesh) is { } body && Rigs.BodySkeletonName(body) is { } skeleton) files.Add(Rigs.Find(skeleton));
        var read = files.AsParallel().AsOrdered().Select(p => p is null ? [] : ClipsIn(p)).ToList();
        var from = new Dictionary<string, (string Name, string Source)>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in read.SelectMany(x => x)) from.TryAdd(x.Name, x);
        foreach (var a in rig.Skeleton.Animations) from.TryAdd(a.Name, (a.Name, ""));
        return [.. from.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => new ClipRef(x.Name, x.Name, null, x.Source))];
    }
}
