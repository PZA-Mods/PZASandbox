// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The self-check: real records, real clips and the real ragdoll, no window and no graphics card.

using System.Diagnostics;
using System.Numerics;

namespace PZA.Sandbox;

static partial class Check
{
    static int s_bad;

    static void That(bool ok, string what)
    {
        Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
        if (!ok) s_bad++;
    }

    static bool Finite(Stage s) => s.BonePosition.All(p => float.IsFinite(p.X + p.Y + p.Z) && p.Length() < 4000);
    static float Height(Stage s, string bone) => Vector3.Transform(s.BonePosition[s.Fighter!.BoneMap[bone]], s.Placement).Y;
    static void Run(Stage s, float seconds) { for (int i = 0; i < seconds * 60; i++) s.Update(1f / 60); }

    public static int Run(GameData data, string? ragdollFolder, string? onlyRace)
    {
        var clock = Stopwatch.StartNew();
        Console.WriteLine($"{data.Races.Count} races, {data.Outfits.Count} outfits, {data.Weapons.Count} weapons, {data.Attacks.Count} attacks");
        That(data.Races.Count > 0 && data.Outfits.Count > 0 && data.Weapons.Count > 0 && data.Attacks.Count > 0, "the game's records were found");
        using var stage = new Stage(data, ragdollFolder);
        Console.WriteLine($"ragdoll extras: {stage.ClipBankNote}");
        var blade = data.Weapons.FirstOrDefault(w => w.Label == "Katana") ?? data.Weapons[0];

        Console.WriteLine("Races: dressed, armed, idle, hit in the chest");
        foreach (var race in data.Races.Where(r => onlyRace is null || r.Label.Contains(onlyRace, StringComparison.OrdinalIgnoreCase)))
            foreach (bool female in race.Record!.GetBool("single gender") ? [false] : new[] { false, true })
            {
                string who = $"{race.Label}, {(female ? "female" : "male")}";
                try
                {
                    var f = Fighter.Build(data, new FighterSpec(race.Record, female, null, 1, blade.Record));
                    stage.SetFighter(f);
                    bool idle = stage.SetClip(new ClipRef("", f.Setup.Idle));
                    Run(stage, 0.2f);
                    float before = Height(stage, "Bip01 Head");
                    stage.Hit(new Blow("Bip01 Spine2", Vector3.UnitZ, 40, false));
                    Run(stage, 0.1f);
                    bool reacts = stage.RagdollRig is not null;
                    var body = f.Parts[0];
                    That(idle && reacts && Finite(stage) && before is > 10 and < 35 && body.Image is not null && f.Notes.Count == 0,
                        $"{who}: {f.Parts.Count} parts, head at {before / 10:0.00} m{(idle ? "" : ", no idle clip")}{(reacts ? "" : ", no ragdoll")}{(f.Notes.Count > 0 ? ", " + string.Join("; ", f.Notes) : "")}");
                }
                catch (Exception e) { That(false, $"{who}: {e.GetType().Name} {e.Message}"); }
            }

        Console.WriteLine("Grounds: knocked out, then up again");
        var human = data.Races.FirstOrDefault(r => r.Label == "Greenlander") ?? data.Races[0];
        var fighter = Fighter.Build(data, new FighterSpec(human.Record!, false, null, 1, blade.Record));
        stage.SetFighter(fighter);
        stage.SetClip(new ClipRef("", fighter.Setup.Idle));
        // Once by Meitou's own ragdoll, which moves the body down a slope or off the ledge, and once by Active Ragdoll's collapse alone.
        foreach (bool own in new[] { true, false })
        for (int a = 0; a < 7; a++)
        {
            Stage.OwnRagdolls = own;
            stage.SetArena(MainForm.MakeArena(a, data));
            Run(stage, 0.3f);
            float stood = Height(stage, "Bip01 Head") - stage.Position.Y;
            stage.KnockOut(Vector3.UnitZ, 60);
            Run(stage, 3f);
            float lay = Height(stage, "Bip01 Head") - stage.Position.Y;
            bool handed = stage.OwnHas;
            var pelvis = Vector3.Transform(stage.BonePosition[fighter.BoneMap["Bip01 Pelvis"]], stage.Placement);
            float ground = stage.GroundUnder(pelvis);
            bool above = pelvis.Y > ground - 1f;
            stage.GetUp();
            Run(stage, 4f);
            float up = Height(stage, "Bip01 Head") - stage.Position.Y;
            That(Finite(stage) && handed == own && lay < stood - 6 && above && MathF.Abs(up - stood) < 3,
                $"{stage.Arena.Name} ({(handed ? "Meitou's ragdoll" : "Active Ragdoll alone")}): head {stood / 10:0.00} m, down {lay / 10:0.00}, up again {up / 10:0.00}{(above ? "" : ", FELL THROUGH")}");
        }

        Console.WriteLine("Clips");
        stage.SetArena(Arena.Flat());
        var clips = data.ClipsOf(fighter.Look, fighter.Rig);
        var bad = new List<string>();
        foreach (var c in clips)
        {
            if (!stage.SetClip(c)) { bad.Add(c.Name); continue; }
            foreach (float part in new[] { 0f, 0.37f, 0.8f }) { stage.ClipTime = stage.Clip!.Clip.Length * part; stage.Update(0); if (!Finite(stage)) { bad.Add(c.Name + " (broken pose)"); break; } }
        }
        That(clips.Count > 100 && bad.Count == 0, $"{clips.Count} game clips play{(bad.Count > 0 ? "; not: " + string.Join(", ", bad.Take(12)) : "")}");
        var known = clips.Select(c => c.Name).ToHashSet();
        var missing = data.Attacks.Where(a => !known.Contains(a.Name)).Select(a => a.Name).Distinct().ToList();
        Console.WriteLine($"  note  {data.Attacks.Count - missing.Count} of {data.Attacks.Count} attacks have a clip this race can play");

        using var library = new ClipLibrary();
        foreach (var r in ClipLibrary.DefaultRoots()) library.Add(r);
        if (library.Roots.Count > 0)
        {
            var files = library.List();
            string body = ClipLibrary.BodyOf(stage.Fighter!);
            var lab = ClipLibrary.Once(files, body);
            That(lab.Count > 0 && lab.DistinctBy(c => (c.Source, c.Name.ToLowerInvariant())).Count() == lab.Count, $"every move of {files.Count} files is listed once a mod for {body}: {lab.Count}, {lab.Count(c => ClipLibrary.BodyOf(c.File!) == body)} of them made for it");
            int plays = 0;
            foreach (var c in lab.Take(40)) if (stage.SetClip(c)) { stage.Update(0); if (Finite(stage)) plays++; }
            That(plays > 0, $"{lab.Count} exported clips listed, {plays} of the newest {Math.Min(40, lab.Count)} play on this fighter");
            Reload(stage, lab);
        }
        Console.WriteLine($"{(s_bad == 0 ? "PASS" : $"FAIL ({s_bad})")} in {clock.Elapsed.TotalSeconds:0} s");
        return s_bad == 0 ? 0 : 1;
    }

    /// <summary>How well the ragdoll's bodies cover the visible body, over many rolled heights: with the rest pose the mod hands over, and with the shaped one.</summary>
    public static int Offsets(GameData data, string? folder)
    {
        using var stage = new Stage(data, folder);
        Console.WriteLine("race / seed            head m   as the mod does: mean, worst cm          with body sliders: mean, worst cm");
        foreach (var name in new[] { "Greenlander", "Shek", "Hive Worker Drone" })
            foreach (int seed in new[] { 1, 2, 3, 4, 5, 6 })
            {
                var race = data.Races.First(r => r.Label == name).Record!;
                var f = Fighter.Build(data, new FighterSpec(race, false, null, seed, null));
                string line = $"{name,-18} {seed}";
                foreach (bool shaped in new[] { false, true })
                {
                    stage.RestWithShape = shaped;
                    stage.SetFighter(f);
                    stage.SetClip(new ClipRef("idle_stand_relax", "idle_stand_relax"));
                    Run(stage, 0.1f);
                    if (!shaped) line += $"   {Height(stage, "Bip01 Head") / 10:0.00}";
                    stage.Hit(new Blow("Bip01 L Hand", Vector3.UnitZ, 5, false));   // a tap: the pose stays the clip's
                    Run(stage, 0.05f);
                    line += stage.BodyOffsets() is { } o ? $"   {o.Mean,5:0.0} {o.Worst,6:0.0} {o.Bone,-18}" : "   no ragdoll";
                }
                Console.WriteLine(line);
            }
        Console.WriteLine("A hard blow (150) to the pelvis, Shek seed 1: mean and worst gap in cm, and how much lower the pelvis body is than the visible pelvis");
        var shek = Fighter.Build(data, new FighterSpec(data.Races.First(r => r.Label == "Shek").Record!, false, null, 1, null));
        stage.RestWithShape = false;
        stage.SetFighter(shek);
        stage.SetClip(new ClipRef("idle_stand_relax", "idle_stand_relax"));
        Run(stage, 0.1f);
        stage.Hit(new Blow("Bip01 Pelvis", Vector3.UnitZ, 150, false));
        for (int i = 1; i <= 90; i++)
        {
            stage.Update(1f / 60);
            if (i % 6 != 0 || stage.BodyOffsets() is not { } o) continue;
            var pelvis = stage.Debug!.Bodies.First(b => b.Bone == "Bip01 Pelvis");
            Console.WriteLine($"  {i / 60f:0.00} s  {o.Mean,5:0.0} {o.Worst,6:0.0} {o.Bone,-18} pelvis {(pelvis.TargetCentre.Y - pelvis.Position.Y) * 10,5:0.0} below its target   {stage.State}, blend {stage.Debug.Blend:0.00}");
        }
        return 0;
    }

    /// <summary>
    /// Smoothness, as the window shows it: the largest frame-to-frame move of any bone in the idle, and after a hit how many frames stand still
    /// or jump while the body moves; with even frames, with a 144 Hz screen's, with the uneven ones a Windows timer gives, and in slow motion.
    /// </summary>
    public static int Smoothness(GameData data, string? folder)
    {
        using var stage = new Stage(data, folder);
        bool good = true;
        Console.WriteLine("Smoothness");
        var race = data.Races.First(r => r.Label == "Greenlander").Record!;
        var frames = new (string Name, float[] Dt)[] { ("even 60 Hz", [1 / 60f]), ("144 Hz", [1 / 144f]), ("uneven timer", [.0156f, .0156f, .0312f, .0140f, .0172f, .0156f, .0333f]), ("quarter speed", [1 / 240f]) };
        foreach (var (name, dts) in frames)
        {
            stage.SetFighter(Fighter.Build(data, new FighterSpec(race, false, null, 1, null)));
            stage.SetClip(new ClipRef("idle_stand_relax", "idle_stand_relax"));
            Run(stage, 0.2f);
            float idle = 0;
            var last = (System.Numerics.Vector3[])stage.BonePosition.Clone();
            for (int i = 0; i < 120; i++)
            {
                stage.Update(dts[i % dts.Length]);
                for (int b = 0; b < last.Length; b++) idle = MathF.Max(idle, System.Numerics.Vector3.Distance(last[b], stage.BonePosition[b]) * 100);
                last = (System.Numerics.Vector3[])stage.BonePosition.Clone();
            }
            if (name == "even 60 Hz")
                foreach (var (n, h) in stage.Fighter!.BoneMap)
                {
                    float m = 0; var was = stage.BonePosition[h];
                    for (int i = 0; i < 8; i++) { stage.Update(1 / 60f); m = MathF.Max(m, System.Numerics.Vector3.Distance(was, stage.BonePosition[h]) * 100); was = stage.BonePosition[h]; }
                    if (m > 5) Console.WriteLine($"        {n}: {m:0} mm");
                }
            stage.Hit(new Blow("Bip01 Spine1", Vector3.UnitZ, 90, false));
            int hand = stage.Fighter!.BoneMap["Bip01 R Hand"], still = 0, jump = 0, seen = 0;
            var speeds = new List<float>();
            for (float t = 0; t < 0.8f;)
            {
                float dt = dts[seen++ % dts.Length]; t += dt;
                var was = stage.BonePosition[hand];
                stage.Update(dt);
                speeds.Add(System.Numerics.Vector3.Distance(was, stage.BonePosition[hand]) / dt);
            }
            for (int i = 1; i + 1 < speeds.Count; i++)
            {
                float around = (speeds[i - 1] + speeds[i + 1]) / 2;
                if (around > 1 && speeds[i] < around * 0.3f) still++;
                if (speeds[i] > 1 && speeds[i] > around * 2.5f) jump++;
            }
            // A hand that turns round slows down for a frame or two, so a few are natural.
            bool ok = idle < 5 && still + jump <= Math.Max(2, speeds.Count * 0.03f);
            good &= ok;
            Console.WriteLine($"  {(ok ? "ok   " : "WRONG")} {name,-14} idle moves up to {idle:0.0} mm a frame; after a hit {still} frames stand still, {jump} jump, of {speeds.Count}");
        }
        return good ? 0 : 1;
    }

    /// <summary>What the game's makers and slots hold, for the gear picker.</summary>
    public static int Gear(GameData data)
    {
        foreach (var m in data.Db.OfType(Meitou.Data.Fcs.FcsRecordType.WeaponManufacturer))
            Console.WriteLine($"{m.Name} [{m.StringId}]: " + string.Join(", ", m.GetReferences("weapon models").OrderByDescending(r => r.Values.Value0).Take(3).Select(r => $"{data.Db.Find(r.TargetStringId)?.Name} {r.Values.Value0} [{r.TargetStringId}]")));
        foreach (var g in data.Db.OfType(Meitou.Data.Fcs.FcsRecordType.Armour).GroupBy(a => (Meitou.Data.Characters.AttachSlot)a.GetInt("slot", 5))) Console.WriteLine($"{g.Key}: {g.Count()} e.g. {string.Join(", ", g.Take(4).Select(x => x.ShownName()))}");
        Console.WriteLine("backpacks: " + string.Join(", ", data.Db.OfType(Meitou.Data.Fcs.FcsRecordType.Container).Take(12).Select(x => x.Name + "/" + x.GetInt("slot", -1))));
        var lib = Meitou.Data.Gameplay.AnimationLibrary.FromDatabase(data.Db);
        foreach (var cat in new[] { 0, 1, 2, 3, 4, 8 })
        {
            var st = new Meitou.Data.Gameplay.AnimationStance { Right = Meitou.Data.Gameplay.HandHold.OfCategory(cat), Combat = true };
            Console.WriteLine($"kind {st.Right.Weapon}: idles {string.Join(", ", lib.CombatIdles(st).Select(x => $"{lib.Definitions[x.Index].Name} [{lib.Definitions[x.Index].Clip}] {x.Weight:0.00}"))}; guard {(lib.CombatGuard(st, 0) is >= 0 and var g ? lib.Definitions[g].Clip : "-")}, moving {(lib.CombatGuard(st, 10) is >= 0 and var h ? lib.Definitions[h].Clip : "-")}; plain idles {string.Join(", ", lib.Idles(st with { Combat = false }).Take(4).Select(x => lib.Definitions[x.Index].Clip))}");
        }
        foreach (var t in data.Db.OfType(Meitou.Data.Fcs.FcsRecordType.CombatTechnique).Select(Meitou.Data.Gameplay.Combat.CombatTechnique.From).Where(t => !t.Disabled && t.Animal == 0).Where((_, i) => i % 14 == 0))
            Console.WriteLine($"{t.Name} | {t.AnimName} | {t.Kinds} block {t.IsBlock} dist {t.AttackDistance} strike {t.StrikeProgress(1):0.00} frames {t.NumFrames} blows {t.Blows} chance {t.Chance}");
        return 0;
    }

    /// <summary>How the weapon lies in the right hand: the handle's distance from the middle of the palm and from the hand bone, along and off the blade's line.</summary>
    public static int Grip(GameData data, string? folder)
    {
        var lab = new ClipLibrary();
        foreach (var root in ClipLibrary.DefaultRoots()) lab.Add(root);
        var exports = lab.List().Take(12).ToList();
        foreach (var name in new[] { "Greenlander", "Shek", "Hive Worker Drone", "Skeleton", "quack" })
        {
            if (data.Races.FirstOrDefault(r => r.Label.Contains(name, StringComparison.OrdinalIgnoreCase) || r.Record!.StringId.Contains(name)) is not { } race) { Console.WriteLine("no " + name); continue; }
            var f = Fighter.Build(data, new FighterSpec(race.Record!, false, null, 1, data.Weapons.First(w => w.Label.StartsWith("Katana")).Record));
            int hand = f.BoneMap["Bip01 R Hand"], prop = f.BoneMap["Bip01 Prop2"], arm = f.BoneMap["Bip01 R Forearm"];
            var body = f.Parts[0];
            var palm = Vector3.Zero; int n = 0;
            foreach (var v in body.Vertices) if ((v.Bones & 255) == hand && v.Weights.X > 0.9f) { palm += v.Position; n++; }
            palm /= Math.Max(n, 1);
            Console.WriteLine($"{race.Label}: {n} hand points; rest: palm to hand bone {Vector3.Distance(palm, f.Rig.BindPosition[hand]) * 10:0.0} cm, prop to hand bone {Vector3.Distance(f.Rig.BindPosition[prop], f.Rig.BindPosition[hand]) * 10:0.0} cm");
            var skin = new Matrix4x4[f.Rig.BoneCount];
            var clips = data.Attacks.Where(a => !a.Label.Contains("[block]") && !a.Label.Contains("[dodge]")).Where((_, i) => i % 9 == 0).Concat(new[] { "High level spin attack", "heavy downcut", "stand 1 sword", "sword ready", "1H Katana - 0" }.Select(c => new ClipRef(c, c))).Concat(exports);
            foreach (var clip in clips)
            {
                Meitou.Data.Characters.LayerDef? def;
                try { def = f.Clip(data, clip); } catch (Exception e) when (GameData.BadFile(e)) { continue; }
                if (def is null) continue;
                var line = "";
                foreach (bool shaped in new[] { true, false })
                {
                    float off = 0, along = 0, far = 0, angle = 0;
                    const int Steps = 12;
                    for (int k = 0; k < Steps; k++)
                    {
                        var s = f.Rig.Rent();
                        s.PoseDerived(shaped ? f.Setup.Shape : null, f.Layers(def, def.Clip.Length * k / Steps, true, 0), overrides: null, pitch: (0f, 0f));
                        s.WriteSkin(skin);
                        var at = s.TagTransform(prop, Matrix4x4.Identity);
                        var blade = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, at));
                        var d = Vector3.Transform(palm, skin[hand]) - at.Translation;
                        float a = Vector3.Dot(d, blade);
                        off += (d - blade * a).Length() * 10 / Steps; along += a * 10 / Steps;
                        far = MathF.Max(far, (d - blade * a).Length() * 10);
                        angle += MathF.Acos(Math.Clamp(Vector3.Dot(blade, Vector3.Normalize(s.DerivedPosition[hand] - s.DerivedPosition[arm])), -1, 1)) * 180 / MathF.PI / Steps;
                        f.Rig.Return(s);
                    }
                    line += $"  {(shaped ? "shape" : "plain")}: palm off the handle {off,4:0.0} (worst {far,4:0.0}) cm, along it {along,5:0.0}, blade to forearm {angle,3:0} deg";
                }
                Console.WriteLine($"  {(clip.File is null ? "game" : "LAB ")} {clip.Name,-34}{line}");
                var g = f.Rig.Rent();
                g.PoseDerived(null, f.Layers(def, def.Clip.Length / 2, true, 0), overrides: null, pitch: (0f, 0f));
                var inv = Quaternion.Inverse(g.DerivedRotation[hand]);
                var (gp, gq) = (Vector3.Transform(g.DerivedPosition[prop] - g.DerivedPosition[hand], inv), inv * g.DerivedRotation[prop]);
                Console.WriteLine($"  LOCAL {clip.Name}: pos ({gp.X:0.0000}, {gp.Y:0.0000}, {gp.Z:0.0000}) rot wxyz ({gq.W:0.0000}, {gq.X:0.0000}, {gq.Y:0.0000}, {gq.Z:0.0000})");
                f.Rig.Return(g);
            }
        }
        return 0;
    }

    /// <summary>LEAF on every <paramref name="every"/>th outfit: it moves while running, comes to rest standing, and never breaks.</summary>
    public static int Cloth(GameData data, string? folder, int every, int first = 0, bool list = false, string? trace = null, string? only = null, bool stand = false)
    {
        using var stage = new Stage(data, folder);
        Console.WriteLine("LEAF");
        var race = data.Races.First(r => r.Label == "Greenlander").Record!;
        int bad = 0, looks = 0, kinds = 0, still = 0;
        var found = new SortedDictionary<string, int>();
        var (seen, twitchy) = (new HashSet<string>(), 0);
        for (int i = first; i < data.Outfits.Count; i += every)
        {
            if (only is not null && data.Outfits[i].Label != only) continue;
            var f = Fighter.Build(data, new FighterSpec(race, i % 2 == 1, data.Outfits[i].Record, 1, null, new LeafChoice(true, new HashSet<string>())));
            if (LeafDoor.Missing is { } why) { Console.WriteLine("  WRONG LEAF did not start: " + why); return 1; }
            foreach (var n in f.Notes.Where(n => n.StartsWith("LEAF"))) { bad++; Console.WriteLine($"  WRONG {data.Outfits[i].Label}: {n}"); }
            foreach (var item in f.LeafItems) found[item.Kind] = found.GetValueOrDefault(item.Kind) + 1;
            if (list && f.LeafItems.Count > 0) Console.WriteLine($"  {data.Outfits[i].Label}: {string.Join(", ", f.LeafItems)}");
            if (f.LeafItems.All(x => !seen.Add(x.Mesh + f.Spec.Female))) continue;   // nothing new on this one
            stage.SetFighter(f);
            if (stage.Cloth is not { } cloth) continue;
            looks++;
            cloth.Measure = true;
            var run = data.ClipsOf(f.Look, f.Rig).FirstOrDefault(c => c.Name.StartsWith("run", StringComparison.OrdinalIgnoreCase));
            bool runs = run is not null && stage.SetClip(run);
            if (stand) stage.SetClip(new ClipRef("idle_stand_relax", "idle_stand_relax"));
            Run(stage, 1.5f);
            float moved = cloth.Away;
            stage.SetClip(new ClipRef("idle_stand_relax", "idle_stand_relax"));
            Run(stage, 3);
            (cloth.Jump, cloth.Trace) = (0, trace);
            Run(stage, stand ? 5 : 0.5f);
            bool ok = !cloth.Broken && cloth.Stopped == 0 && cloth.Away < 2500;
            if (cloth.Jump >= 10) { twitchy++; Console.WriteLine($"  note  {data.Outfits[i].Label}: {cloth.Jump:0} mm in one step while standing still ({cloth.JumpAt}): {string.Join(", ", f.LeafItems.Select(x => $"{x} [{x.Mesh}]"))}"); }
            if (moved < 1 && !stand) still++;
            if (!runs) kinds++;
            if (!ok) { bad++; Console.WriteLine($"  WRONG {data.Outfits[i].Label}: moved {cloth.Away:0} mm, at rest {cloth.Jump:0.0} mm a frame ({cloth.JumpAt}), stopped {cloth.Stopped}{(cloth.Broken ? ", broken numbers" : "")}: {string.Join(", ", f.LeafItems)}"); }
        }
        Console.WriteLine($"  found: {string.Join(", ", found.Select(k => $"{k.Value} {k.Key}"))}");
        if (kinds > 0) Console.WriteLine($"  WRONG no moving clip was found for {kinds} looks");
        bool good = bad == 0 && looks > 0 && still == 0 && kinds == 0;
        Console.WriteLine($"  {(good ? "ok   " : "WRONG")} {looks} looks with moving parts, {bad} went wrong, {still} did not move, {twitchy} twitch at rest (LEAF's own; listed above)");
        return good ? 0 : 1;
    }

    /// <summary>A copy of an exported clip written into a watched folder is noticed and plays; written again, it goes on where it was.</summary>
    static void Reload(Stage stage, List<ClipRef> lab)
    {
        if (lab.FirstOrDefault(stage.SetClipTo) is not { File: { } from } clip) { That(false, "no exported clip to try the live reload with"); return; }
        var folder = Directory.CreateTempSubdirectory("pza-sandbox-").FullName;
        try
        {
            using var watch = new ClipLibrary();
            using var seen = new ManualResetEventSlim();
            string? what = null;
            watch.Add(folder);
            watch.Changed += p => { what = p; seen.Set(); };
            var copy = Path.Combine(folder, "copy.skeleton");
            File.Copy(from, copy);
            bool noticed = seen.Wait(3000) && what == copy;
            bool plays = stage.SetClip(clip with { File = copy });
            stage.ClipTime = stage.Clip!.Clip.Length / 2;
            float at = stage.ClipTime;
            File.SetLastWriteTimeUtc(copy, DateTime.UtcNow);
            That(noticed && plays && stage.SetClip(clip with { File = copy }, keepTime: true) && stage.ClipTime == at, "a new export is noticed, plays, and keeps its place when written again");
        }
        finally { Directory.Delete(folder, true); }
        var batch = new Exports();
        for (int k = 0; k < 30; k++) batch.Wrote("clip" + k, k * 0.1);
        bool gathered = batch.Take(3.0) is null && batch.Take(3.7) is { Length: 30 } && !batch.Waiting;
        batch.Wrote("slow", 10); batch.Wrote("busy", 14);
        bool notHeldUp = batch.Take(14.1) is ["slow"] && batch.Waiting;
        That(gathered && notHeldUp && Exports.ToPlay(["a", "b"], null, true, false) is null && Exports.ToPlay(["a"], null, false, false) is null
            && Exports.ToPlay(["a"], "a", true, true) is null && Exports.ToPlay(["a"], null, true, false) == "a" && Exports.ToPlay(["a", "b"], "b", false, false) == "b",
            "a batch of exports counts once and never takes over; one new clip plays only when asked for");
    }

    static bool SetClipTo(this Stage s, ClipRef c) => s.SetClip(c);
}
