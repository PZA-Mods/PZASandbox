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
        bool offsets = args.Contains("--offsets"), smooth = args.Contains("--smooth"), leaf = args.Contains("--leaf"), grip = args.Contains("--grip"), check = grip || args.Contains("--gear") || offsets || smooth || leaf || args.Contains("--check"), shot = args.Contains("--shot");
        if (args.Contains("--update") || args.Contains("--updater"))
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            return args.Contains("--update") ? Updater.Now() : Check.Updates();
        }
        if (check || shot)
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            try
            {
                if (args.Contains("--log")) LeafDoor.Log = Console.WriteLine;
                var data = GameData.Load(Arg("--game"), Console.WriteLine);
                LeafDoor.Open(data.Install.Root);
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
            int code = Open(window, Arg("--timing"));
            if (window.UpdateReady)
            {
                try { Updater.Swap(); }
                catch (Exception e) when (Updater.Failed(e)) { MessageBox.Show("The new version could not be put in place: " + e.Message + "\n\nThis one still works.", "PZA Sandbox", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                Updater.Restart();
                return 0;
            }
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

        var race = Named(data.Races, arg("--race") ?? "Greenlander")!;
        LeafDoor.WindSpeed = Number("--wind", 0);
        LeafDoor.Travel = Number("--travel", 0);
        if (arg("--liveliness") is { } level) LeafDoor.SetLevel(level);
        var spec = new FighterSpec(race.Record!, Flag("--female"), Named(data.Outfits, arg("--dress"))?.Record, (int)Number("--seed", 1), Named(data.Weapons, arg("--weapon"))?.Record, new LeafChoice(!Flag("--no-leaf"), (arg("--still") ?? "").Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase)));
        var memory = new Remembered { Race = spec.Race.StringId, Female = spec.Female, Outfit = spec.Outfit?.StringId, Weapon = spec.Weapon?.StringId, Seed = spec.Seed };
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
        for (int n = 0; n < frames; n++)
        {
            for (int i = 0; i < every; i++) form.Advance(1f / 60, 1f / 60);
            form.Draw();
            using var picture = Flag("--window") ? form.WindowPicture() : form.StagePicture();
            if (stage.BodyOffsets() is { } o) Console.WriteLine($"picture {n}: bodies {o.Mean:0.0} cm from the visible body, worst {o.Worst:0.0} ({o.Bone})");
            string file = frames == 1 ? outPath : Path.ChangeExtension(outPath, null) + $"_{n:000}.png";
            picture.Save(file, ImageFormat.Png);
        }
        Console.WriteLine($"saved {frames} picture(s), {fighter.Parts.Count} parts, state: {stage.State}, {stage.ClipBankNote}");
        return 0;
    }
}
