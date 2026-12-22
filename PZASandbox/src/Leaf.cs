// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// LEAF on stage: the installed LEAF for Meitou, its own code and leafcore, moving cloth, capes, hair and beads. The sandbox does what LEAF's
// patches do in the game (choose what moves, make the longer skeleton, step after the pose) and leaves out the rules that need a running game.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using PZA.LEAF.Meitou;
using PZA.LEAF.Meitou.Beads;
using PZA.LEAF.Meitou.Cloth;
using PZA.LEAF.Meitou.Native;

namespace PZA.Sandbox;

/// <summary>Something worn that LEAF can move.</summary>
public sealed record LeafItem(string Name, string Kind, string Mesh)
{
    public override string ToString() => $"{Name} ({Kind})";
}

/// <summary>What the player wants of LEAF: on at all, and the items left still.</summary>
public sealed record LeafChoice(bool On, IReadOnlySet<string> Still);

/// <summary>A look with LEAF's bones in its skeleton.</summary>
public sealed class LeafLook
{
    public required ExtRig Ext { get; init; }
    public required CharacterPoseSetup Setup { get; init; }
    /// <summary>The mesh LEAF draws for a worn mesh, by the worn mesh's file name.</summary>
    public required Dictionary<string, string> MeshFor { get; init; }
    public required string BodySkeleton { get; init; }
    public required IReadOnlyList<string> Packs { get; init; }
    /// <summary>Sashes and tassels on weapons: the weapon as it would wear the mesh, LEAF's mesh for this skeleton, and the mesh it is made from.</summary>
    public required IReadOnlyList<(CharacterPart Worn, string Drawn, string Source)> Sashes { get; init; }
    /// <summary>Items that are drawn but left still.</summary>
    public required IReadOnlySet<string> Still { get; init; }
}

/// <summary>Where LEAF comes from and what is asked of it. Uses none of LEAF's own types, so the sandbox also runs without LEAF.</summary>
public static class LeafDoor
{
    static string s_installed = "";
    static string? s_own;
    /// <summary>Why LEAF is not there; null when it runs.</summary>
    public static string? Missing { get; internal set; } = "not started";
    public static string Version { get; internal set; } = "";
    public static Action<string>? Log;
    public static readonly string[] Levels = ["Calm", "Gentle", "Normal", "Lively", "Dramatic"];
    public static string Level { get; private set; } = "Normal";
    /// <summary>Metres per second, blowing across the stage.</summary>
    public static float WindSpeed;
    /// <summary>Metres per second the fighter is taken to travel, straight ahead, while it stays on its spot: cloth and hair feel it.</summary>
    public static float Travel;

    /// <summary>LEAF is taken from the game's mod folder as it is now, through a copy, so that installing a new one is never in the way. It may be
    /// built for another Meitou than the sandbox's: that is fine while the parts it uses are the same.</summary>
    public static void Open(string kenshi)
    {
        s_installed = Installed(kenshi);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var file = name.Name + ".dll";
            if (name.Name == "LEAFMeitou") return s_own is not null && File.Exists(Path.Combine(s_own, file)) ? context.LoadFromAssemblyPath(Path.Combine(s_own, file)) : null;
            return context.Assemblies.FirstOrDefault(x => x.GetName().Name == name.Name)
                ?? (File.Exists(Path.Combine(AppContext.BaseDirectory, file)) ? context.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, file)) : null);
        };
        if (!File.Exists(Path.Combine(s_installed, "LEAFMeitou.dll"))) { Missing = "LEAF for Meitou is not installed"; return; }
        try
        {
            s_own = OwnFolder();
            foreach (var file in new[] { "LEAFMeitou.dll", "leafcore.dll", "leaf.json", "LEAF.ini" })
                Take(Path.Combine(s_installed, file), Path.Combine(s_own, file));
            Start(kenshi, s_own);
        }
        catch (Exception e) { Missing = Why(e); }
    }

    /// <summary>LEAF in the game's mods folder, else the one Steam's Workshop keeps beside the game.</summary>
    static string Installed(string kenshi)
    {
        var mods = Path.Combine(kenshi, "mods", "LEAFMeitou");
        if (File.Exists(Path.Combine(mods, "LEAFMeitou.dll"))) return mods;
        var workshop = Path.GetFullPath(Path.Combine(kenshi, "..", "..", "workshop", "content", "233860"));
        try
        {
            var found = new[] { Path.Combine(kenshi, "mods"), workshop }.Where(Directory.Exists).SelectMany(Directory.EnumerateDirectories)
                .Where(d => File.Exists(Path.Combine(d, "LEAFMeitou.dll"))).MaxBy(d => File.GetLastWriteTimeUtc(Path.Combine(d, "LEAFMeitou.dll")));
            return found ?? mods;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return mods; }
    }

    static void Take(string from, string to)
    {
        var (source, copy) = (new FileInfo(from), new FileInfo(to));
        if (!source.Exists || copy.Exists && copy.Length == source.Length && copy.LastWriteTimeUtc == source.LastWriteTimeUtc) return;
        for (int attempt = 0; ; attempt++)
            try { source.CopyTo(to, true); return; }
            catch (IOException) when (attempt < 20) { Thread.Sleep(100); }   // a sandbox that just closed, or an install under way
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Start(string kenshi, string own) => LeafHost.Start(kenshi, own);

    static string Why(Exception e) => e is TypeInitializationException { InnerException: { } inner } ? Why(inner)
        : e is TypeLoadException or MissingMemberException ? "this LEAF is made for another Meitou: " + e.Message : e.GetType().Name + ": " + e.Message;

    public static void SetLevel(string level)
    {
        Level = level;
        if (Missing is null) Apply();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Apply() => LeafHost.Apply();

    /// <summary>The look with LEAF's bones, or null when nothing on it moves. A LEAF that fails leaves the fighter as it is, with a note.</summary>
    public static LeafLook? Extend(GameData data, CharacterAppearance look, CharacterPoseSetup setup, LeafChoice choice, List<LeafItem> items, List<string> notes)
    {
        if (Missing is not null || setup.Animal) return null;
        try { return Extend(data, look, setup, choice, items); }
        catch (Exception e) { notes.Add("LEAF: " + Why(e)); return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static LeafLook? Extend(GameData data, CharacterAppearance look, CharacterPoseSetup setup, LeafChoice choice, List<LeafItem> items) => LeafHost.Extend(data, look, setup, choice, items);

    static FileStream? s_place;

    /// <summary>A LEAF folder of this sandbox's own; a second sandbox open at the same time gets the next one.</summary>
    static string OwnFolder()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PZASandbox");
        for (int n = 1; ; n++)
        {
            var folder = Path.Combine(root, "leaf" + n, "mods", "LEAFMeitou");
            Directory.CreateDirectory(folder);
            try { s_place = new FileStream(Path.Combine(folder, "in use"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); return folder; }
            catch (IOException) when (n < 16) { }
        }
    }
}

public static class LeafHost
{
    static readonly object s_lock = new();
    static readonly LeafSettings s_settings = new();

    public static void Start(string kenshi, string own)
    {
        Leaf.LogSink = line => LeafDoor.Log?.Invoke(line);
        CoreLoader.Install(own);
        Leaf.SetFolders(own);
        Leaf.KenshiDir = kenshi;   // the rules of the mods that are on, from their leaf.json files
        LeafMod.Settings = s_settings;
        s_settings.Liveliness = LeafDoor.Level;
        LeafLive.PrepareIni();
        if (!Leaf.LoadCore()) { LeafDoor.Missing = "leafcore did not load"; return; }
        LeafLive.Apply(s_settings, "start");
        HairConfig.Set(s_settings.HairPhysics, s_settings.HairBeards);
        States.RulesOn = false;                // they read the running game
        RigStore.AsyncDuringPlay = false;
        ClothChar.WorldWind = (_, _, scale) => Wind(scale);
        CapeChar.WorldWindFor = null;
        CapeChar.WorldWind = (_, scale) => Wind(scale);
        Leaf.On = true;
        (LeafDoor.Version, LeafDoor.Missing) = (Leaf.ModVersion, null);
    }

    public static void Apply()
    {
        s_settings.Liveliness = LeafDoor.Level;
        LeafLive.Apply(s_settings, "sandbox");
    }

    /// <summary>Metres per second and where to, with a slow gust in it.</summary>
    public static Vector3 Blowing()
    {
        float t = (float)ClothClock.GameSeconds;
        return new Vector3(0.8f, 0, 0.6f) * MathF.Max(LeafDoor.WindSpeed, 0) * (1 + 0.35f * MathF.Sin(t * 1.7f) + 0.15f * MathF.Sin(t * 4.3f));
    }

    /// <summary>The push LEAF's own formula gives this wind on cloth and capes.</summary>
    public static Vector3 Wind(float scale) => Blowing() is var w && w.Length() is > 0 and var speed ? w / speed * PZA.LEAF.Meitou.Cloth.Wind.BonePushMagnitude(speed, 1, 0.6f, scale, 1) : default;

    /// <summary>The look with LEAF's bones, or null when nothing on it moves; <paramref name="items"/> gets everything LEAF could move, still or not.</summary>
    public static LeafLook? Extend(GameData data, CharacterAppearance look, CharacterPoseSetup setup, LeafChoice choice, List<LeafItem> items)
    {
        lock (s_lock)
        {
            var rigs = data.Rigs;
            var bodyMesh = rigs.FindMesh(look.BodyMesh) ?? throw new FileNotFoundException($"body mesh {look.BodyMesh} not found");
            if (rigs.BodySkeletonName(bodyMesh) is not { } skel || rigs.Find(skel) is not { } skelPath) return null;
            var body = setup.Rig;
            var cloths = new List<ClothRig>();
            var strands = new List<BeadSpec>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int used = body.BoneCount;
            bool Take(string name, string kind, string mesh, int bones)
            {
                items.Add(new LeafItem(name, kind, mesh));
                if (!choice.On || choice.Still.Contains(mesh) || used + bones > Leaf.MaxBones) return false;
                used += bones;
                return true;
            }

            var picked = new List<(CharacterPart Part, string Path, ClothChoice Choice)>();
            foreach (var part in look.Parts)
            {
                if (part.Mode != AttachMode.SharedSkeleton || rigs.FindMesh(part.Mesh) is not { } path || !File.Exists(path) || !seen.Add(Path.GetFileName(path))) continue;
                var c = ClothDecide.Of(part, path, body, skel);
                if (c.Kind != ClothKind.Skip) picked.Add((part, path, c));
            }
            // LEAF's own order: garments, then heads and strips, then beads, then packs. The skeleton has room for 255 bones.
            static int Order(ClothKind k) => k switch { ClothKind.Cape or ClothKind.Cloth => 0, ClothKind.Pack => 3, _ => 1 };
            foreach (var (part, path, c) in picked.OrderBy(p => Order(p.Choice.Kind)))
            {
                string worn = Path.GetFileName(path), name = part.Record.Name;
                if (c.Kind == ClothKind.Hair)
                {
                    bool beard = part.Slot == AttachSlot.Beard;
                    if (HairRig.Spec(path, beard, body, bodyMesh, out _) is { } hair && Take(name, beard ? "beard" : "hair", worn, hair.Bones.Length)) strands.Add(hair);
                    continue;
                }
                if (c.Kind == ClothKind.Cape && c.RigMesh is { } rm && rigs.FindMesh(rm) is { } rigMesh && HandRig.Spec(worn, rigMesh, body, skel, out _) is { } hand)
                {
                    if (Take(name, "hand-made cape", worn, hand.Bones.Length)) strands.Add(hand);
                    continue;
                }
                if (RigStore.Cloth(path, skel, skelPath, RigStore.KindOf(c.Kind), c.Class, c.Material, rigs.Find, c.ForceSheet, c.PinMode, c.WrapGrids, c.Regions) is not { } cloth) continue;
                if (Take(name, c.Kind switch { ClothKind.Pack => "backpack straps", ClothKind.Head => "headwear tails", ClothKind.Strips => "loose strips", _ => "cloth" }, worn, cloth.Nc)) cloths.Add(cloth);
            }
            foreach (var bead in BeadSpecs.For(look, rigs, body, skel))
                if (Take("Prayer beads", "beads", bead.WornName, bead.Bones.Length)) strands.Add(bead);
            var sashes = new List<(CharacterPart, string, string)>();
            foreach (var spec in choice.On ? WeaponSash.For(look, rigs, body, skel) : [])
            {
                // Left still it is worn all the same: LEAF is what puts it on the weapon.
                if (spec.Tag is not SashInfo info || used + spec.Bones.Length > Leaf.MaxBones || rigs.FindMesh(info.Rule.Rig) is not { } source || data.Db.Find(info.RecordId) is not { } weapon) continue;
                items.Add(new LeafItem(weapon.Name, info.Cord is null ? "weapon sash" : "weapon cord", info.Rule.Rig));
                used += spec.Bones.Length;
                strands.Add(spec);
                sashes.Add((new CharacterPart { Record = weapon, Mesh = source, Field = "mesh", Mode = AttachMode.SharedSkeleton, Slot = AttachSlot.Belt, Material = info.Rule.Material is { } id ? data.Db.Find(id) : null },
                    spec.RigMeshPath, source));
            }
            if (cloths.Count + strands.Count == 0 || RigStore.Extended(body, cloths, strands, null) is not { } ext) return null;
            CapeChar.NoteBodySkel(ext, skelPath);

            // The posture layers were made for the shorter skeleton.
            var held = new List<(LayerDef, float)>();
            foreach (var (def, time) in setup.Fixed)
                foreach (var n in new[] { "postures", "neck set", "shoulder set" })
                    if (ReferenceEquals(body.Layer(data.Db, n), def) && ext.Rig.Layer(data.Db, n) is { } mine) { held.Add((mine, time)); break; }
            var meshFor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in ext.Segments) meshFor[s.Cloth.WornName] = s.RigMeshPath;
            foreach (var s in ext.Beads) meshFor[s.Spec.WornName] = s.RigMeshPath;
            return new LeafLook
            {
                Ext = ext, MeshFor = meshFor, BodySkeleton = skelPath, Sashes = [.. sashes.Select(x => (x.Item1, ext.Beads.First(b => b.Spec.Tag is SashInfo i && i.RecordId == x.Item1.Record.StringId).RigMeshPath, x.Item3))], Still = choice.Still,
                Packs = [.. look.Parts.Where(p => p.Mode == AttachMode.SharedSkeleton && ClothDecide.IsPack(p)).Select(p => rigs.FindMesh(p.Mesh)).OfType<string>()],
                Setup = new CharacterPoseSetup { Rig = ext.Rig, Shape = RigStore.PadFor(setup.Shape, ext.Rig.BoneCount), GroundOffset = setup.GroundOffset, Fixed = held, Idle = setup.Idle },
            };
        }
    }
}

/// <summary>One fighter's moving cloth. Steps after the pose, as LEAF does in the game.</summary>
public sealed class LeafDrive : IDisposable
{
    static double s_clock = 10;
    static long s_tick = 300;

    readonly Fighter _fighter;
    readonly LeafLook _look;
    readonly object _asset = new(), _state = new();
    readonly List<ClothChar> _cloth = [];
    readonly Matrix4x4[] _before;
    readonly List<SashDrive> _sashes = [];

    public LeafDrive(Fighter f, LeafLook look)
    {
        (_fighter, _look, _before) = (f, look, new Matrix4x4[look.Ext.Rig.BoneCount]);
        var caps = Colliders();
        foreach (var s in look.Ext.Segments)
            if (ClothChar.Create(look.Ext, s, _asset, long.MinValue) is { } c)
            {
                if (!s.Cloth.Pack && caps.Length > 0) c.SetExtraCaps(caps, this);
                _cloth.Add(c);
            }
        foreach (var s in look.Ext.Beads)
            if (s.Spec.Tag is SashInfo info) _sashes.Add(new SashDrive(f, look, s, info));
    }

    /// <summary>How many garments LEAF stopped after a fault.</summary>
    public int Stopped => _cloth.Count(c => c.Off);

    /// <summary>The worn backpack and the weapons that are put away, for the cloth to lie on.</summary>
    LeafBoneCap[] Colliders()
    {
        var list = new List<LeafBoneCap>();
        byte[] skeleton = File.ReadAllBytes(_look.BodySkeleton);
        foreach (var path in _look.Packs)
            foreach (var cap in LookColliders.PackCaps(path, skeleton, _look.Ext.Nb, out _))
                if (list.Count < LeafCore.MaxExtraCaps) list.Add(cap);
        foreach (var p in _fighter.Parts)
            if (p is { WeaponRecord: not null, Point: "back" or "back2" or "hip", MeshPath: { } mesh } && p.Bone < _look.Ext.Nb && list.Count < LeafCore.MaxExtraCaps
                && LookColliders.WeaponCap(mesh, p.Bone, p.Offset, _look.Ext.Body) is { } weapon) list.Add(weapon.Cap);
        return [.. list];
    }

    Vector3 _gone, _air;

    public void Step(Matrix4x4[] skin, in Matrix4x4 place, float dt, Matrix4x4[] attach, bool drawn)
    {
        _gone += Vector3.TransformNormal(_fighter.Ahead, place) is var ahead && ahead.LengthSquared() > 1e-6f ? Vector3.Normalize(ahead) * (LeafDoor.Travel * 10 * dt) : default;
        var world = place * Matrix4x4.CreateTranslation(_gone);
        // Hair and beads take the game's weather, which is not here; the air that passes a wearer moving the other way is the same wind to them.
        _air -= LeafHost.Blowing() * (10 * dt);
        var airborne = world * Matrix4x4.CreateTranslation(_air);
        s_clock += dt;
        if (Measure) _still = (Matrix4x4[])skin.Clone();
        ClothClock.SetForCheck(s_clock, s_tick = (long)(s_clock * ClothClock.TickRate), paused: false);
        foreach (var c in _cloth) c.Step(skin, _before, world);
        foreach (var s in _sashes) s.Step(skin, world, attach, drawn, _still);
        foreach (var s in _look.Ext.Beads)
        {
            if (s.Spec.Kind == WeaponSash.Kind) continue;
            if (s.Spec.Kind == HandRig.Kind) CapeChar.StepFn(_state, _asset, _look.Ext, s, skin, _before, world);
            else if (s.Spec.Kind == HairRig.Kind) HairRig.StepFn(_state, _asset, _look.Ext, s, skin, _before, airborne);
            else BeadChar.StepFn(_state, _asset, _look.Ext, s, skin, _before, airborne);
        }
        skin.CopyTo(_before, 0);
        if (Measure) Compare(skin);
    }

    // ---- For the self-check
    public bool Measure;
    /// <summary>Millimetres: how far the loosest bone is from where it would hang without LEAF, and its largest move in one step.</summary>
    public float Away, Jump;
    public bool Broken;
    public string JumpAt = "";
    public string? Trace;
    int _steps;
    Matrix4x4[]? _still;
    Vector3[]? _last;

    void Compare(Matrix4x4[] skin)
    {
        var rig = _look.Ext.Rig;
        var bind = (Vector3[])rig.BindPosition.Clone();
        foreach (var s in _sashes) s.Info.Bind.CopyTo(bind, s.Segment.Base);   // these are placed from the weapon's own space
        var now = new Vector3[rig.BoneCount];
        for (int h = _look.Ext.Nb; h < now.Length; h++)
        {
            now[h] = Vector3.Transform(bind[h], skin[h]);
            if (!float.IsFinite(now[h].LengthSquared())) { Broken = true; continue; }
            if (_still is not null) Away = MathF.Max(Away, Vector3.Distance(now[h], Vector3.Transform(bind[h], _still[h])) * 100);
            if (Trace == rig.ByHandle[h]?.Name && _last is not null) Console.WriteLine($"    step {_steps}: {Trace} moved {Vector3.Distance(now[h], _last[h]) * 100:0.00} mm");
            if (_last is not null && Vector3.Distance(now[h], _last[h]) * 100 is var move && move > Jump) (Jump, JumpAt) = (move, $"{rig.ByHandle[h]?.Name} at step {_steps}");
        }
        _last = now;
        _steps++;
    }

    public void Dispose() { foreach (var c in _cloth) c.Retire(); }
}

/// <summary>
/// One weapon's sash. LEAF finds the weapon in Meitou's renderer, which is not here, so this hands LEAF's chain and cord solvers the weapon part
/// that shows now; the colliders, the per-link rules and the solvers are LEAF's.
/// </summary>
sealed class SashDrive(Fighter f, LeafLook look, BeadSegment segment, SashInfo info)
{
    delegate int BodyCaps(ExtRig ext, Matrix4x4[] bones, in Matrix4x4 world, Span<BodyCapsule> to);
    delegate int WeaponCaps(LeafJsonRules.SashCollider[]? colliders, in Matrix4x4 attach, in Matrix4x4 world, float scale, Span<BodyCapsule> to, int n);
    static readonly BodyCaps? s_body = Own<BodyCaps>("BuildCapsules");
    static readonly WeaponCaps? s_weapon = Own<WeaponCaps>("AppendWeaponColliders");
    static T? Own<T>(string name) where T : Delegate =>
        typeof(SashChar).GetMethod(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic) is { } m ? (T?)Delegate.CreateDelegate(typeof(T), m, false) : null;

    public readonly SashInfo Info = info;
    public readonly BeadSegment Segment = segment;
    readonly bool _still = look.Still.Contains(info.Rule.Rig);
    BodyChainDriver? _chain;
    SashCord? _cord;
    ChainLinkConfig[] _put = [], _held = [];
    int _at = -2;
    bool _drawn;

    public void Step(Matrix4x4[] skin, in Matrix4x4 world, Matrix4x4[] attach, bool drawn, Matrix4x4[]? measure)
    {
        int at = -1;
        for (int i = 0; i < f.Parts.Count && at < 0; i++)
            if (f.Parts[i] is { Bone: >= 0, WeaponRecord: { } w } p && w.StringId == Info.RecordId && f.Visible(p, drawn) && WeaponSash.FollowsField(Info.Rule.FollowSheath, p.Field)) at = i;
        if (at != _at)
        {
            _cord?.Restart();
            if (at >= 0 && Info.Rule.Settle > 0) _chain?.SoftRestart(Info.Rule.Settle); else _chain?.Restart();
            _at = at;
        }
        var mine = skin.AsSpan(Segment.Base, Segment.Count);
        if (at < 0) { mine.Fill(Matrix4x4.CreateScale(0)); return; }
        var on = Matrix4x4.CreateTranslation(Info.Rule.At) * attach[at];
        mine.Fill(on);
        measure?.AsSpan(Segment.Base, Segment.Count).Fill(on);
        if (_still) return;

        float scale = MathF.Sqrt(world.M21 * world.M21 + world.M22 * world.M22 + world.M23 * world.M23);
        Span<BodyCapsule> caps = stackalloc BodyCapsule[16 + LeafJsonRules.SashMaxColliders];
        int n = Info.Rule.CollideBody && s_body is not null ? s_body(look.Ext, skin, world, caps) : 0;
        if (s_weapon is not null) n = s_weapon(Info.Rule.Colliders ?? Info.AutoColliders, attach[at], world, scale, caps, n);
        if (Info.Cord is { } net)
        {
            _cord ??= new SashCord(net, Info.Bind, Segment.Base, Info.Rule.Hang, Info.Rule.Damping, Info.Rule.Wind, Info.Rule.Radius,
                Info.Rule.KeepSide && Info.Rule.Colliders is { } side ? side.Select(c => (c.A, c.B)).ToArray() : default);
            _cord.Step(skin, on, world, ClothClock.GameSeconds, caps[..n], Info.Rule.Wind > 0 ? LeafHost.Wind(scale) : default);
            return;
        }
        bool held = f.Parts[at].Shown is WeaponShown.Drawn or WeaponShown.BackDrawn or WeaponShown.RangedDrawn;
        if (_chain is null)
        {
            int b0 = Segment.Base;
            var follows = new int[skin.Length];
            Array.Fill(follows, -1);
            Info.Follows.CopyTo(follows, b0);
            var bind = new Vector3[skin.Length];
            Info.Bind.CopyTo(bind, b0);
            (_put, _held) = (WeaponSash.ResolveConfigs(Info.Rule, Info.LinkNames, false), WeaponSash.ResolveConfigs(Info.Rule, Info.LinkNames, true));
            _chain = new BodyChainDriver([.. Info.Links.Select(l => new ChainLink(l.Bone + b0, l.Child + b0, l.Up, l.Anchor + b0, l.Length, l.Chain))], follows, bind,
                ChainSpring.ForSash(Info.Rule.Stiffness, Info.Rule.Damping, Info.Rule.MaxSwing), Info.Rule.Hang);
            _drawn = !held;
        }
        if (held != _drawn) _chain.SetConfig((_drawn = held) ? _held : _put, Info.Rule.UseLinkCollision);
        _chain.Step(skin, world, ClothClock.GameSeconds, caps[..n], (held ? _held : _put).Any(c => c.Wind > 0) ? LeafHost.Wind(scale) : default);
    }
}
