// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The window: the fighter on the left, the stage in the middle, clips and ragdoll on the right, time along the bottom.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Meitou.Data.Characters;
using System.Numerics;
using System.Text.Json;

namespace PZA.Sandbox;

/// <summary>Who a fighter is and what it wears, as kept between starts.</summary>
public class Person
{
    public string? Race { get; set; }
    public bool Female { get; set; }
    public string? Outfit { get; set; }
    public int Seed { get; set; } = 1;
    public string? Weapon { get; set; }
    /// <summary>By slot what is worn instead of the outfit's own: a record's id, empty for nothing.</summary>
    public Dictionary<string, string> Gear { get; set; } = [];
    public List<string> LeafStill { get; set; } = [];
}

/// <summary>What the window remembers between runs.</summary>
public sealed class Remembered : Person
{
    public Person? B { get; set; }
    public bool Two { get; set; }
    public bool Best { get; set; } = true;
    public string? Clip { get; set; }
    public string? ClipFile { get; set; }
    public List<string> ClipFolders { get; set; } = [];
    public bool Leaf { get; set; } = true;
    public bool PlayNew { get; set; }
    /// <summary>The Kenshi folder the player picked, when it was not found by itself.</summary>
    public string? Game { get; set; }
    public string? Liveliness { get; set; }

    static string PathOf => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PZASandbox", "settings.json");

    public static Remembered Load()
    {
        try { return JsonSerializer.Deserialize<Remembered>(File.ReadAllText(File.Exists(PathOf) ? PathOf : PathOf.Replace("PZASandbox", "PZAFightSandbox"))) ?? new(); }   // the name before 0.4.1
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    /// <summary>As on the first start; only the folders the player picked stay.</summary>
    public Remembered Fresh() => new() { Game = Game, ClipFolders = ClipFolders };

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf)!);
            File.WriteAllText(PathOf, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>The part of the window OpenGL draws on.</summary>
sealed class Viewport : Control
{
    public Viewport() => SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Selectable, true);
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ClassStyle |= 0x20; return p; } }
    protected override void OnPaint(PaintEventArgs e) { }
}

public sealed partial class MainForm : Form
{
    readonly GameData _data;
    readonly Stage[] _all;
    readonly Person[] _people;
    readonly Show _show;
    readonly Tracks _tracks;
    readonly Choices _whoTabs;
    readonly Switch _twoSwitch, _best, _hold;
    readonly Words _news = new("", Skin.Dim, height: 30);
    /// <summary>The window closed to open again with everything at its default.</summary>
    public bool ResetAsked { get; private set; }
    public void ResetAll() { ResetAsked = true; Close(); }
    /// <summary>The fighter the pages at the sides are about.</summary>
    int _who;
    /// <summary>The lanes play, and not each fighter's own clip.</summary>
    bool _showing;
    bool _loop = true;
    Stage _stage => _all[_who];
    Stage[] Stages => _memory.Two ? _all : [_all[0]];
    readonly (string Key, int Slot, Chooser<Choice> Pick)[] _gear;
    readonly ClipLibrary _library = new();
    readonly Remembered _memory;
    readonly bool _quiet;
    readonly Camera _camera = new();
    readonly Viewport _port = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 30 };   // only while Windows holds the message loop: moving the window, an open menu
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly ToolTip _tips = new() { AutoPopDelay = 20000 };
    GlContext? _gl;
    View? _view;

    readonly SearchList<Choice> _outfits = new(c => c.Label, "Search outfits", c => c.Source);
    readonly SearchList<Choice> _weapons = new(c => c.Label, "Search weapons", c => c.Source);
    readonly SearchList<ClipRef> _clips = new(c => c.Label, "Search clips", c => c.Source, dragsOut: true);
    readonly Chooser<Choice> _race;
    readonly Chooser<string> _arena;
    readonly Choices _sex, _source, _liveliness;
    readonly Slider _time;
    readonly Switch _leafOn;
    readonly Lines<LeafItem> _leafItems = new(i => i.ToString());
    readonly Words _timeText = new("", Skin.Dim, height: 30, at: TextFormatFlags.Right), _state = new("", Skin.Dim), _status = new("", Skin.Dim, Skin.Small);
    readonly Pill _play;
    readonly Panel _help;
    readonly TitleBar _title;
    readonly Pages _pages;
    readonly List<(Slider Slider, float Default)> _tuning = [];

    static readonly Choice OwnClothes = new("(underwear only)", null), OwnWeapon = new("(the outfit's own)", null);
    static readonly Choice AsDressed = new("as dressed", null), Bare = new("nothing", null);
    static readonly string[] ArenaNames = ["Flat", "Slope 15°", "Slope 30°", "Stairs", "Ledge", "Wall", "Kenshi hills"];

    List<ClipRef> _labClips = [];
    bool _playing = true, _bodies, _ghost, _autoHit, _projectile;
    float _speed = 1, _damage = 40, _sinceHit, _step;
    readonly int[] _building = new int[2];
    double _last;
    Point _mouse;
    Vector3? _aim;
    float _aimAge;
    (Point At, bool Moved)? _press;

    public MainForm(GameData data, Stage stage, Stage second, Remembered memory, bool quiet)
    {
        (_data, _all, _memory, _quiet, _show) = (data, [stage, second], memory, quiet, new Show(data));
        _people = [memory, memory.B ??= Opponent(data)];
        Text = "PZA Sandbox " + Updater.Mine;
        if (Environment.ProcessPath is { } program) Icon = Icon.ExtractAssociatedIcon(program);
        AutoScaleMode = AutoScaleMode.None;   // sizes are asked for in device units below
        (Font, BackColor, ForeColor, KeyPreview, StartPosition) = (Skin.Normal, Skin.Back, Skin.Text, true, FormStartPosition.CenterScreen);
        var screen = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea.Size;
        Size = new Size(Math.Min(LogicalToDeviceUnits(1500), screen.Width * 19 / 20), Math.Min(LogicalToDeviceUnits(900), screen.Height * 9 / 10));
        MinimumSize = new Size(Math.Min(LogicalToDeviceUnits(1120), Width), Math.Min(LogicalToDeviceUnits(660), Height));

        // ---- Left: who, with what, and what moves
        _race = new Chooser<Choice>("", c => c.Label, r => { Who.Race = r.Record!.StringId; Rebuild(); }, source: c => c.Source);
        _sex = new Choices(["Male", "Female"], memory.Female ? 1 : 0, k => { Who.Female = k == 1; Rebuild(); });
        var fighter = new Stack(0, 12, false, false,
            (Stack.Card((Words.Heading("Race"), 0), (_race, 0), (_sex, 0)), 0),
            (Stack.Card((Stack.Row((Words.Heading("Dressed as"), 1), (new Pill("New look", () => { Who.Seed++; Rebuild(); }), 0)), 0), (_outfits, 1)), 1));
        _best = new Switch("Best quality", memory.Best, on => { _memory.Best = on; RebuildAll(); });
        _tips.SetToolTip(_best, "Weapons as Meitou, or the best their own mod has; armour as Masterwork");
        _gear = [.. GameData.Slots.Select(x => (x.Key, x.Slot, new Chooser<Choice>(x.Name, c => c.Label, c => { if (c == AsDressed) Who.Gear.Remove(x.Key); else Who.Gear[x.Key] = c.Record?.StringId ?? ""; Rebuild(); }, 276, c => c.Source)))];
        var gear = new Stack(0, 12, false, false,
            (Stack.Card([(Stack.Row((Words.Heading("Gear"), 1), (new Pill("As dressed", () => { Who.Gear.Clear(); ShowWho(); Rebuild(); }), 0)), 0), .. _gear.Select(x => ((Control)x.Pick, 0f))]), 0),
            (Stack.Card((_best, 0)), 0));
        _hold = new Switch("Correct a wrong hold", true, on => { Fighter.CorrectHold = on; RebuildAll(); });
        _tips.SetToolTip(_hold, "Some exported clips leave the weapon at the wrist. On: shown in the game's own hold. Off: shown as the game would play the file.");
        var weapon = Stack.Card((Words.Heading("Weapon"), 0), (new Choices(["In hand", "Put away"], 0, k => { foreach (var x in _all) x.WeaponDrawn = k == 0; }), 0), (_weapons, 1), (_hold, 0));

        _leafOn = new Switch("LEAF physics", memory.Leaf, _ => RebuildAll()) { Font = Skin.Bold };
        _leafItems.IsOn = i => _leafOn.Checked && !Who.LeafStill.Contains(i.Mesh);
        _leafItems.Nothing = "Nothing on this fighter hangs loose";
        _leafItems.Picked = i => { if (!Who.LeafStill.Remove(i.Mesh)) Who.LeafStill.Add(i.Mesh); Rebuild(); };
        _liveliness = new Choices(LeafDoor.Levels, Math.Max(0, Array.IndexOf(LeafDoor.Levels, memory.Liveliness ?? LeafDoor.Level)), k => LeafDoor.SetLevel(LeafDoor.Levels[k])) { Font = Skin.Small };
        LeafDoor.SetLevel(LeafDoor.Levels[_liveliness.Selected]);
        var leaf = new Stack(0, 12, false, false,
            (Stack.Card((_leafOn, 0), (new Words("What moves on this fighter", Skin.Dim, Skin.Small), 0), (_leafItems, 1)), 1),
            (Stack.Card((Words.Heading("Liveliness"), 0), (_liveliness, 0),
                (new Slider("Wind, m/s", 0, 20, 1, 0, "0", v => LeafDoor.WindSpeed = v, "Blows across the stage, with a slow gust.", _tips), 0),
                (new Slider("As if running, m/s", 0, 12, 0.5f, 0, "0.0", v => LeafDoor.Travel = v, "Cloth and hair stream as if the fighter ran this fast, while it stays on its spot.", _tips), 0)), 0));
        _whoTabs = new Choices(["Fighter A", "Fighter B"], 0, SetWho);
        var left = new Stack(0, 0, false, false, (new Stack(12, 0, false, false, (_whoTabs, 0)) { BackColor = Skin.Side }, 0), (_pages = new Pages(("Look", fighter), ("Gear", gear), ("Weapon", weapon), ("LEAF", leaf)), 1)) { BackColor = Skin.Side, Dock = DockStyle.Fill };

        // ---- Right: what it does, and what happens when it is hit
        _source = new Choices(["Game", "Attacks", "My clips"], 0, _ => ShowClips());
        var clips = Stack.Card((Words.Heading("Clips"), 0), (_source, 0), (_clips, 1), (new Switch("Play new clips", memory.PlayNew, on => _memory.PlayNew = on), 0),
            (Stack.Row((new Pill("Open file", OpenClip), 1), (new Pill("Add folder", AddFolder), 1)), 0));
        var t = _stage.Tuning;
        var ragdoll = new Stack(0, 12, false, false,
            (Stack.Card((Stack.Row((Words.Heading("Hits"), 1), (_state, 2)), 0),
                (new Slider("Damage", 5, 200, 5, _damage, "0", v => _damage = v, "How hard a click hits.", _tips), 0),
                (Stack.Row((new Pill("Hit again", HitAgain), 1), (new Pill("Knock out", () => _stage.KnockOut(HitDirection(), _damage)), 1)), 0),
                (Stack.Row((new Pill("Get up", _stage.GetUp), 1), (new Pill("Reset", _stage.Reset), 1)), 0),
                (new Switch("Arrow hits", false, on => _projectile = on), 0), (new Switch("Hit every 3 seconds", false, on => (_autoHit, _sinceHit) = (on, 3)), 0),
                (new Switch("Show physics bodies", false, on => _bodies = on), 0), (new Switch("Show the clip's own pose", false, on => _ghost = on), 0)), 0),
            (Stack.Card((Stack.Row((Words.Heading("Active Ragdoll settings"), 1), (new Pill("Defaults", () => _tuning.ForEach(x => { x.Slider.Value = x.Default; })), 0)), 0),
                (Tune("Hit strength", 0.2f, 3, 0.1f, t.HitImpulseScale, v => t.HitImpulseScale = v, "Hit Impulse Strength in the mod's settings."), 0),
                (Tune("Muscle stiffness", 0.5f, 4, 0.1f, t.MuscleStiffnessScale, v => t.MuscleStiffnessScale = v, "Muscle Stiffness in the mod's settings."), 0),
                (Tune("Recovery, s", 0.2f, 2, 0.05f, t.RecoverySeconds, v => t.RecoverySeconds = v, "Recovery Time in the mod's settings."), 0),
                (Tune("Balance", 1, 12, 0.5f, t.BalanceThreshold, v => t.BalanceThreshold = v, "Balance Threshold in the mod's settings: lower falls sooner."), 0),
                (Tune("Fall, s", 0.6f, 3, 0.1f, t.FallSeconds, v => t.FallSeconds = v, "Fall Time in the mod's settings."), 0),
                (Tune("Get up, s", 0.35f, 1.5f, 0.05f, t.GetUpSeconds, v => t.GetUpSeconds = v, "Get-Up Time in the mod's settings."), 0)), 0));
        var right = new Pages(("Clips", clips), ("Ragdoll", ragdoll));

        // ---- Middle: the camera above the stage, time below it
        Pill Look(string name, float turn) => new(name, () => LookFrom(turn));
        _arena = new Chooser<string>("Ground", n => n, n => SetArena(Array.IndexOf(ArenaNames, n)), 190);
        _arena.SetItems(ArenaNames, ArenaNames[0]);
        var centre = new Pill("Center camera", CentreCamera, strong: true, Sign.Centre);
        _tips.SetToolTip(centre, "Back to the whole fighter, seen from the front (F)");
        var reset = new Pill("Reset all", ResetAll);
        _tips.SetToolTip(reset, "Everything as on the very first start: both fighters, gear, clips, lanes, ground and sliders. Your clip folders stay.");
        var camera = new Stack(8, 6, false, true, (centre, 0), (Look("Front", 0), 0), (Look("Side", MathF.PI / 2), 0), (Look("Back", MathF.PI), 0),
            (new Pill("", () => Zoom(1), sign: Sign.Plus), 0), (new Pill("", () => Zoom(-1), sign: Sign.Minus), 0), (new Panel(), 1), (_arena, 0), (reset, 0), (new Pill("Help", ToggleHelp), 0));

        _play = new Pill("Pause", TogglePlay, sign: Sign.Pause);
        _time = new Slider("", 0, 1, 0.001f, 0, "", v => { if (_showing) _show.Seek(_show.Length * v, Stages); else if (_stage.Clip is { } c) _stage.ClipTime = c.Clip.Length * v; });
        _timeText.Width = LogicalToDeviceUnits(96);
        var speeds = new Choices(["1x", "½x", "¼x", "⅒x"], 0, k => _speed = k switch { 0 => 1, 1 => 0.5f, 2 => 0.25f, _ => 0.1f });
        _tips.SetToolTip(speeds, "Speed");
        var bar = new Stack(8, 8, false, true, (_play, 0), (new Pill("Step", Step, sign: Sign.Step), 0), (_time, 1), (_timeText, 0), (speeds, 0),
            (new Switch("Loop", true, on => { _loop = on; foreach (var x in _all) x.Loops = on; }), 0), (new Switch("Hold", false, on => { foreach (var x in _all) x.ClipFrozen = on; }), 0));

        _tracks = new Tracks(_show, () => Stages.Length) { Dropped = Drop, Sought = t => { ShowMode(true); _show.Seek(Math.Min(t, _show.Length), Stages); }, Changed = () => { if (_show.Length <= 0) ShowMode(false); } };
        _twoSwitch = new Switch("Second fighter", memory.Two, SetTwo);
        var fight = new Pill("Fight", Fight, strong: true, Sign.Play);
        _tips.SetToolTip(fight, "The two trade blows; every blow is written on the lanes");
        var lanes = new Stack(8, 6, false, false,
            (Stack.Row((fight, 0), (new Pill("Play lanes", PlayLanes), 0), (new Pill("Clear", ClearLanes), 0), (_twoSwitch, 0), (_news, 1)), 0), (_tracks, 0));

        var hint = new Words("Click: hit     Drag: turn     Right-drag: move     Wheel: zoom", Skin.Dim, Skin.Small, at: TextFormatFlags.Right);
        var foot = new Stack(0, 8, false, true, (_status, 1), (hint, 1)) { Padding = new Padding(LogicalToDeviceUnits(12), 0, LogicalToDeviceUnits(12), 0) };
        _help = HelpPage();
        var stagePanel = new Panel();
        _port.Dock = DockStyle.Fill;
        stagePanel.Controls.Add(_help); stagePanel.Controls.Add(_port);
        foot.Height = LogicalToDeviceUnits(26);
        var middle = new Stack(0, 0, false, false, (camera, 0), (stagePanel, 1), (lanes, 0), (bar, 0), (foot, 0)) { Dock = DockStyle.Fill, Margin = Padding.Empty };

        _title = new TitleBar(this, Update_) { Margin = Padding.Empty };
        var all = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Margin = Padding.Empty };
        all.RowStyles.Add(new RowStyle(SizeType.Absolute, _title.Height)); all.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        all.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LogicalToDeviceUnits(300))); all.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); all.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LogicalToDeviceUnits(310)));
        all.Controls.Add(_title, 0, 0); all.SetColumnSpan(_title, 3);
        (left.Margin, right.Margin) = (Padding.Empty, Padding.Empty);
        all.Controls.Add(left, 0, 1); all.Controls.Add(middle, 1, 1); all.Controls.Add(right, 2, 1);
        Controls.Add(all);

        Wire();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); WindowLook.Refresh(Handle); WindowLook.RoundCorners(Handle); }
    protected override void OnActivated(EventArgs e) { base.OnActivated(e); _title.Invalidate(); }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); _title.Invalidate(); }

    protected override void WndProc(ref Message m)
    {
        if (!WindowLook.Message(this, ref m, _title?.Height ?? 0, x => { base.WndProc(ref x); return x; })) base.WndProc(ref m);
    }

    Slider Tune(string name, float min, float max, float step, float value, Action<float> set, string hint)
    {
        var s = new Slider(name, min, max, step, value, "0.0#", set, hint, _tips);
        _tuning.Add((s, value));
        return s;
    }

    // ---- The camera ---------------------------------------------------------------------------------------------------------------------

    /// <summary>Where the camera is going; null when it is the player's.</summary>
    (float Yaw, float Pitch, float Distance)? _going;
    float Whole => _memory.Two ? 62 : 48;

    /// <summary>The yaw that sees the fighter's face.</summary>
    float Face => _memory.Two && _all[1].Fighter is not null ? FaceOf(_all[0]) + MathF.PI / 2 - 0.45f : FaceOf(_stage);
    static float FaceOf(Stage s) => s.Fighter is { } f && Vector3.TransformNormal(f.Ahead, CharacterRigs.Placement(f.Setup, Vector3.Zero, s.Yaw, 1)) is var a ? MathF.Atan2(a.X, a.Z) : 0;

    void CentreCamera() => (_follow, _going) = (true, (Face + 0.45f, 0.12f, Whole));
    void LookFrom(float turn) => (_follow, _going) = (true, (FaceOf(_stage) + turn, 0.08f, _going?.Distance ?? _camera.Distance));
    void Zoom(int closer)
    {
        var now = _going ?? (_camera.Yaw, _camera.Pitch, _camera.Distance);
        _going = now with { Distance = Math.Clamp(now.Distance * MathF.Pow(0.75f, closer), 8, 600) };
    }

    void MoveCamera(float real)
    {
        if (_going is not { } to) return;
        float k = 1 - MathF.Exp(-real * 9), turn = MathF.IEEERemainder(to.Yaw - _camera.Yaw, MathF.Tau);
        _camera.Yaw += turn * k;
        _camera.Pitch += (to.Pitch - _camera.Pitch) * k;
        _camera.Distance += (to.Distance - _camera.Distance) * k;
        if (MathF.Abs(turn) < 0.002f && MathF.Abs(to.Distance - _camera.Distance) < 0.05f && MathF.Abs(to.Pitch - _camera.Pitch) < 0.002f) _going = null;
    }

    Panel HelpPage()
    {
        var text = new Label
        {
            AutoSize = true, MaximumSize = new Size(LogicalToDeviceUnits(760), 0), ForeColor = Skin.Text, Padding = new Padding(LogicalToDeviceUnits(32), LogicalToDeviceUnits(22), LogicalToDeviceUnits(32), LogicalToDeviceUnits(16)), Font = Skin.Normal,
            Text = $"""
            PZA Sandbox {typeof(MainForm).Assembly.GetName().Version!.ToString(3)}

            TWO FIGHTERS
            Fight: the two trade blows with the attacks and guards their weapons have. A blow counts when the blade or the fist
            really passes through the other's body; the Damage on the Ragdoll page says how hard. Every move is written on the
            lanes: stop, move or remove the blocks, and play your own version. Fighter A / B chooses whose pages you see.

            LANES
            Drag clips from the list onto lane A or B. Drag a block to move it, right-click it or pull it off to take it out.
            Clips fade into each other and go on from where the last one ended. Play lanes starts from the beginning.

            NEW VERSIONS
            At the start the program asks GitHub for a newer version. An orange Update button then shows at the top right: it fetches
            the new version, puts it in place and starts it. Nothing about you or your PC is sent.

            RESET ALL
            Above the stage: everything as on the very first start, both fighters too. Your clip folders stay in the list.

            CAMERA
            Drag: turn.  Right-drag: move.  Wheel or + and -: closer or farther.
            Center camera, or F: back to the whole fighter. Front, Side and Back look from there.

            HITTING
            Click a body part to hit it, away from you, with the Damage on the Ragdoll page.
            H: hit again.  K: knock out.  G: get up.  R: reset the fighter.

            TIME
            Space: pause or play.  . (full stop): one step.  Drag the line under the stage to any moment.
            Hold keeps the clip on one pose while the physics goes on.

            FIGHTER AND WEAPON
            Any playable race, dressed as any character of the game or your mods. New look rolls that outfit again. The Gear page
            changes it slot by slot. Best quality: Meitou weapons (or the best of the weapon's own mod) and Masterwork armour.
            The grey name at the end of a line is where it comes from: Vanilla, or the mod. From shows one of them alone.
            Your load order is read when the sandbox starts: restart it after you change your mods.

            LEAF
            The LEAF for Meitou you have installed, with its own code and rules: cloth, capes, hair, beads, straps, weapon
            sashes and cords. Switch one item off to leave it still. Weapons that are put away swing with Meitou's own spring,
            which the game's Gear Sway setting controls. Cloth lies on a stowed weapon, as in the game.

            CLIPS
            Game: all this race can play. Attacks: the combat moves. My clips: the .skeleton files in folders you add (and PZA's Kenshi Motion Lab's exports, when it is here), newest first. "Play new clips" plays a single new one at once; a batch, or one that comes during a fight, is only listed.

            RAGDOLL
            Active Ragdoll's own code and settings; it starts with the first hit. Bodies: green strong, yellow weakened, red limp.

            NOT THE SAME AS IN THE GAME
            The fight is staged here, not by the game's own combat rules, and the two bodies do not push each other. With Correct a
            wrong hold on, a clip that leaves the weapon at the wrist is shown right; the game would show it wrong.
            No foot placement on slopes and stairs. After a knock-out the game's own ragdoll takes over; here it stays with Active
            Ragdoll, and LEAF goes on. Missing: backpacks swinging as a whole, body springs, ropes. The light is simpler.

            Kenshi is only read, never changed, and need not be running. F1 closes this page.
            """,
        };
        return new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Skin.Side, Visible = false, Controls = { text } };
    }

    // ---- Start and end ------------------------------------------------------------------------------------------------------------------

    void Wire()
    {
        foreach (var p in _people) if (_data.Races.All(r => r.Record!.StringId != p.Race)) p.Race = (_data.Races.FirstOrDefault(r => r.Label == "Greenlander") ?? _data.Races[0]).Record!.StringId;
        _outfitList = [OwnClothes, .. _data.Outfits];
        _weaponList = [OwnWeapon, .. _data.Weapons];
        ShowWho();
        _outfits.Picked += c => { Who.Outfit = c.Record?.StringId; Rebuild(); };
        _weapons.Picked += c => { Who.Weapon = c.Record?.StringId; Rebuild(); };
        _clips.Picked += PlayClip;
        _port.MouseDown += (_, e) => { _port.Focus(); _mouse = e.Location; if (e.Button == MouseButtons.Left) _press = (e.Location, false); };
        _port.MouseMove += (_, e) => Drag(e);
        _port.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left && _press is { Moved: false }) HitAt(e.Location, _port.ClientSize); _press = null; };
        MouseWheel += (_, e) => { if (_port.ClientRectangle.Contains(_port.PointToClient(Cursor.Position))) (_going, _camera.Distance) = (null, Math.Clamp(_camera.Distance * MathF.Pow(0.88f, e.Delta / 120f), 8, 600)); };
        _timer.Tick += (_, _) => { if (_clock.Elapsed.TotalSeconds - _last > 0.025) Frame(); };
        if (_memory.Clip is { } name) _all[0].SetClip(new ClipRef(name, name, _memory.ClipFile));
    }

    protected override bool ShowWithoutActivation => _quiet;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_quiet) return;   // the picture mode moves time itself
        Start();
        _timer.Start();
        Application.Idle += Idle;
        foreach (var root in ClipLibrary.DefaultRoots().Concat(_memory.ClipFolders)) _library.Add(root);
        _library.Changed += path => { try { BeginInvoke(() => Exported(path)); } catch (InvalidOperationException) { } };
        ListLab();
        LookForUpdate();
    }

    NewVersion? _newer;
    bool _fetching;
    /// <summary>The window closed for the new version to take this one's place.</summary>
    public bool UpdateReady { get; private set; }
    /// <summary>For a check: presses the button by itself.</summary>
    public bool PressUpdate;

    async void LookForUpdate()
    {
        try { _newer = await Task.Run(Updater.Look); }
        catch (Exception e) when (Updater.Failed(e)) { return; }   // no net: no matter
        if (IsDisposed || _newer is null) return;
        _title.Offer($"Update to {_newer.Number}");
        if (PressUpdate) { await Task.Delay(4000); Update_(); }
    }

    async void Update_()
    {
        if (_newer is not { } v || _fetching) return;
        _fetching = true;
        _title.Offer("Fetching the update");
        try
        {
            await Task.Run(() => Updater.Fetch(v, p => { try { BeginInvoke(() => _title.Offer($"Fetching {p}%")); } catch (InvalidOperationException) { } }));
            if (IsDisposed) return;
            UpdateReady = true;
            Close();
        }
        catch (Exception e) when (Updater.Failed(e))
        {
            if (IsDisposed) return;
            _title.Offer("Try the update again");
            Say("The update did not work: " + e.Message);
        }
        finally { _fetching = false; }
    }

    /// <summary>Starts drawing and builds the first fighter.</summary>
    public void Start()
    {
        if (_gl is not null) return;
        _gl = new GlContext(_port.Handle);
        _view = new View();
        _view.SetArena(_all[0].Arena);
        _show.Line(Stages);
        if (!_quiet) RebuildAll();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _timer.Stop();
        Application.Idle -= Idle;
        if (!_quiet) Remember();
        _library.Dispose();
        _view?.Dispose();
        _gl?.Dispose();
        base.OnFormClosing(e);
    }

    void Remember()
    {
        (_memory.Clip, _memory.ClipFile) = (_all[0].ClipRef?.Name, _all[0].ClipRef?.File);
        (_memory.Leaf, _memory.Liveliness) = (_leafOn.Checked, LeafDoor.Level);
        _memory.Save();
    }

    // ---- The fighter --------------------------------------------------------------------------------------------------------------------

    Person Who => _people[_who];
    IReadOnlyList<Choice> _outfitList = [], _weaponList = [];
    readonly List<ClipRef>[] _clipsOf = [[], []];

    /// <summary>Somebody to fight when there was nobody yet.</summary>
    static Person Opponent(GameData data)
    {
        static string? Id(IReadOnlyList<Choice> all, params string[] names) => names.Select(n => all.FirstOrDefault(c => c.Label.Equals(n, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(c => c is not null)?.Record?.StringId;
        return new Person { Race = Id(data.Races, "Shek"), Outfit = Id(data.Outfits, "Hundred Guardian", "Shek Warrior", "Samurai", "Mercenary"), Weapon = Id(data.Weapons, "Falling Sun", "Plank", "Katana") };
    }

    /// <summary>The pages at the left show the chosen fighter.</summary>
    void ShowWho()
    {
        var p = Who;
        static Choice In(IReadOnlyList<Choice> list, string? id, Choice none) => (id is null ? null : list.FirstOrDefault(c => c.Record?.StringId == id)) ?? none;
        _whoTabs.Select(_who);
        _race.SetItems(_data.Races, In(_data.Races, p.Race, _data.Races[0]));
        _sex.Select(p.Female ? 1 : 0);
        _outfits.SetItems(_outfitList, In(_outfitList, p.Outfit, OwnClothes));
        _weapons.SetItems(_weaponList, In(_weaponList, p.Weapon, OwnWeapon));
        foreach (var (key, slot, pick) in _gear)
        {
            if (!_gearLists.TryGetValue(key, out var list)) _gearLists[key] = list = [AsDressed, Bare, .. _data.GearOf(slot)];
            pick.SetItems(list, !p.Gear.TryGetValue(key, out var id) ? AsDressed : id.Length == 0 ? Bare : In(list, id, AsDressed));
        }
        _leafItems.SetItems(_stage.Fighter?.LeafItems ?? [], null);
        ShowClips();
    }
    readonly Dictionary<string, IReadOnlyList<Choice>> _gearLists = [];

    void SetWho(int k)
    {
        if (k == 1 && !_memory.Two) { _twoSwitch.Set(true); SetTwo(true); }
        _who = k;
        ShowWho();
    }

    public void SetTwo(bool on)
    {
        _memory.Two = on;
        _twoSwitch.Set(on);
        if (!on) { _who = 0; _show.Lanes[1].Clear(); }
        ShowMode(false);
        _show.Line(Stages);
        ShowWho();
        if (on && _all[1].Fighter is null && !_quiet) Rebuild(1);
        CentreCamera();
        _tracks.Invalidate();
    }

    void RebuildAll() { Rebuild(0); if (_memory.Two) Rebuild(1); }
    void Rebuild() => Rebuild(_who);

    FighterSpec SpecOf(Person p) => new(_data.Db.Find(p.Race!)!, p.Female, p.Outfit is { } o ? _data.Db.Find(o) : null, p.Seed, p.Weapon is { } w ? _data.Db.Find(w) : null,
        new LeafChoice(_leafOn.Checked, p.LeafStill.ToHashSet(StringComparer.OrdinalIgnoreCase))) { Gear = new Dictionary<string, string>(p.Gear), Best = _memory.Best };

    async void Rebuild(int who)
    {
        if (_view is null) return;
        int turn = ++_building[who];
        var spec = SpecOf(_people[who]);
        Say("Dressing the fighter");
        try
        {
            var (fighter, clips) = await Task.Run(() => { var f = Fighter.Build(_data, spec); return (f, _data.ClipsOf(f.Look, f.Rig)); });
            if (turn != _building[who] || IsDisposed) return;   // a newer choice is on its way
            Use(fighter, clips, who);
        }
        catch (Exception e) when (GameData.BadFile(e))
        {
            if (turn == _building[who]) Say("Could not show that: " + e.Message);
        }
    }

    /// <summary>For pictures: builds the second fighter at once.</summary>
    public void BuildSecond() { var f = Fighter.Build(_data, SpecOf(_people[1])); Use(f, _data.ClipsOf(f.Look, f.Rig), 1); }
    public string News => _news.Text;
    public void OpenPage(int left) => _pages.Open(left);

    public void Use(Fighter fighter, List<ClipRef> clips, int who = 0)
    {
        var stage = _all[who];
        _gl!.MakeCurrent();
        var before = stage.Fighter;
        stage.SetFighter(fighter);
        _view!.SetFighter(fighter, before);
        _clipsOf[who] = clips;
        if (stage.Clip is null || stage.ClipRef is null)
        {
            var idle = clips.FirstOrDefault(c => c.Name == (fighter.Weapon is null ? "idle_stand_relax" : "stand 1 sword")) ?? clips.FirstOrDefault(c => c.Name == fighter.Setup.Idle) ?? clips.FirstOrDefault();
            if (idle is not null) stage.SetClip(idle);
        }
        if (!_showing) _show.Line(Stages);
        if (who == _who)
        {
            _leafItems.SetItems(fighter.LeafItems, null);
            if (LeafDoor.Missing is { } why) _leafItems.Nothing = "LEAF did not start: " + why;
            ShowClips();
        }
        Say(fighter.Notes.Count == 0 ? $"{clips.Count} clips for this fighter" : "Some parts are missing: " + string.Join("; ", fighter.Notes));
    }

    // ---- The lanes ----------------------------------------------------------------------------------------------------------------------

    void ShowMode(bool on)
    {
        if (_showing == on) return;
        _showing = on;
        if (on) return;
        foreach (var s in _all) { s.Release(); s.Loops = _loop; }
        _show.Home(Stages);
    }

    public void Fight()
    {
        if (!_memory.Two) { _twoSwitch.Set(true); SetTwo(true); }
        ShowMode(true);
        _show.Fight(Stages);
        if (!_playing) TogglePlay();
        CentreCamera();
    }

    void PlayLanes()
    {
        if (_show.Length <= 0) { Say("Drag clips from the list onto a lane first"); return; }
        ShowMode(true);
        _show.Rewind(Stages);
        if (!_playing) TogglePlay();
    }

    void ClearLanes() { _show.Clear(_all); _show.Line(Stages); ShowMode(false); _news.Text = ""; _tracks.Invalidate(); }

    /// <summary>A clip lands on a lane.</summary>
    public void Drop(ClipRef clip, int lane, float at)
    {
        if (_all[lane].Fighter is not { } f || f.Known(_data, clip) is not { } def) { Say($"This fighter cannot play {clip.Name}"); return; }
        _show.Put(lane, new Block(clip, at, def.Clip.Length <= Fighter.HeldPose ? 1 : Math.Max(PZA.Sandbox.Show.Shortest, def.Clip.Length)));
        ShowMode(true);
        Say($"{clip.Label} on lane {(lane == 0 ? "A" : "B")}. Drag it to move it; right-click, or pull it off the lanes, to take it out");
        _tracks.Invalidate();
    }

    void SetArena(int k)
    {
        try
        {
            var arena = MakeArena(k, _data);
            foreach (var x in _all) x.SetArena(arena);
            _show.Line(Stages);
            _gl?.MakeCurrent();
            _view?.SetArena(_stage.Arena);
            Say(_stage.Arena.Note.Length > 0 ? _stage.Arena.Note : "Flat ground, one square is one metre");
        }
        catch (Exception e) when (GameData.BadFile(e)) { Say("That ground did not load: " + e.Message); }
    }

    public static Arena MakeArena(int k, GameData data) => k switch
    {
        1 => Arena.Slope(15), 2 => Arena.Slope(30), 3 => Arena.Stairs(), 4 => Arena.Ledge(), 5 => Arena.Wall(),
        6 => Arena.Terrain(Path.Combine(data.Install.Root, "data", "newland", "land", "fullmap.tif"), out _), _ => Arena.Flat(),
    };

    // ---- Clips --------------------------------------------------------------------------------------------------------------------------

    void ShowClips()
    {
        IReadOnlyList<ClipRef> list = _source.Selected switch { 1 => _data.Attacks, 2 => _labClips, _ => _clipsOf[_who] };
        var now = _stage.ClipRef;
        _clips.SetItems(list, now is null ? null : list.FirstOrDefault(c => c.Name == now.Name && c.File == now.File));
    }

    async void ListLab()
    {
        try { _labClips = await Task.Run(_library.List); }
        catch (Exception e) when (GameData.BadFile(e)) { Say("Your clip folder did not read: " + e.Message); return; }
        if (!IsDisposed && _source.Selected == 2) ShowClips();
    }

    void PlayClip(ClipRef clip)
    {
        ShowMode(false);
        if (!_stage.SetClip(clip)) { Say($"This fighter cannot play {clip.Name}"); return; }
        Say($"Playing {clip.Label}{(clip.Source.Length > 0 ? ", from " + clip.Source : "")}{WrongHold}");
    }

    readonly Exports _exports = new();
    bool _exporting;

    /// <summary>A clip file was written. MotionLab can write dozens in a row: they are gathered, listed once, and never take a fight,
    /// the lanes or the clip on screen away. Only a single new file plays by itself, and only when the switch asks for it.</summary>
    async void Exported(string path)
    {
        _exports.Wrote(path, _clock.Elapsed.TotalSeconds);
        if (_exporting) return;
        _exporting = true;
        try
        {
            while (_exports.Waiting && !IsDisposed)
            {
                await Task.Delay(200);
                if (IsDisposed || _exports.Take(_clock.Elapsed.TotalSeconds) is not { Length: > 0 } files) continue;
                foreach (var x in _all) foreach (var f in files) x.Fighter?.Forget(f);
                ListLab();
                await NewFiles(files);
            }
        }
        finally { _exporting = false; }
    }

    async Task NewFiles(string[] files)
    {
        var mine = _stage.ClipRef?.File is { } on ? files.FirstOrDefault(f => string.Equals(f, on, StringComparison.OrdinalIgnoreCase)) : null;
        if (Exports.ToPlay(files, mine, _memory.PlayNew, _showing) is not { } path)
        {
            Say(files.Length == 1 ? "New in My clips: " + Path.GetFileNameWithoutExtension(files[0]) : $"{files.Length} new clips in My clips");
            return;
        }
        var names = await Task.Run(() => GameData.NamesIn(path));
        if (IsDisposed || _showing) return;
        if (names.Length == 0) { Say(Path.GetFileName(path) + " holds no clip that reads"); return; }
        bool same = path == mine;
        if (same && !string.Equals(_stage.ClipRef?.File, path, StringComparison.OrdinalIgnoreCase)) return;   // another clip was picked meanwhile
        var clip = same && names.Contains(_stage.ClipRef!.Name) ? _stage.ClipRef! : new ClipRef(names[0], names[0], path);
        Say(_stage.SetClip(clip, same) ? $"{(same ? "Loaded again" : "New export")}: {clip.Name}{WrongHold}" : $"This fighter cannot play {clip.Name}");
    }

    /// <summary>Said of a clip that does not move the weapon into the hand.</summary>
    string WrongHold => _stage.Fighter is { Weapon: not null } f && _stage.Clip is { } c && f.HoldCorrected(c) ? ". This file leaves the weapon at the wrist: corrected here, not in the game" : "";

    void OpenClip()
    {
        using var d = new OpenFileDialog { Filter = "Kenshi animation (*.skeleton)|*.skeleton", InitialDirectory = _library.Roots.FirstOrDefault() ?? "" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var names = GameData.NamesIn(d.FileName);
        if (names.Length == 0) { Say("That file holds no clip that reads"); return; }
        PlayClip(new ClipRef(names[0], names[0], d.FileName));
    }

    void AddFolder()
    {
        using var d = new FolderBrowserDialog { Description = "A folder of .skeleton clips to list and watch" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        _library.Add(d.SelectedPath);
        if (!_memory.ClipFolders.Contains(d.SelectedPath)) _memory.ClipFolders.Add(d.SelectedPath);
        ListLab();
    }

    // ---- Hitting ------------------------------------------------------------------------------------------------------------------------

    Vector3 HitDirection() => Vector3.Normalize(_camera.Forward with { Y = Math.Clamp(_camera.Forward.Y, -0.35f, 0.35f) });

    /// <summary>Hits what is under a point of the stage; false for a miss.</summary>
    public bool HitAt(Point p, Size size)
    {
        var ray = _camera.Ray((p.X + 0.5f) / size.Width, (p.Y + 0.5f) / size.Height, (float)size.Width / size.Height);
        (Stage Who, string Bone, Vector3 Point)? best = null;
        foreach (var s in Stages)
            if (s.Pick(_camera.Eye, ray) is { } h && (best is null || Vector3.Distance(h.Point, _camera.Eye) < Vector3.Distance(best.Value.Point, _camera.Eye))) best = (s, h.Bone, h.Point);
        if (best is not { } hit) return false;
        (_aim, _aimAge) = (hit.Point, 0);
        hit.Who.Hit(new Blow(hit.Bone, HitDirection(), _damage, _projectile));
        Say($"Hit {hit.Bone.Replace("Bip01 ", "")} for {_damage:0}");
        return true;
    }

    void HitAgain() => _stage.Hit((_stage.LastBlow ?? new Blow("Bip01 Spine2", HitDirection(), _damage, _projectile)) with { Damage = _damage, Projectile = _projectile });

    // ---- Input --------------------------------------------------------------------------------------------------------------------------

    void Drag(MouseEventArgs e)
    {
        int dx = e.X - _mouse.X, dy = e.Y - _mouse.Y;
        if (_press is { Moved: false } p)
        {
            if (Math.Abs(e.X - p.At.X) + Math.Abs(e.Y - p.At.Y) < 5) return;
            _press = (p.At, true);
        }
        _mouse = e.Location;
        if (e.Button == MouseButtons.Left)
        {
            _going = null;
            _camera.Yaw -= dx * 0.008f;
            _camera.Pitch = Math.Clamp(_camera.Pitch + dy * 0.006f, -0.5f, 1.5f);
        }
        else if (e.Button is MouseButtons.Right or MouseButtons.Middle)
        {
            var right = Vector3.Normalize(Vector3.Cross(_camera.Forward, Vector3.UnitY));
            _camera.Target += (-right * dx + Vector3.Cross(right, _camera.Forward) * dy) * _camera.Distance * 0.0009f;
            _follow = false;
        }
    }

    bool _follow = true;
    /// <summary>The bone the camera stays on; null: the hips, followed softly.</summary>
    public string? Watched;

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (key == Keys.F1) { ToggleHelp(); return true; }
        if (ActiveControl is TextBox || GetFocused() is TextBox) return base.ProcessCmdKey(ref msg, key);
        switch (key)
        {
            case Keys.Space: TogglePlay(); return true;
            case Keys.OemPeriod: Step(); return true;
            case Keys.H: HitAgain(); return true;
            case Keys.K: _stage.KnockOut(HitDirection(), _damage); return true;
            case Keys.G: _stage.GetUp(); return true;
            case Keys.R: _stage.Reset(); return true;
            case Keys.F: CentreCamera(); return true;
            default: return base.ProcessCmdKey(ref msg, key);
        }
    }

    Control? GetFocused()
    {
        Control? c = ActiveControl;
        while (c is ContainerControl { ActiveControl: { } inner }) c = inner;
        return c;
    }

    void TogglePlay() { _playing = !_playing; _play.Set(_playing ? "Pause" : "Play", _playing ? Sign.Pause : Sign.Play); }
    void Step() { if (_playing) TogglePlay(); _step += 1f / 60; }
    void ToggleHelp() { _help.Visible = !_help.Visible; _help.BringToFront(); }
    public void ShowHelp() { if (!_help.Visible) ToggleHelp(); }
    void Say(string text) => _status.Text = text;

    // ---- Each frame ---------------------------------------------------------------------------------------------------------------------

    /// <summary>Draws one frame after another while no message waits. Swap waits for the screen, so frames come as evenly as the screen does.</summary>
    void Idle(object? sender, EventArgs e)
    {
        while (WindowState != FormWindowState.Minimized && !IsDisposed && !PeekMessageW(out _, 0, 0, 0, 0))
        {
            Frame();
            if (_clock.Elapsed.TotalSeconds - _last < 0.003) Thread.Sleep(3);   // a driver told never to wait for the screen
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct Msg { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; public uint Extra; }
    [DllImport("user32.dll")] static extern bool PeekMessageW(out Msg message, nint window, uint first, uint last, uint remove);

    /// <summary>Real times between frames, for --timing.</summary>
    public List<float>? FrameTimes;
    float _even = 1 / 60f;

    void Frame()
    {
        double now = _clock.Elapsed.TotalSeconds;
        float real = (float)Math.Clamp(now - _last, 0, 0.1);
        _last = now;
        FrameTimes?.Add(real);
        // The clock is read at uneven moments of an even screen: use the average unless a frame was really missed.
        _even += (real - _even) * 0.1f;
        if (MathF.Abs(real - _even) < _even * 0.4f) real = _even;
        if (WindowState == FormWindowState.Minimized || _view is null) return;
        float dt = (_playing ? real * _speed : 0) + _step;
        _step = 0;
        Advance(dt, real);
        Draw();
        _gl!.MakeCurrent();
        _view.Present();
        _gl.Swap();
    }

    /// <summary>Moves the stage on by game seconds and the window by real ones.</summary>
    public void Advance(float dt, float real)
    {
        if (_autoHit && (_sinceHit += dt) >= 3) { _sinceHit = 0; HitAgain(); }
        var stages = Stages;
        if (_showing) _show.Before(stages, dt, _loop);
        foreach (var s in stages)
            try { s.Update(dt); }
            catch (Exception e) when (e is InvalidOperationException or IndexOutOfRangeException or ArgumentException) { s.Reset(); Say("The ragdoll stopped and was reset: " + e.Message); }
        if (_showing)
        {
            _show.After(stages, dt, _damage);
            if (_show.News is { } news) { _news.Text = news; _show.News = null; }
            _tracks.Invalidate();
        }

        MoveCamera(real);
        if (_follow && stages.Where(s => s.Fighter is not null && (Watched is null || s == _stage) && s.Fighter.BoneMap.ContainsKey(Watched ?? "Bip01 Pelvis")).ToList() is { Count: > 0 } seen)
        {
            var at = seen.Aggregate(Vector3.Zero, (sum, s) => sum + Vector3.Transform(s.BonePosition[s.Fighter!.BoneMap[Watched ?? "Bip01 Pelvis"]], s.Placement)) / seen.Count;
            _camera.Target = Watched is null ? Vector3.Lerp(_camera.Target, at, 1 - MathF.Exp(-real * 4)) : at;
        }
        if (_aim is not null && (_aimAge += real) > 0.6f) _aim = null;

        if (_showing)
        {
            if (!_time.Held) _time.Value = _show.Length > 0 ? _show.Time / _show.Length : 0;
            Set(_timeText, $"{_show.Time:0.00} / {_show.Length:0.00} s");
        }
        else if (_stage.Clip is { } held && held.Clip.Length <= Fighter.HeldPose) Set(_timeText, "a held pose");
        else if (_stage.Clip is { } c && c.Clip.Length > 0)
        {
            if (!_time.Held) _time.Value = _stage.ClipTime / c.Clip.Length;
            Set(_timeText, $"{_stage.ClipTime:0.00} / {c.Clip.Length:0.00} s");
        }
        Set(_state, _stage.State);
    }

    static void Set(Words l, string text) { if (l.Text != text) l.Text = text; }

    public void Draw()
    {
        var size = _port.ClientSize;
        if (size.Width < 8 || size.Height < 8) return;
        _gl!.MakeCurrent();
        _view!.Draw(Stages, _camera, size.Width, size.Height, _bodies, _ghost, _aim);
    }

    // ---- Pictures for checks ------------------------------------------------------------------------------------------------------------

    public Camera Camera => _camera;
    public bool Bodies { set => _bodies = value; }
    public bool Ghost { set => _ghost = value; }
    public float Damage { set => _damage = value; }
    public int ArenaIndex { set { _arena.SetItems(ArenaNames, ArenaNames[value]); SetArena(value); } }
    public Size StageSize => _port.ClientSize;
    public Bitmap StagePicture() => _view!.Capture();

    /// <summary>The whole window with the stage's picture in it (a window off the screen cannot be photographed).</summary>
    public Bitmap WindowPicture()
    {
        var b = new Bitmap(ClientSize.Width, ClientSize.Height);
        using var g = Graphics.FromImage(b);
        using var whole = new Bitmap(Width, Height);
        DrawToBitmap(whole, new Rectangle(0, 0, Width, Height));
        var client = PointToScreen(Point.Empty);
        g.DrawImage(whole, -(client.X - Left), -(client.Y - Top));
        if (!_help.Visible)
        {
            using var stage = StagePicture();
            var at = _port.PointToScreen(Point.Empty);
            g.DrawImage(stage, at.X - client.X, at.Y - client.Y);
        }
        return b;
    }
}
