// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.20.0: power armour. Two separate things, each works without the other:
//   1. Held hits. When another mod keeps a hit from staggering its victim (Power Armor Framework's stagger resistance, PZA's Souls Combat's
//      poise), it does so with a Harmony prefix that skips CombatSystem.Stagger. Our postfix on the same method is told whether the game's own
//      code ran, whoever skipped it, so the body can show a braced jolt instead of a reel. It changes nothing in the game.
//   2. Heavy suits. A character who wears a chest piece registered with Power Armor Framework (by dausthekaus) gets a heavier, stronger rig, more
//      with every matching piece. The list of suits is read from the framework by name; nothing of it is copied or needed to load.

using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace PZA.ActiveRagdoll.Meitou;

/// <summary>Which hits a mod kept from staggering their victim. Written on the simulation's thread, read on the host's.</summary>
public static class HeldHits
{
    /// <summary>The last tick the game was about to stagger this character, and whether any stagger of that tick went through.</summary>
    readonly record struct Outcome(long Tick, bool Ran);

    const int Most = 4096;
    static readonly ConcurrentDictionary<CharacterId, Outcome> s_last = new();
    static long s_held, s_ran, s_errors;
    public static long Held => Interlocked.Read(ref s_held);
    public static long Ran => Interlocked.Read(ref s_ran);
    public static long Errors => Interlocked.Read(ref s_errors);
    public static bool Watching { get; private set; }

    public static void Clear() => s_last.Clear();

    public static void Note(CharacterId id, long tick, bool ran)
    {
        if (ran) Interlocked.Increment(ref s_ran); else Interlocked.Increment(ref s_held);
        // Only held ones start an entry: without a mod that holds hits nothing is ever stored. (One that ran after a held one, same tick, wins.)
        if (ran && !s_last.ContainsKey(id)) { if (s_last.Count < Most) s_last[id] = new(tick, true); return; }
        if (!s_last.ContainsKey(id) && s_last.Count >= Most) s_last.Clear();
        s_last.AddOrUpdate(id, new Outcome(tick, ran), (_, was) => was.Tick == tick ? new Outcome(tick, was.Ran || ran) : new Outcome(tick, ran));
    }

    /// <summary>True when a hit of that tick would have staggered this character and a mod said no.</summary>
    public static bool Was(CharacterId id, long tick) => s_last.TryGetValue(id, out var o) && o.Tick == tick && !o.Ran;

    /// <summary>CombatSystem.Stagger(World, ref CombatSlot, int victim, CharacterCold, bool heavy, int now, ...), or null and why not.</summary>
    public static MethodInfo? Find(out string why)
    {
        why = "";
        foreach (var m in AccessTools.GetDeclaredMethods(typeof(CombatSystem)))
        {
            if (m.Name != "Stagger" || m.ReturnType != typeof(void)) continue;
            var p = m.GetParameters();
            if (p.Length >= 6 && p[0].ParameterType == typeof(World) && p[2].ParameterType == typeof(int) && p[5].ParameterType == typeof(int) && p[5].Name == "now")
                return m;
        }
        why = "CombatSystem.Stagger is not as expected on this Meitou";
        return null;
    }

    public static string Apply(Harmony harmony)
    {
        if (Find(out string why) is not { } target) return $"held hits: off ({why}); every hit shows in full";
        try
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(HeldHits), nameof(StaggerPostfix)) { priority = Priority.Last });
            Watching = true;
            return "held hits: watching (a hit another mod keeps from staggering shows as a braced jolt)";
        }
        catch (Exception e) { return $"held hits: off ({e.GetType().Name}: {e.Message}); every hit shows in full"; }
    }

    static void StaggerPostfix(World __0, int __2, int __5, bool __runOriginal)
    {
        try { Note(__0.Characters.IdOf(__2), __5, __runOriginal); }
        catch (Exception) { Interlocked.Increment(ref s_errors); }
    }
}

/// <summary>The suits registered with Power Armor Framework: chest piece record, and the pieces that belong to it.</summary>
public static class PowerSuits
{
    const string Framework = "PowerArmorFramework";
    /// <summary>What each piece is worth; together 1. The framework gives the pieces the same shares of its stagger resistance (20, 20, 10, 10).</summary>
    public const float ChestShare = 1f / 3f, LegsShare = 1f / 3f, OtherShare = 1f / 6f;

    static volatile Dictionary<string, HashSet<string>> s_suits = new(StringComparer.Ordinal);
    static int s_looked;
    public static int Count => s_suits.Count;

    public static void Set(Dictionary<string, HashSet<string>> suits) => s_suits = suits;

    /// <summary>
    /// Reads the framework's list, once, at the first frame that asks (every mod has started by then). Returns a line for the log, or null when it
    /// was read already.
    /// </summary>
    public static string? Look()
    {
        if (Interlocked.Exchange(ref s_looked, 1) != 0) return null;
        try
        {
            Assembly? found = null;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if (a.GetName().Name == Framework && a.GetType(Framework + ".ArmorProtection") is { } t && CatalogOf(t) is not null) found = a;
            if (found is null) return "power suits: Power Armor Framework is not running";
            var suits = Read(CatalogOf(found.GetType(Framework + ".ArmorProtection")!)!);
            Set(suits);
            return $"power suits: {suits.Count} from Power Armor Framework ({string.Join(", ", suits.Keys)})";
        }
        catch (Exception e) { return $"power suits: Power Armor Framework's list could not be read ({e.GetType().Name}: {e.Message}); suits move like any armour"; }
    }

    static object? CatalogOf(Type protection) => protection.GetField("_catalog", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null);

    /// <summary>The catalog's Armours: each has Record (the chest piece) and SetPieces.</summary>
    public static Dictionary<string, HashSet<string>> Read(object catalog)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = catalog.GetType();
        object? list = type.GetProperty("Armours", any)?.GetValue(catalog) ?? type.GetField("Armours", any)?.GetValue(catalog);
        if (list is not IEnumerable armours) throw new MissingMemberException(type.Name, "Armours");
        var suits = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var armour in armours)
        {
            if (armour is null) continue;
            var t = armour.GetType();
            if (t.GetProperty("Record", any)?.GetValue(armour) is not string chest) throw new MissingMemberException(t.Name, "Record");
            var pieces = new HashSet<string>(StringComparer.Ordinal);
            if (t.GetProperty("SetPieces", any)?.GetValue(armour) is IEnumerable<string> set) pieces.UnionWith(set);
            pieces.Remove(chest);
            suits[chest] = pieces;
        }
        return suits;
    }

    /// <summary>How much of a power suit these worn records are: 0 none, 1 a full set. No chest piece, no suit.</summary>
    public static float ShareOf(IEnumerable<(string Record, bool Legs)> worn)
    {
        var suits = s_suits;
        if (suits.Count == 0) return 0f;
        HashSet<string>? set = null;
        foreach (var (record, _) in worn) if (suits.TryGetValue(record, out set)) break;
        if (set is null) return 0f;
        float share = ChestShare;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (record, legs) in worn)
            if (set.Contains(record) && seen.Add(record)) share += legs ? LegsShare : OtherShare;
        return Math.Clamp(share, 0f, 1f);
    }

    public static float ShareOf(CharacterAppearance? look)
    {
        if (look is null || s_suits.Count == 0) return 0f;
        return ShareOf(look.Parts.Where(p => p.Record is not null).Select(p => (p.Record!.StringId, p.Record.GetInt("slot", (int)AttachSlot.Body) == (int)AttachSlot.Legs)).ToArray());
    }
}
