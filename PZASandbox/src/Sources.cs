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
    static readonly HashSet<string> s_base = new(["gamedata.base", "Newwworld.mod", "Dialogue.mod", "rebirth.mod"], StringComparer.OrdinalIgnoreCase);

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
