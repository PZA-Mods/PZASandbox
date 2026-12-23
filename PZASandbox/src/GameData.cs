// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The installed game's records, meshes and clips, read through Meitou's data library. Nothing in the game folder is ever written.

using System.Collections.Concurrent;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Content;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Combat;
using Meitou.Data.Ogre;
using Meitou.Game.Rendering.Objects;

namespace PZA.Sandbox;

/// <summary>A clip the player can pick: by name in the game's own files, or in a .skeleton file on disk.</summary>
public sealed record ClipRef(string Label, string Name, string? File = null, string Source = "");

/// <summary>A record to pick, with the text shown for it.</summary>
public sealed record Choice(string Label, GameRecord? Record, string Source = "")
{
    public override string ToString() => Label;
}

public sealed partial class GameData
{
    public required GameInstall Install { get; init; }
    public required GameDatabase Db { get; init; }
    public required AssetLocator Assets { get; init; }
    public required CharacterRigs Rigs { get; init; }
    public required MaterialResolver Materials { get; init; }

    public required IReadOnlyList<Choice> Races { get; init; }
    public required IReadOnlyList<Choice> Outfits { get; init; }
    public required IReadOnlyList<Choice> Weapons { get; init; }
    public required IReadOnlyList<ClipRef> Attacks { get; init; }
    public required IReadOnlyList<CombatTechnique> Techniques { get; init; }

    public static GameData Load(string? root, Action<string>? say = null)
    {
        var install = root is null ? GameInstall.Locate() : File.Exists(Path.Combine(root, "data", "gamedata.base")) ? GameInstall.Open(root) : null;
        if (install is null) throw new GameNotFound();
        say?.Invoke("Reading the game's records and your mods");
        var db = GameDatabase.Load(LoadOrder.FromInstall(install));
        say?.Invoke("Indexing meshes and textures");
        var assets = new AssetLocator(install);

        var races = PlayableRaces.Of(db).SelectMany(g => g.Races).DistinctBy(r => r.StringId)
            .Select(Of).OrderBy(c => c.Label.Length > 0 && char.IsLetterOrDigit(c.Label[0]) ? 0 : 1).ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase).ToList();
        var outfits = db.OfType(FcsRecordType.Character)
            .Where(c => c.GetReferences("clothing").Count > 0)
            .Select(Of).OrderBy(c => c.Label.Length > 0 && char.IsLetterOrDigit(c.Label[0]) ? 0 : 1).ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase).ToList();
        var weapons = db.OfType(FcsRecordType.Weapon).Select(Of)
            .OrderBy(c => c.Label.Length > 0 && char.IsLetterOrDigit(c.Label[0]) ? 0 : 1).ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase).ToList();
        var attacks = db.OfType(FcsRecordType.CombatTechnique).Select(CombatTechnique.From)
            .Where(t => t is { Disabled: false, Animal: 0 } && t.AnimName.Length > 0)
            .Select(t => new ClipRef($"{Kinds(t)}  {t.Name}", t.AnimName, null, SourceOf(t.StringId))).DistinctBy(c => (c.Label, c.Source))
            .OrderBy(c => c.Label.Length > 0 && char.IsLetterOrDigit(c.Label[0]) ? 0 : 1).ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase).ToList();

        return new GameData
        {
            Install = install, Db = db, Assets = assets, Rigs = CharacterRigs.For(db, assets), Materials = new MaterialResolver(db, assets.Materials, assets),
            Races = races, Outfits = outfits, Weapons = weapons, Attacks = attacks,
            Techniques = [.. db.OfType(FcsRecordType.CombatTechnique).Select(CombatTechnique.From).Where(t => t is { Disabled: false, Animal: 0 } && t.AnimName.Length > 0)],
        };
    }

    // ---- Gear, slot by slot ----------------------------------------------------------------------------------------------------------------

    /// <summary>The slots a player dresses, in the inventory's order.</summary>
    public static readonly (string Key, string Name, int Slot)[] Slots =
        [("head", "Head", (int)AttachSlot.Hat), ("body", "Body", (int)AttachSlot.Body), ("shirt", "Shirt", (int)AttachSlot.Shirt), ("legs", "Legs", (int)AttachSlot.Legs), ("boots", "Boots", (int)AttachSlot.Boots), ("belt", "Belt", (int)AttachSlot.Belt), ("backpack", "Backpack", -1)];

    /// <summary>The game's own choice of idles and guards.</summary>
    public AnimationLibrary Library => _library ??= AnimationLibrary.FromDatabase(Db);
    AnimationLibrary? _library;

    readonly ConcurrentDictionary<int, IReadOnlyList<Choice>> _gear = new();

    /// <summary>Everything that fits a slot.</summary>
    public IReadOnlyList<Choice> GearOf(int slot) => _gear.GetOrAdd(slot, s =>
        [.. (s < 0 ? Db.OfType(FcsRecordType.Container).Where(r => r.GetInt("slot", -1) == 12) : Db.OfType(FcsRecordType.Armour).Where(r => r.GetInt("slot", 5) == s))
            .Select(Of).Where(c => c.Label.Length > 0).DistinctBy(c => (c.Label, c.Source)).OrderBy(c => char.IsLetterOrDigit(c.Label[0]) ? 0 : 1).ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase)]);

    /// <summary>The best maker of a weapon and its best model: the weapon's own mod first (there the one who lists this weapon), then the game's Cross, who makes Meitou.</summary>
    public (GameRecord Maker, GameRecord Model, int Level)? BestOf(GameRecord weapon)
    {
        static string Mod(string id) => id[(id.IndexOf('-') + 1)..];
        var all = _makers ??= [.. Db.OfType(FcsRecordType.WeaponManufacturer).SelectMany(m => m.GetReferences("weapon models").Select(r => (Maker: m, Model: Db.Find(r.TargetStringId), Level: r.Values.Value0))).Where(x => x.Model is not null).Select(x => (x.Maker, x.Model!, x.Level))];
        string mod = Mod(weapon.StringId);
        return all.Count == 0 ? null : all.OrderByDescending(x => x.Level >= 75 && mod != "gamedata.base" && Mod(x.Maker.StringId) == mod).ThenByDescending(x => mod != "gamedata.base" && Mod(x.Maker.StringId) == mod && x.Maker.GetReferences("weapon types").Any(r => r.TargetStringId == weapon.StringId)).ThenByDescending(x => Mod(x.Maker.StringId) is "rebirth.mod" or "gamedata.base").ThenByDescending(x => x.Level).First();
    }
    List<(GameRecord Maker, GameRecord Model, int Level)>? _makers;

    /// <summary>Changes what the outfit rolled into what the player picked.</summary>
    public void Dress(Loadout l, FighterSpec spec)
    {
        const int Masterwork = 95;
        foreach (var (key, _, slot) in Slots)
        {
            if (spec.Gear is null || !spec.Gear.TryGetValue(key, out var id)) continue;
            var pick = id.Length == 0 ? null : Db.Find(id);
            if (id.Length > 0 && pick is null) continue;   // from a mod that is gone: the outfit's own
            if (slot < 0) { l.Backpack = pick is null ? null : new LoadoutItem(pick) { Quality = Masterwork }; continue; }
            l.Clothing.RemoveAll(c => c.Record.GetInt("slot", 5) == slot);
            if (pick is null) continue;
            var cloth = pick.GetReferences("material").OrderByDescending(r => r.Values.Value0).Select(r => Db.Find(r.TargetStringId)).FirstOrDefault(m => m is { Type: FcsRecordType.MaterialSpecsClothing });
            l.Clothing.Add(new LoadoutItem(pick) { Quality = Masterwork, Material = cloth });
        }
        if (!spec.Best) return;
        for (int i = 0; i < l.Clothing.Count; i++) l.Clothing[i] = l.Clothing[i] with { Quality = Masterwork };
        for (int i = 0; i < l.Weapons.Count; i++)
            if (BestOf(l.Weapons[i].Weapon) is { } b) l.Weapons[i] = l.Weapons[i] with { Manufacturer = b.Maker, Model = b.Model, Level = b.Level };
    }

    static string Kinds(CombatTechnique t) =>
        t.IsBlock ? "[block]" : t.IsDodge || t.IsStumbleDodge ? "[dodge]" : t.Kinds == WeaponKinds.None ? "[other]" : $"[{t.Kinds.ToString().ToLowerInvariant()}]";

    /// <summary>The clip names inside a .skeleton file; none for a file that does not read.</summary>
    public static string[] NamesIn(string path)
    {
        try { return [.. ReadSkeleton(path).Animations.Select(a => a.Name)]; }
        catch (Exception e) when (BadFile(e)) { return []; }
    }

    /// <summary>Whether an error says that a file is missing, damaged, half written or of a kind that is not read.</summary>
    public static bool BadFile(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException
        or KeyNotFoundException or OgreFormatException or FcsFormatException or Meitou.Data.Textures.DdsFormatException;

    /// <summary>Reads a .skeleton, waiting a moment for a program that is still writing it.</summary>
    public static OgreSkeleton ReadSkeleton(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[f.Length];
                f.ReadExactly(bytes);
                return OgreSkeletonReader.Read(bytes);
            }
            catch (Exception e) when (attempt < 4 && BadFile(e) && File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(3)) { Thread.Sleep(120); }
        }
    }
}

/// <summary>Kenshi is not where Steam and GOG put it; the window then asks for the folder.</summary>
public sealed class GameNotFound() : DirectoryNotFoundException("Kenshi was not found. Pick its folder, or start with --game \"<the Kenshi folder>\".");

/// <summary>Watches the folders MotionLab (and the animation packs) export to, and lists the clips in them.</summary>
public sealed class ClipLibrary : IDisposable
{
    readonly List<FileSystemWatcher> _watchers = [];
    readonly ConcurrentDictionary<string, (DateTime Written, string[] Names)> _files = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _roots = [];

    /// <summary>A .skeleton was written: its full path. Raised on a background thread.</summary>
    public event Action<string>? Changed;

    public IReadOnlyList<string> Roots => _roots;

    /// <summary>The export folders beside this program's workspace, found by walking up from it.</summary>
    public static IEnumerable<string> DefaultRoots()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var lab = Path.Combine(d.FullName, "PZAKenshiMotionLab", "out");
            if (!Directory.Exists(lab)) continue;
            yield return lab;
            var pack = Path.Combine(d.FullName, "PZACombatAnims", "mod", "models");
            if (Directory.Exists(pack)) yield return pack;
            yield break;
        }
    }

    public void Add(string root)
    {
        if (!Directory.Exists(root) || _roots.Contains(root, StringComparer.OrdinalIgnoreCase)) return;
        _roots.Add(root);
        var w = new FileSystemWatcher(root, "*.skeleton") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName, InternalBufferSize = 65536 };
        w.Changed += (_, e) => Changed?.Invoke(e.FullPath);
        w.Created += (_, e) => Changed?.Invoke(e.FullPath);
        w.Renamed += (_, e) => Changed?.Invoke(e.FullPath);
        w.EnableRaisingEvents = true;
        _watchers.Add(w);
    }

    /// <summary>All clips, newest file first; only files written since the last call are read again.</summary>
    public List<ClipRef> List()
    {
        var files = _roots.SelectMany(r => Directory.EnumerateFiles(r, "*.skeleton", SearchOption.AllDirectories).Select(f => (Root: r, File: f, Time: File.GetLastWriteTimeUtc(f))))
            .OrderByDescending(f => f.Time).ToList();
        files.AsParallel().WithDegreeOfParallelism(4).ForAll(f =>
        {
            if (!_files.TryGetValue(f.File, out var known) || known.Written != f.Time) _files[f.File] = (f.Time, GameData.NamesIn(f.File));
        });
        return [.. files.SelectMany(f => _files[f.File].Names.Select(n => new ClipRef(n, n, f.File, Path.GetRelativePath(f.Root, f.File) is var rest && rest.IndexOfAny(['\\', '/']) is > 0 and var cut ? rest[..cut] : Path.GetFileNameWithoutExtension(rest))))];
    }

    public void Dispose() { foreach (var w in _watchers) w.Dispose(); }
}
