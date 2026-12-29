// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// PZASandbox.exe                 the window
// PZASandbox.exe --check         tries races, clips, grounds and hits without a window; exit code 0 when all is well
// PZASandbox.exe --smooth        only the smoothness part of the check; --offsets measures how well the physics bodies cover the fighter
// PZASandbox.exe --leaf --every 1   every garment, haircut and bead string LEAF moves, once; --first <n> starts later, for several at once
// PZASandbox.exe --update        fetches the newest version from GitHub and puts it in place; --updater checks the updater itself, without the net
// PZASandbox.exe --timing <s>    the window for some seconds, then its frame times
// PZASandbox.exe --shot <png>    one picture without showing a window (see README for its options)

using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PZA.Sandbox;

static class Program
{
    [DllImport("kernel32")] static extern bool AttachConsole(int process);

    /// <summary>The folder the running Active Ragdoll loads its extras from: beside its source in the workspace, or installed in the game.</summary>
    static string? RagdollFolder(GameData data)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            foreach (var name in new[] { "PZAMeitouActiveRagdoll-smp", "PZAMeitouActiveRagdoll" })
                if (File.Exists(Path.Combine(d.FullName, name, "mod", "data", "pd_clips.bin"))) return Path.Combine(d.FullName, name, "mod");
        var installed = Path.Combine(data.Install.Root, "mods", "PZAActiveRagdoll");
        return Directory.Exists(installed) ? installed : null;
    }

    static bool IsKenshi(string folder) => File.Exists(Path.Combine(folder, "data", "gamedata.base"));

    [STAThread]
    static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string? Arg(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        bool offsets = args.Contains("--offsets"), smooth = args.Contains("--smooth"), leaf = args.Contains("--leaf"), grip = args.Contains("--grip"), check = grip || args.Contains("--gear") || offsets || smooth || leaf || args.Contains("--own-ragdoll") || args.Contains("--check"), shot = args.Contains("--shot");
        if (args.Contains("--update") || args.Contains("--updater"))
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            return args.Contains("--update") ? Updater.Now() : Check.Updates();
        }
        if (args.Contains("--photo-list"))   // for tools/take_photos.py: where every location's picture goes and what makes Meitou take it
        {
            foreach (var p in TitlePlace.All) Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { p.Name, File = PlacePhoto.FileOf(p), Args = PlacePhoto.Arguments(p, "<PICTURE>", "<NOMODS>") }));
            return 0;
        }
        if (args.Contains("--vanilla")) Meitou.Content.ModList.UseNoMods();
        if (check || shot)
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            try
            {
                if (args.Contains("--log")) LeafDoor.Log = Console.WriteLine;
                var data = GameData.Load(Arg("--game"), Console.WriteLine);
                LeafDoor.Open(data.Install.Root);
                if (args.Contains("--own-ragdoll")) return OwnRagdoll.Probe(data);
                return args.Contains("--gear") ? Check.Gear(data) : grip ? Check.Grip(data, RagdollFolder(data)) : leaf ? Check.Cloth(data, RagdollFolder(data), int.Parse(Arg("--every") ?? "30"), int.Parse(Arg("--first") ?? "0"), args.Contains("--list"), Arg("--trace"), Arg("--only"), args.Contains("--stand")) : smooth ? Check.Smoothness(data, RagdollFolder(data)) : offsets ? Check.Offsets(data, RagdollFolder(data)) : check ? Check.Run(data, RagdollFolder(data), Arg("--race")) | Check.Smoothness(data, RagdollFolder(data)) | Check.Cloth(data, RagdollFolder(data), 30) : Shot(data, Arg);
            }
            catch (Exception e) { Console.WriteLine("FAILED: " + e); return 2; }
        }

        Updater.Tidy();
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.Dark);
        using var splash = new Form
        {
            Text = "PZA Sandbox", FormBorderStyle = FormBorderStyle.FixedSingle, ControlBox = false, StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(420, 90), BackColor = Skin.Back,
        };
        var line = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Skin.Text, Font = new Font("Segoe UI", 10f), Text = "Finding Kenshi" };
        splash.Controls.Add(line);
        var remembered = Remembered.Load();
        if (remembered.Vanilla) Meitou.Content.ModList.UseNoMods();
        GameData? loaded = null;
        Exception? failed = null;
        GameData Read(string? root) { var d = GameData.Load(root, s => splash.BeginInvoke(() => line.Text = s)); LeafDoor.Open(d.Install.Root); return d; }
        splash.Shown += async (_, _) =>
        {
            var root = Arg("--game") ?? (remembered.Game is { } g && IsKenshi(g) ? g : null);
            while (loaded is null)
            {
                try { loaded = await Task.Run(() => Read(root)); }
                catch (GameNotFound e)
                {
                    failed = e;
                    using var pick = new FolderBrowserDialog { Description = "Kenshi was not found. Pick the folder Kenshi is installed in (it holds the folders data and mods)", UseDescriptionForTitle = true };
                    do if (pick.ShowDialog(splash) != DialogResult.OK) { splash.Close(); return; }
                    while (!IsKenshi(pick.SelectedPath) && MessageBox.Show(splash, "That folder does not hold Kenshi: data\\gamedata.base is missing.", "PZA Sandbox", MessageBoxButtons.RetryCancel) == DialogResult.Retry);
                    if (!IsKenshi(pick.SelectedPath)) break;
                    remembered.Game = root = pick.SelectedPath;
                }
                catch (Exception e) { failed = e; break; }
            }
            splash.Close();
        };
        Application.Run(splash);
        if (loaded is null)
        {
            MessageBox.Show(failed?.Message ?? "The game's files did not load.", "PZA Sandbox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
        if (Arg("--menus") is { } source) return Menus(loaded, source);
        Rectangle? place = null;
        while (true)
        {
            using var stage = new Stage(loaded, RagdollFolder(loaded));
            using var second = new Stage(loaded, RagdollFolder(loaded)) { Tuning = stage.Tuning };
            using var window = new MainForm(loaded, stage, second, remembered, quiet: false);
            if (place is { } p) (window.StartPosition, window.Bounds) = (FormStartPosition.Manual, p);
            if (place is null && args.Contains("--try-reset"))   // for a check: presses Reset all by itself after 5 s
            {
                var press = new System.Windows.Forms.Timer { Interval = 5000, Enabled = true };
                press.Tick += (_, _) => { press.Stop(); window.ResetAll(); };
            }
            window.PressUpdate = args.Contains("--try-update");
            if (Arg("--timing") is not null && args.Contains("--dress"))   // for a check: another outfit every second and a half, as somebody who looks through them
            {
                var next = new System.Windows.Forms.Timer { Interval = 1500, Enabled = true };
                next.Tick += (_, _) => window.DressNext();
            }
            if (Arg("--timing") is not null && Arg("--arena") is { } ground)   // for a check: that ground, a moment after the window is there
            {
                var set = new System.Windows.Forms.Timer { Interval = 1500, Enabled = true };
                set.Tick += (_, _) => { set.Stop(); window.ArenaIndex = int.Parse(ground); };
            }
            int code = Open(window, Arg("--timing"));
            if (window.UpdateReady)
            {
                try { Updater.Swap(); }
                catch (Exception e) when (Updater.Failed(e)) { MessageBox.Show("The new version could not be put in place: " + e.Message + "\n\nThis one still works.", "PZA Sandbox", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                Updater.Restart();
                return 0;
            }
            if (window.StartAgain) { Updater.Restart(); return 0; }
            if (!window.ResetAsked) return code;
            place = window.WindowState == FormWindowState.Normal ? window.Bounds : window.RestoreBounds;
            remembered = remembered.Fresh();
            remembered.Save();
            (LeafDoor.WindSpeed, LeafDoor.Travel, Fighter.CorrectHold) = (0, 0, true);
            LeafDoor.SetLevel("Normal");
        }
    }

    /// <summary>Clicks through the lists of a real window; saves nothing.</summary>
    static int Menus(GameData data, string source)
    {
        using var stage = new Stage(data, RagdollFolder(data));
        using var second = new Stage(data, RagdollFolder(data)) { Tuning = stage.Tuning };
        using var form = new MainForm(data, stage, second, new Remembered(), quiet: true);
        int bad = 1;
        Application.ThreadException += (_, e) => { Console.WriteLine("FAILED: " + e.Exception); Environment.Exit(3); };
        form.Shown += async (_, _) => { form.Start(); try { bad = await form.CheckMenus(source); } catch (Exception e) { Console.WriteLine("FAILED: " + e); } form.Close(); };
        Application.Run(form);
        Console.WriteLine(bad == 0 ? "the lists work" : $"{bad} faults");
        return bad;
    }

    static int Open(MainForm window, string? timing)
    {
        if (timing is { } wanted)
        {
            // Measures the real window for some seconds, then closes it.
            window.FrameTimes = [];
            var end = new System.Windows.Forms.Timer { Interval = (int)(float.Parse(wanted) * 1000), Enabled = true };
            end.Tick += (_, _) => window.Close();
            // And how its memory goes meanwhile: a window that is only looked at must not grow.
            var watch = new System.Windows.Forms.Timer { Interval = 5000, Enabled = true };
            watch.Tick += (_, _) => Console.WriteLine($"memory after {window.FrameTimes.Count} frames: {GC.GetTotalMemory(false) >> 20} MB of the program's own data, {System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 >> 20} MB in all");
        }
        Application.Run(window);
        if (window.FrameTimes is { Count: > 60 } times)
        {
            var t = times.Skip(times.Count / 3).Select(x => x * 1000).Order().ToList();
            Console.WriteLine($"{t.Count} frames: middle {t[t.Count / 2]:0.0} ms, 5% {t[t.Count / 20]:0.0}, 95% {t[t.Count * 19 / 20]:0.0}, worst {t[^1]:0.0}; {t.Count(x => x > t[t.Count / 2] * 1.5f)} late");
        }
        return 0;
    }

    /// <summary>Plays a moment at a fixed 1/60 s and saves pictures of it, the window hidden off the screen.</summary>
    static int Shot(GameData data, Func<string, string?> arg)
    {
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.Dark);
        bool Flag(string name) => Environment.GetCommandLineArgs().Contains(name);
        float Number(string name, float none) => arg(name) is { } s ? float.Parse(s, CultureInfo.InvariantCulture) : none;
        Choice? Named(IReadOnlyList<Choice> list, string? name) => name is null ? null
            : list.FirstOrDefault(c => c.Record?.StringId == name) ?? list.FirstOrDefault(c => c.Label.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault(c => c.Label.Contains(name, StringComparison.OrdinalIgnoreCase)) ?? throw new KeyNotFoundException("no " + name);

        var race = arg("--race") == MainForm.OwnRace ? null : Named(data.Races, arg("--race") ?? "Greenlander")!;
        LeafDoor.WindSpeed = Number("--wind", 0);
        LeafDoor.Travel = Number("--travel", 0);
        if (arg("--liveliness") is { } level) LeafDoor.SetLevel(level);
        var spec = new FighterSpec(race?.Record, Flag("--female"), Named(data.Outfits, arg("--dress"))?.Record, (int)Number("--seed", 1), Named(data.Weapons, arg("--weapon"))?.Record, new LeafChoice(!Flag("--no-leaf"), (arg("--still") ?? "").Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase)));
        var memory = new Remembered { Race = spec.Race?.StringId ?? MainForm.OwnRace, Female = spec.Female, Outfit = spec.Outfit?.StringId, Weapon = spec.Weapon?.StringId, Seed = spec.Seed };
        if (arg("--dress-b") is { } other) memory.B = new Person { Race = MainForm.OwnRace, Outfit = Named(data.Outfits, other)?.Record?.StringId, Weapon = Named(data.Weapons, arg("--weapon-b"))?.Record?.StringId };
        using var stage = new Stage(data, RagdollFolder(data));
        using var second = new Stage(data, RagdollFolder(data)) { Tuning = stage.Tuning };
        using var form = new MainForm(data, stage, second, memory, quiet: true) { StartPosition = FormStartPosition.Manual, Location = new Point(-6000, -6000), ShowInTaskbar = false };
        if (Flag("--window")) form.Show();   // off the screen and never in front: a hidden window does not draw its controls
        form.CreateControl();
        form.PerformLayout();
        _ = form.Handle;
        form.Start();
        var fighter = Fighter.Build(data, spec);
        form.Use(fighter, data.ClipsOf(fighter.Look, fighter.Rig));
        if (Flag("--log")) PZA.ActiveRagdoll.Meitou.Core.ActiveRagdollRig.Log = Console.WriteLine;
        Console.WriteLine($"ground offset {fighter.Setup.GroundOffset:0.00}, {fighter.Setup.Fixed.Count} fixed layers");
        if (Flag("--clips")) Console.WriteLine("clips: " + string.Join(", ", data.ClipsOf(fighter.Look, fighter.Rig).Select(c => c.Name)));
        Console.WriteLine(LeafDoor.Missing is { } gone ? "LEAF is off: " + gone : $"LEAF {LeafDoor.Version}: {(fighter.LeafItems.Count == 0 ? "nothing hangs loose" : string.Join(", ", fighter.LeafItems.Select(x => $"{x} [{x.Mesh}]")))}");
        if (Flag("--parts"))
            foreach (var p in fighter.Look.Parts)
                Console.WriteLine($"part: {p.Record.Name} [{p.Record.Type}] {Path.GetFileName(p.Mesh)} field '{p.Field}' {p.Mode} slot {p.Slot} point {p.Point ?? "-"} ({(p.Point is { } at && fighter.Look.AttachmentPoints.TryGetValue(at, out var a) ? a.Bone : "no such point")}) shown {p.Shown}");
        foreach (var n in fighter.Notes) Console.WriteLine("note: " + n);
        if ((arg("--clip") ?? Path.GetFileNameWithoutExtension(arg("--clip-file"))) is { } clip && !stage.SetClip(new ClipRef(clip, clip, arg("--clip-file")))) throw new KeyNotFoundException("no clip " + clip);
        form.ArenaIndex = (int)Number("--arena", 0);
        if (arg("--place") is { } where)
        {
            var at = (arg("--spot") ?? "0.68,0.8").Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            if (arg("--spot") is null && TitlePlace.All.FirstOrDefault(p => p.Name == where) is { } dry) { var d = PlaceView.Dry(data, dry, new(at[0], at[1])); at = [d.X, d.Y]; }
            Console.WriteLine(form.GoTo(where, arg("--photo"), at[0], at[1], Flag("--grid")));
            if (Flag("--near")) form.Closer();
            if (Flag("--floors") && form.Camera.Place is { } seen)   // the buildings there, and where rays of the picture meet them
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var floors = Floors.Of(data, seen.Place).GetAwaiter().GetResult();
                Console.WriteLine($"floors in {watch.ElapsedMilliseconds} ms: {floors?.Count} buildings, {floors?.Rocks} rocks, {floors?.Seen.Length / 3} triangles to be seen: {floors?.Names}");
                var turn = System.Numerics.Matrix4x4.CreateRotationY(seen.Turn);
                var eye = seen.Origin + System.Numerics.Vector3.TransformNormal(seen.Eye, turn);
                for (float y = 0.55f; y < 1; y += 0.05f)
                    Console.WriteLine($"{y:0.00}  " + string.Join("  ", Enumerable.Range(0, 11).Select(i => floors?.Hit(eye, System.Numerics.Vector3.TransformNormal(seen.Ray(0.05f + i * 0.09f, y, 16f / 9), turn), 4000) is { } h ? $"{h.Far,5:0}{(h.Floor ? "F" : "w")}" : "     .")));
            }
        }
        form.Bodies = Flag("--bodies");
        form.Ghost = Flag("--ghost");
        form.Damage = Number("--damage", 60);
        stage.WeaponDrawn = !Flag("--sheathed");
        (form.Camera.Yaw, form.Camera.Pitch, form.Camera.Distance) = (Number("--yaw", 0.5f), Number("--pitch", 0.12f), Number("--distance", 48));

        if (arg("--switch") is { } switches)
        {
            // Puts on one outfit after another and tells what stays in memory.
            for (int i = 0; i <= int.Parse(switches); i++)
            {
                var next = Fighter.Build(data, spec with { Outfit = data.Outfits[i * 7 % data.Outfits.Count].Record });
                form.Use(next, data.ClipsOf(next.Look, next.Rig));
                for (int k = 0; k < 10; k++) form.Advance(1f / 60, 1f / 60);
                form.Draw();
                if (i % 20 != 0) continue;
                long all = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 >> 20;
                Console.WriteLine($"after {i} outfits: {all} MB in use, {GC.GetTotalMemory(true) >> 20} MB of it needed by the program's own data");
            }
        }
        string outPath = Path.GetFullPath(arg("--shot")!);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        form.Watched = arg("--at");
        int frames = (int)Number("--frames", 1), every = (int)Number("--every", 6);
        for (int i = 0; i < (int)(Number("--before", 0.5f) * 60); i++) form.Advance(1f / 60, 1);
        if (arg("--hit") is { } hit)
        {
            var at = hit.Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            form.Draw();
            Console.WriteLine(form.HitAt(new Point((int)(at[0] * form.StageSize.Width), (int)(at[1] * form.StageSize.Height)), form.StageSize) ? $"hit {stage.LastBlow!.Bone}" : "missed");
        }
        if (Flag("--ko")) stage.KnockOut(form.Camera.Forward, 60);
        if (Flag("--help-page")) form.ShowHelp();
        if (arg("--my-clips") is { } source) form.OpenMyClips(source);
        if (arg("--page") is { } page) form.OpenPage(int.Parse(page));
        if (Flag("--two") || Flag("--fight")) { form.SetTwo(true); form.BuildSecond(); }
        if (Flag("--fight"))
        {
            form.Fight();
            string said = "";
            for (int i = 0; i < (int)(Number("--fight-for", 3) * 60); i++)
            {
                form.Advance(1f / 60, 1f / 60);
                if (form.News != said) Console.WriteLine($"{i / 60f:0.0} s: {said = form.News}");
            }
        }
        if (arg("--duel") is { } length)
        {
            form.SetTwo(true); form.BuildSecond();
            if (Flag("--all"))
            {
                Console.WriteLine("FILES " + string.Join("|", Enum.GetValues<Meitou.Data.Fcs.FcsRecordType>().SelectMany(t => data.Db.OfType(t)).Select(r => r.StringId.IndexOf('-') is > 0 and var q ? r.StringId[(q + 1)..] : "").Distinct()));
                foreach (var t in data.Techniques.Where(t => !t.IsBlock)) if (fighter.Known(data, new ClipRef("", t.AnimName)) is { } swing) Console.WriteLine($"REACH {t.Name} = {t.AnimName} len {swing.Clip.Length:0.00} blows {t.Blows} at {string.Join(" ", Enumerable.Range(1, t.Blows).Select(b => $"{t.StrikeProgress(b):0.00} -> {fighter.Reach(swing, stage.Yaw, t.StrikeProgress(b) * swing.Clip.Length)}"))} end {t.EndProgress:0.00} speed {t.AnimSpeedMult} dist {t.AttackDistance}");
                foreach (var t in data.Techniques) Console.WriteLine($"T {t.Name} = {t.AnimName} kinds {t.Kinds} chance {t.Chance} block {t.IsBlock} dodge {t.IsDodge} stumble {t.IsStumbleDodge} prone {t.IsProne} len {fighter.Known(data, new ClipRef("", t.AnimName))?.Clip.Length:0.00} travel {(fighter.Known(data, new ClipRef("", t.AnimName)) is { } dd ? fighter.Travel(dd, dd.Clip.Length) : default)} root {fighter.Known(data, new ClipRef("", t.AnimName))?.RootMotionBone}");
                foreach (var r in data.Db.OfType(Meitou.Data.Fcs.FcsRecordType.Animation))
                    if (fighter.Known(data, new ClipRef("", r.BaseName)) is { } q) Console.WriteLine($"R {r.BaseName} = {r.GetString("anim name", r.BaseName)} [{r.StringId}] layer {r.GetString("layer", "upper")} len {q.Clip.Length:0.00} root {q.RootMotionBone} moves [{string.Join(" ", fighter.Rig.Skeleton.Bones.Where(b => fighter.Rig.Handle(b.Name) is { } h && q.Clip.Tracks[h] is not null && !(q.Excluded is { } e && e[h])).Select(b => b.Name.Replace("Bip01 ", "")).Where(n => n is "Bip01" or "Pelvis" or "Spine" or "Spine2" or "Head" or "L UpperArm" or "R UpperArm" or "R Hand" or "L Thigh" or "Prop2"))}] over {q.Override.Length} travel {fighter.Travel(q, q.Clip.Length)}");
                Console.WriteLine("CLIPS " + string.Join(", ", data.ClipsOf(fighter.Look, fighter.Rig).Select(c => c.Name)));
            }
            if (Flag("--attacks")) Console.WriteLine(form.Attacks(0) + "\n\n" + form.Attacks(1));
            if (!form.WriteDuel(float.Parse(length), (int)Number("--number", 1), false)) { Console.WriteLine("no duel: " + form.Said); return 1; }
            Console.WriteLine(form.Lanes());
        }
        if (arg("--open-scene") is { } from)
        {
            form.OpenFrom(Path.GetFullPath(from), true).GetAwaiter().GetResult();
            Console.WriteLine(form.Said + "\n" + form.Lanes());
        }
        if (arg("--scene-page") is { } which)
        {
            form.OpenScenePage(int.Parse(which));
            if (arg("--send") is { } spot)
            {
                var at = spot.Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                form.Draw();
                Console.WriteLine((form.HitAt(new Point((int)(at[0] * form.StageSize.Width), (int)(at[1] * form.StageSize.Height)), form.StageSize) ? "" : "NOT SENT: ") + form.Said);
            }
        }
        if (Flag("--mobs") && form.Camera.Place is { } there) { if (Flag("--no-fighters")) form.FightersOut(); form.Settle(); form.OpenScenePage(0); Console.WriteLine(form.Said); }
        form.RingInPictures = Flag("--ring");
        // One after another: "go:My Venge" picks that location, "x,y,x,y" is the left mouse button from there to there (with s+ Shift, c+ Ctrl, h+ held down), "key:Control, Z" a key, "over" starts it over.
        foreach (var step in (arg("--do") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            string said;
            if (step.StartsWith("go:")) { form.PickPlace(step[3..], true); said = form.Said; }
            else if (step.StartsWith("right:")) { form.OpenRightPage(int.Parse(step[6..])); said = "page"; }
            else if (step.StartsWith("dead:")) said = form.MakeDead(step[5..]);
            else if (step == "feed") said = form.FeedAll();
            else if (step.StartsWith("lap:")) { form.SetLap(int.Parse(step[4..])); said = form.Said; }
            else if (step.StartsWith("steer:")) { var k = step[6..].Split(',').Select(float.Parse).ToArray(); form.SteerFor = (k[0], k[1], k[2] > 0, k[3]); for (int i = 0; i < (k[3] + (k.Length > 4 ? k[4] : 0)) * 60; i++) form.Advance(1f / 60, 1f / 60); said = form.Said + "\n   " + form.Steered; }
            else if (step == "ko") { form.KnockOutNow(); said = "knocked out"; }
            else if (step == "up") { form.GetUpNow(); said = "told to get up"; }
            else if (step == "where") said = form.Steered;
            else if (step.StartsWith("feet:")) { Stage.Grounded = step[5..] == "on"; said = "feet " + step[5..]; }
            else if (step == "over") { form.StartOver(true).GetAwaiter().GetResult(); said = form.Said; }
            else if (step.StartsWith("key:")) said = form.Press(Enum.Parse<Keys>(step[4..]));
            else if (step.StartsWith("wait:")) { for (int i = 0; i < float.Parse(step[5..], CultureInfo.InvariantCulture) * 60; i++) form.Advance(1f / 60, 1f / 60); said = ""; }
            else
            {
                var d = step[(step.IndexOf('+') + 1)..].Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                var ways = step[..(step.IndexOf('+') + 1)];
                said = form.Mouse(new(d[0], d[1]), new(d[2], d[3]), ways.Contains('s'), ways.Contains('c'), !ways.Contains('h'));
            }
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            Console.WriteLine($"DO {step} -> {said}\n   memory: {GC.GetTotalMemory(true) >> 20} MB in use by the program's own data, {System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 >> 20} MB in all\n   {form.Moving}\n   {form.WhereAll()}" + (Flag("--ways") ? "\n   " + form.Went : "") + (Flag("--plays") ? "\n   " + form.Playing() : ""));
        }
        if (arg("--turn") is { } turned)   // x,y,pixels: turns what is there by a right-drag; with --remove 1 the Delete key takes it away
        {
            var d = turned.Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            Console.WriteLine("before: " + form.WhereAll());
            Console.WriteLine("turned " + form.TurnOn(new(d[0], d[1]), (int)d[2], arg("--remove") is not null, arg("--remove") == "undo"));
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            Console.WriteLine("after:  " + form.WhereAll());
        }
        if (arg("--copy") is { } copy)   // from x,y to x,y: Ctrl+C on what is there, Ctrl+V there; then Ctrl+D and Ctrl+Z
        {
            var d = copy.Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            Console.WriteLine("before: " + form.WhereAll());
            Console.WriteLine("copied " + form.CopyOn(new(d[0], d[1]), new(d[2], d[3])));
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            Console.WriteLine("after:  " + form.WhereAll());
        }
        if (arg("--drag") is { } drag)   // from x,y to x,y, 0..1 of the picture
        {
            var d = drag.Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            Console.WriteLine("before: " + form.WhereAll());
            Console.WriteLine("dragged " + form.DragOn(new(d[0], d[1]), new(d[2], d[3])));
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            Console.WriteLine("after:  " + form.WhereAll());
        }
        if (arg("--wheel") is { } wheel)   // x,y,notches: the wheel over the wanderer; more is further back
        {
            var d = wheel.Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            for (int i = 0; i < 6; i++) form.Advance(1f / 60, 1f / 60);
            Console.WriteLine("wheel: " + form.WheelOn(new(d[0], d[1]), (int)d[2]));
        }
        if (arg("--save-scene") is { } to) { var jolts = new List<string>(); Console.WriteLine(form.SaveTo(Path.GetFullPath(to), jolts)); foreach (var j in jolts) Console.WriteLine("JOLT " + j); }
        for (int n = 0; n < frames; n++)
        {
            for (int i = 0; i < every; i++) form.Advance(1f / 60, 1f / 60);
            form.Draw();
            using var picture = Flag("--window") ? form.WindowPicture() : form.StagePicture();
            if (stage.BodyOffsets() is { } o) Console.WriteLine($"picture {n}: bodies {o.Mean:0.0} cm from the visible body, worst {o.Worst:0.0} ({o.Bone})");
            string file = frames == 1 ? outPath : Path.ChangeExtension(outPath, null) + $"_{n:000}.png";
            picture.Save(file, ImageFormat.Png);
        }
        Console.WriteLine($"saved {frames} picture(s), {fighter.Parts.Count} parts, state: {stage.State}, {stage.ClipBankNote}, most memory {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
        return 0;
    }
}
