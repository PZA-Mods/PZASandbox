// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The window's side of the others in a scene (Extras.cs): the Scene page, who is there, where a click sends them, and writing them down.

using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.World;

namespace PZA.Sandbox;

public sealed partial class MainForm
{
    readonly List<Extra> _cast = [];
    readonly List<Prop> _props = [];
    /// <summary>One line of the page: somebody or something.</summary>
    sealed record Member(Extra? Who, Prop? What) { public string Name => Who?.What.Name ?? What!.What.Mesh; }
    Member? _chosen;
    Lines<Member> _castList = null!;
    Chooser<ClipRef> _castClip = null!;
    Slider _castFacing = null!, _castAge = null!, _castBlood = null!, _castSize = null!;
    Switch _fightersOn = null!, _clickSends = null!;
    Words _castHint = null!;
    bool _filling;
    static readonly ClipRef s_ownIdle = new("The game's own idle", "");
    static readonly ClipRef s_dead = new("Dead: falls and stays down", "", null, "dead");

    Control ScenePage()
    {
        var add = new Chooser<Choice>("Person", c => c.Label, AddPerson, 340, c => c.Source);
        add.SetItems([.. _data.Outfits.Where(c => c.Record is not null)], null);
        var animals = new Chooser<Choice>("Animal", c => c.Label, AddPerson, 340, c => c.Source);
        animals.SetItems([.. _data.Db.OfType(FcsRecordType.AnimalCharacter).Select(r => new Choice(r.ShownName(), r, GameData.SourceOf(r.StringId))).OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase)], null);
        var things = new Chooser<Choice>("Prop", c => c.Label, AddProp, 340, c => c.Source);
        things.Instead = () => { things.SetItems(MeshesOf(_data), null); things.Instead = null; things.OpenList(); };   // a long list, read when it is first wanted
        _castList = new Lines<Member>(m => m.Name) { Nothing = "Nobody yet. Add a person, an animal or a prop", Note = m => m.Who is { } x ? x.What.Path.Count > 1 ? $"{x.What.Path.Count} places" : "" : "prop", Picked = PickLine, Also = m => _sel.Contains(m) };
        _castClip = new Chooser<ClipRef>("Standing", c => c.Label, PickCastClip, 280);
        _castFacing = new Slider("Looks to, degrees (0: to you)", -180, 180, 5, 0, "0", v => Change("turning", x => x.Facing = v, p => p.Turn = v), "Or drag it with the right mouse button in the picture. While it stands: a walking one looks where it goes.", _tips);
        _castAge = new Slider("Age", 0, 1.5f, 0.05f, 1, "0.00", v => Change("the age of", x => x.Age = v, null), "Animals grow with their age, as in the game: 1 is grown up.", _tips);
        _castBlood = new Slider("Blood", 0, 1, 0.05f, 0, "0.00", v => Change("the blood on", x => x.Blood = v, null), "How bloody it looks.", _tips);
        _castSize = new Slider("Size of a prop", 0.1f, 5, 0.1f, 1, "0.0", v => Change("the size of", null, p => p.Size = v), "1 is its own size.", _tips);
        _clickSends = new Switch("A click on the ground sends it there", true, _ => { });
        _tips.SetToolTip(_clickSends, "At the second the lanes stand at: that is when it arrives. At the start: where it begins");
        _fightersOn = new Switch("The fighters are in the scene", true, _ => { });
        _castHint = new Words("", Skin.Dim, Skin.Small);
        var stay = new Pill("Stays put", () => { var go = _sel.Where(m => m.Who is { What.Path.Count: > 1 }).ToList(); if (go.Count == 0) return; Mark("the way of " + Named(go)); foreach (var m in go) m.Who!.What.Path.RemoveRange(1, m.Who.What.Path.Count - 1); CastChanged(); });
        _tips.SetToolTip(stay, "Forgets every place but its first");
        var feed = new Pill("Feed on the dead", FeedOnTheDead);
        _tips.SetToolTip(feed, "Whoever is chosen gathers round the nearest dead body and eats, if it has a clip for that");
        var over = new Pill("Start this location over", () => _ = StartOver());
        _tips.SetToolTip(over, "Takes everybody out and brings back who belongs there. Ctrl+Z takes that back");
        return Stack.Card((Words.Heading("Scene"), 0), (add, 0), (animals, 0), (things, 0), (_castList, 1), (_castHint, 0), (_clickSends, 0), (_castClip, 0), (_castFacing, 0), (_castAge, 0), (_castBlood, 0), (_castSize, 0),
            (Stack.Row((CopyPill(), 1), (PastePill(), 1), (UndoPill(), 1)), 0), (Stack.Row((stay, 1), (RemovePill(), 1)), 0), (feed, 0), (over, 0), (_fightersOn, 0));
    }

    Pill UndoPill() { var p = new Pill("Undo", Undo); _tips.SetToolTip(p, "Takes back what you did last to the others: Ctrl+Z. Ctrl+Y does it again"); return p; }
    Pill RemovePill() { var p = new Pill("Remove", RemoveChosen); _tips.SetToolTip(p, "Or the Delete key, or right-click it in the picture"); return p; }

    /// <summary>Everything of the game's that names a mesh of its own.</summary>
    static List<Choice> MeshesOf(GameData data) => [.. Enum.GetValues<FcsRecordType>().Where(t => t is not (FcsRecordType.Character or FcsRecordType.AnimalCharacter or FcsRecordType.Race)).SelectMany(t => data.Db.OfType(t))
        .Select(r => (r, File: r.GetPath("mesh"))).Where(x => x.File is { Length: > 0 }).DistinctBy(x => Path.GetFileName(x.File!.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase)
        .Select(x => new Choice(x.r.ShownName(), x.r, GameData.SourceOf(x.r.StringId))).OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase)];

    void Change(string does, Action<SceneExtra>? who, Action<SceneProp>? what)
    {
        if (_filling || _sel.Count == 0) return;
        Mark($"{does} {Named(_sel)}", does + string.Join(",", _sel.Select(m => (object?)m.Who ?? m.What).Select(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode)));
        foreach (var m in _sel)
        {
            if (m.Who is { } x) { who?.Invoke(x.What); x.Restart(); }
            if (m.What is { } p) what?.Invoke(p.What);
        }
    }

    async void AddPerson(Choice c)
    {
        if (_cast.Count >= 24) { Say("That is the most a scene can hold: 24 others"); return; }
        Say(c.Label + " is dressing");
        var what = new SceneExtra { Record = c.Record!.StringId, Name = c.Label, Seed = 1 + _cast.Count, Path = [[0, _cast.Count % 5 * 14 - 28, -20]] };
        try
        {
            var look = await Task.Run(() => Extra.Build(_data, what));
            if (IsDisposed) return;
            Mark("bringing " + c.Label);
            AddToCast(what, look);
            CastChanged();
            Choose(new Member(_cast[^1], null));
            Say(c.Label + " is on the stage. Click the ground to say where it begins; move the time and click again to send it somewhere");
        }
        catch (Exception e) when (GameData.BadFile(e)) { Say($"{c.Label} did not come: {e.Message}"); }
    }

    void AddProp(Choice c)
    {
        if (_props.Count >= 100) { Say("That is the most a scene can hold: 100 props"); return; }
        try
        {
            var thing = Prop.Build(_data, new SceneProp { Mesh = Path.GetFileName(c.Record!.GetPath("mesh").Replace('\\', '/')), At = [0, 0, -30] });
            Mark("bringing " + c.Label);
            _props.Add(thing);
            CastChanged();
            Choose(new Member(null, _props[^1]));
            Say(c.Label + " is on the stage. Click the ground to put it there");
        }
        catch (Exception e) when (GameData.BadFile(e)) { Say($"{c.Label} did not load: {e.Message}"); }
    }

    /// <summary>Shows one's settings on the page.</summary>
    void ShowChosen(Member? m)
    {
        _chosen = m;
        _castList.SetItems([.. _cast.Select(x => new Member(x, null)), .. _props.Select(x => new Member(null, x))], m);
        _filling = true;
        if (m?.Who is { } x)
        {
            List<ClipRef> clips = [s_ownIdle, s_dead, .. _data.ClipsOf(x.Stage.Fighter!.Look, x.Stage.Fighter.Rig)];
            _castClip.SetItems(clips, x.What.Dead ? s_dead : x.What.Clip is { } own ? clips.FirstOrDefault(c => c.Name == own) : s_ownIdle);
            (_castFacing.Value, _castAge.Value, _castBlood.Value) = (x.What.Facing ?? 0, x.What.Age, x.What.Blood);
        }
        else _castClip.SetItems([], null);
        if (m?.What is { } p) (_castFacing.Value, _castSize.Value) = (p.What.Turn, p.What.Size);
        _filling = false;
        _castHint.Text = _sel.Count > 1 ? $"{_sel.Count} chosen: what you change here is for all of them" : m?.Who is { } who ? string.Join("   ", who.What.Path.Select(k => $"{k[0]:0.0} s")) : "";
    }

    void PickCastClip(ClipRef c)
    {
        if (c == s_dead)
        {
            var die = _sel.Where(m => m.Who?.Stage.Fighter is not null).ToList();
            if (die.Count == 0) return;
            Mark("the death of " + Named(die));
            foreach (var m in die)
            {
                var x = m.Who!;
                (x.What.Dead, x.What.Once, x.What.Clip) = (true, true, Extra.LyingClip(_data, x.What, x.Stage.Fighter!));
                // It dies where it is at this moment, not where its way began.
                var (at, mid) = (x.Stage.Position, _show.Middle(Stages.Length));
                x.What.Path = [x.What.Path.Any(k => k.Length > 3) ? [0, R(at.X - mid.X), R(at.Z - mid.Z), R(at.Y)] : [0, R(at.X - mid.X), R(at.Z - mid.Z)]];
                x.Stage.Reset();
            }
            CastChanged();
            _show.Seek(0, Stages);
            Say($"{Named(die)}: dead. It falls and stays down. Choose the animals that eat and press Feed on the dead");
            return;
        }
        foreach (var m in _sel) if (m.Who is { What.Dead: true } alive) { (alive.What.Dead, alive.What.Once) = (false, false); alive.Stage.GetUp(); alive.Stage.Reset(); }
        string? name = c.Name.Length > 0 ? c.Name : null;
        var can = _sel.Where(m => m.Who?.Stage.Fighter is { } f && (name is null || f.Plain(name) is not null)).ToList();
        if (can.Count == 0) return;
        Mark("the clip of " + Named(can));
        foreach (var m in can) m.Who!.What.Clip = name;
        Say(name is not null ? $"{Named(can)}: {c.Name} while standing" : $"{Named(can)}: the game's own idle");
    }

    /// <summary>For checks: what everybody of the scene plays now, and how fast it goes.</summary>
    public string Playing() => string.Join("; ", _cast.Select(x => $"{x.What.Name} [{string.Join(" + ", (x.Stage.Own ?? []).Select(l => $"{l.Def.Clip.Name} {l.Weight:0.0#}@{l.Time:0.0}"))}] {x.Stage.State}"));

    /// <summary>For checks: the first one of that name dies; everybody else who lives feeds on the dead.</summary>
    public string MakeDead(string name)
    {
        if (_cast.FirstOrDefault(x => x.What.Name == name && !x.What.Dead) is not { } x) return "nobody called " + name;
        Choose(new Member(x, null));
        PickCastClip(s_dead);
        return $"{_status.Text} [lying clip: {x.What.Clip ?? "none"}; {x.Stage.State}]";
    }
    public string FeedAll() { _sel = [.. _cast.Where(x => !x.What.Dead).Select(x => new Member(x, null))]; FeedOnTheDead(); return _status.Text + " [" + string.Join(", ", _cast.Select(x => $"{x.What.Name}: {(x.What.Dead ? "dead, " + x.Stage.State : x.What.Clip)}")) + "]"; }

    /// <summary>Whoever is chosen gathers round the nearest dead body, looks at it and eats.</summary>
    void FeedOnTheDead()
    {
        var dead = _cast.Where(x => x.What.Dead).ToList();
        var eaters = _sel.Where(m => m.Who is { What.Dead: false }).Select(m => m.Who!).ToList();
        if (dead.Count == 0) { Say("Nobody is dead yet: choose somebody and pick \"Dead: falls and stays down\" under Standing"); return; }
        if (eaters.Count == 0) { Say("Choose who is to eat first: click them, or drag a box round them"); return; }
        Mark("the feeding of " + Named([.. eaters.Select(x => x.What.Name)]));
        static Vector2 At(Extra x) => new(x.What.Path[0][1], x.What.Path[0][2]);
        foreach (var group in eaters.GroupBy(x => dead.MinBy(d => Vector2.Distance(At(d), At(x)))!))
        {
            var body = group.Key;
            float size = body.Stage.Scale;
            int n = 0, all = group.Count();
            foreach (var x in group.OrderBy(x => MathF.Atan2(At(x).X - At(body).X, At(x).Y - At(body).Y)))
            {
                // Round the body, each from the side it was on, its head at the meat.
                float turn = all == 1 ? MathF.Atan2(At(x).X - At(body).X, At(x).Y - At(body).Y) : n * MathF.Tau / all + 0.4f, far = (16 + 6 * x.Stage.Scale) * MathF.Max(0.6f, size);
                n++;
                var by = new Vector3(MathF.Sin(turn) * far, 0, MathF.Cos(turn) * far);
                x.What.Path = [Beside(body.What.Path[0], ref by)];
                x.What.Facing = MathF.Round(MathF.Atan2(-by.X, -by.Z) * 180 / MathF.PI);
                string? eat = new[] { "eat", "eating", "feed", "attack1" }.FirstOrDefault(c => x.Stage.Fighter!.Plain(c) is not null);
                if (eat is not null) (x.What.Clip, x.What.Once) = (eat, false);
                x.Restart();
            }
        }
        CastChanged();
        Say($"{Named([.. eaters.Select(x => x.What.Name)])}: feeding. Blood (below) makes them and the body bloody");
    }

    void RemoveChosen()
    {
        if (_sel.Count == 0) { Say("Click somebody or something in the picture first, then remove it"); return; }
        var gone = _sel;
        Mark("removing " + Named(gone));
        (_held, _turning) = (null, null);
        _gl?.MakeCurrent();
        foreach (var m in gone)
        {
            if (m.Who is { } x) { _view?.SetFighter(null, x.Stage.Fighter); _cast.Remove(x); x.Dispose(); }
            if (m.What is { } p) _props.Remove(p);
        }
        _sel = [];
        CastChanged();
        Say(Named(gone) + $" {Are(gone.Count)} gone from the scene. Ctrl+Z brings {(gone.Count == 1 ? "it" : "them")} back");
    }

    // ---- Turning them in the picture ----------------------------------------------------------------------------------------------------

    /// <summary>What the right button turns, and whether the mouse has moved since it went down.</summary>
    (Member What, Point At, bool Moved)? _turning;
    (Point At, bool Moved)? _turnsWanderer;

    bool StartTurn(Point p)
    {
        _marked = false;
        if (WandererHere && Under(p) is { Any: true, What: null }) { _turnsWanderer = (p, false); return true; }
        if (Under(p) is not { Any: true, What: { } m }) return false;
        if (!_sel.Contains(m)) { _rightPages.Open(1); Choose(m); }
        _turning = (m, p, false);
        return true;
    }

    /// <summary>Turns it by the mouse's way sideways: the side towards you follows the mouse.</summary>
    void TurnTo(Point p)
    {
        if (_turnsWanderer is { } w)
        {
            if (!w.Moved && Math.Abs(p.X - w.At.X) + Math.Abs(p.Y - w.At.Y) < 5) return;
            _turnsWanderer = w with { Moved = true };
            MarkDrag("turning the wanderer");
            PutWanderer(null, MathF.IEEERemainder((Put?.Turn ?? 0) + (p.X - _mouse.X) * 0.6f, 360));
            return;
        }
        if (_turning is not { } t || !t.Moved && Math.Abs(p.X - t.At.X) + Math.Abs(p.Y - t.At.Y) < 5) return;
        _turning = t with { Moved = true };
        MarkDrag("turning " + Named(_sel));
        TurnBy(_sel, (p.X - _mouse.X) * 0.6f);
    }

    static float TurnOf(Member m) => m.Who is { } x ? x.What.Facing ?? 0 : m.What!.What.Turn;
    void TurnBy(Member m, float by)
    {
        float to = MathF.Round(MathF.IEEERemainder(TurnOf(m) + by, 360), 1);
        if (m.Who is { } x) { x.What.Facing = to; x.Restart(); } else m.What!.What.Turn = to;
        if (m == _chosen) { _filling = true; _castFacing.Value = to; _filling = false; }
        Say(m.Who is { What.Path.Count: > 1 } ? $"{m.Name} looks to {to:0} degrees while it stands; walking, it looks where it goes" : $"{m.Name} looks to {to:0} degrees");
    }

    void TurnBy(IReadOnlyList<Member> some, float by)
    {
        foreach (var m in some) TurnBy(m, by);
        if (some.Count > 1) Say(Named(some) + " turn");
    }

    ContextMenuStrip? _menu;
    void MenuFor(Point p)
    {
        _menu?.Dispose();
        _menu = new ContextMenuStrip { Font = Skin.Normal, BackColor = Skin.Card, ForeColor = Skin.Text, ShowImageMargin = false, Renderer = new ToolStripProfessionalRenderer(new MenuColours()) { RoundedEdges = false } };
        void Add(string name, Action go, string? key = null) => _menu.Items.Add(new ToolStripMenuItem(name, null, (_, _) => go()) { ForeColor = Skin.Text, ShortcutKeyDisplayString = key });
        void Turn(Func<Member, float> by) { Mark("turning " + Named(_sel)); foreach (var x in _sel.ToList()) TurnBy(x, by(x)); }
        Add("Look at me", () => Turn(x => -TurnOf(x)));
        Add("Turn left", () => Turn(_ => -45));
        Add("Turn right", () => Turn(_ => 45));
        Add("Turn around", () => Turn(_ => 180));
        string many = _sel.Count > 1 ? $" {Named(_sel)}" : "";
        Add("Copy" + many, CopyChosen, "Ctrl+C");
        Add("Duplicate" + many, Duplicate, "Ctrl+D");
        if (_copied is { } c) Add("Paste " + Named([.. c.Select(x => x.Name)]) + " here", () => Paste(p), "Ctrl+V");
        Add("Remove" + many, RemoveChosen, "Delete");
        _menu.Show(_port, p);
    }
    sealed class MenuColours : ProfessionalColorTable
    {
        public override Color MenuItemSelected => Skin.Hover;
        public override Color MenuItemBorder => Skin.Hover;
        public override Color MenuBorder => Skin.Edge;
        public override Color ToolStripDropDownBackground => Skin.Card;
    }

    /// <summary>For a check: turns what is at a point of the picture by a drag of so many pixels, then removes it when asked.</summary>
    public string TurnOn(PointF at, int by, bool remove, bool undo = false)
    {
        Point p = new((int)(at.X * _port.Width), (int)(at.Y * _port.Height));
        _mouse = p;
        if (!StartTurn(p)) return "nothing there";
        if (_turnsWanderer is not null)
        {
            for (int k = 1; k <= 10; k++) { var q = p with { X = p.X + by * k / 10 }; TurnTo(q); _mouse = q; }
            _turnsWanderer = null;
            return $"the wanderer to {Put?.Turn ?? 0:0.#} degrees";
        }
        var m = _turning!.Value.What;
        float was = TurnOf(m);
        for (int k = 1; k <= 10; k++) { var q = p with { X = p.X + by * k / 10 }; TurnTo(q); _mouse = q; }
        _turning = null;
        string said = $"{m.Name} from {was:0.#} to {TurnOf(m):0.#} degrees";
        if (!remove) return said;
        var key = new Message();
        ActiveControl = null;
        return said + (ProcessCmdKey(ref key, Keys.Delete) && !_cast.Contains(m.Who!) && !_props.Contains(m.What!) ? ", removed" : ", NOT removed")
            + (undo && ProcessCmdKey(ref key, Keys.Control | Keys.Z) ? ", undone" : "");
    }

    /// <summary>A click on the ground: whoever is chosen is there at this second. False: the click is for somebody else.</summary>
    bool SendTo(Vector3 ray)
    {
        if (!_scenePage.Visible || !_clickSends.Checked || _chosen is not { } m || SpotUnder(ray) is not { } hit) return false;
        var at = hit.At - _show.Middle(Stages.Length);
        Mark("sending " + m.Name);
        if (m.What is { } p) { (p.What.At[0], p.What.At[2], p.What.Level) = (R(at.X), R(at.Z), hit.Floor ? R(hit.At.Y) : null); CastChanged(); return true; }
        var path = m.Who!.What.Path;
        float t = _show.Time < 0.15f || !_showing ? 0 : R(_show.Time);
        path.RemoveAll(k => MathF.Abs(k[0] - t) < 0.15f);
        path.Add(hit.Floor ? [t, R(at.X), R(at.Z), R(hit.At.Y)] : [t, R(at.X), R(at.Z)]);
        path.Sort((a, b) => a[0].CompareTo(b[0]));
        if (path[0][0] > 0) path.Insert(0, [0, .. path[0][1..]]);
        m.Who.Restart();
        CastChanged();
        Say(t == 0 ? $"{m.Name} begins there" : $"{m.Name} is there at {t:0.0} s");
        return true;
    }

    // ---- Moving them in the picture -----------------------------------------------------------------------------------------------------

    /// <summary>What the mouse holds: one of the others, or the fighters (null).</summary>
    (Member? What, Vector3 Last, Size Off)? _held;

    /// <summary>Where in the picture a point of the stage is; null behind the eye.</summary>
    Point? InPicture(Vector3 p)
    {
        var c = Vector4.Transform(new Vector4(p, 1), _camera.ViewProjection(StageAspect));
        return c.W < 1 ? null : new((int)((c.X / c.W + 1) / 2 * _port.Width), (int)((1 - c.Y / c.W) / 2 * _port.Height));
    }

    /// <summary>A box in the picture round some points of the stage; null behind the eye.</summary>
    RectangleF? BoxOf(IEnumerable<Vector3> points)
    {
        var size = _port.ClientSize;
        var vp = _camera.ViewProjection(StageAspect);
        float l = float.MaxValue, t = float.MaxValue, r = float.MinValue, b = float.MinValue;
        foreach (var p in points)
        {
            var c = Vector4.Transform(new Vector4(p, 1), vp);
            if (c.W < 1) return null;
            float x = (c.X / c.W + 1) / 2 * size.Width, y = (1 - c.Y / c.W) / 2 * size.Height;
            (l, t, r, b) = (MathF.Min(l, x), MathF.Min(t, y), MathF.Max(r, x), MathF.Max(b, y));
        }
        int room = LogicalToDeviceUnits(5);
        return RectangleF.FromLTRB(l - room, t - room, r + room, b + room);
    }

    static IEnumerable<Vector3> Corners(Vector3 low, Vector3 high, Matrix4x4 to)
    {
        for (int k = 0; k < 8; k++) yield return Vector3.Transform(new Vector3((k & 1) == 0 ? low.X : high.X, (k & 2) == 0 ? low.Y : high.Y, (k & 4) == 0 ? low.Z : high.Z), to);
    }
    static IEnumerable<Vector3> BonesOf(Stage s) => s.Fighter is null ? [] : s.BonePosition.Select(b => Vector3.Transform(b, s.Placement));
    IEnumerable<Vector3> PointsOf(Member m) => m.Who is { } x ? BonesOf(x.Stage) : Corners(m.What!.Low, m.What.High, m.What.World);

    /// <summary>Who or what is under a point of the picture: the smallest, when several are. An empty member: the fighters, or the title's wanderer when they are out.</summary>
    (bool Any, Member? What) Under(Point p)
    {
        if (!_scenePage.Visible && _camera.Place is null) return default;
        (bool, Member?) best = default;
        float least = float.MaxValue;
        void Try(Member? m, IEnumerable<Vector3> points)
        {
            if (BoxOf(points) is { } box && box.Contains(p) && box.Width * box.Height is var area && area < least) (best, least) = ((true, m), area);
        }
        foreach (var x in _cast) Try(new Member(x, null), BonesOf(x.Stage));
        foreach (var x in _props) { var m = new Member(null, x); Try(m, PointsOf(m)); }
        if (_camera.Place is not null && _fightersOn.Checked) foreach (var s in Stages) Try(null, BonesOf(s));
        if (WandererHere) Try(null, BonesOf(_wanderer!));
        return best;
    }

    bool Take(Point p)
    {
        _marked = false;
        if (Under(p) is not { Any: true } u) return false;
        // Held by the feet: the mouse stays as far from them as it was, so whoever is dragged stays under it.
        var feet = u.What is { } w ? w.Who?.Stage.Position ?? w.What!.World.Translation : WandererHere ? _feet : Vector3.Zero;
        var off = InPicture(feet) is { } s ? new Size(s.X - p.X, s.Y - p.Y) : Size.Empty;
        if (u.What is null && WandererHere) { _held = (null, feet, off); return true; }
        // From where it stands: what the mouse points at may be a wall before it.
        if (SpotUnder(RayAt(p + off)) is not { } at) return false;
        _held = (u.What, u.What is null ? at.At : feet, off);
        if (u.What is { } m)
        {
            if (!_sel.Contains(m)) { _rightPages.Open(1); Choose(m); }
            _from = [.. _sel.Select(AsIs)];
        }
        return true;
    }
    Vector3 RayAt(Point p) => _camera.Ray((p.X + 0.5f) / _port.Width, (p.Y + 0.5f) / _port.Height, StageAspect);

    /// <summary>Slides what is held along the ground, its whole way with it.</summary>
    public void Carry(Point p)
    {
        if (_held is { What: null } him && WandererHere) { MarkDrag("moving the wanderer"); CarryWanderer(RayAt(p + him.Off)); return; }
        if (_held is not { } h || SpotUnder(RayAt(p + h.Off)) is not { } spot) return;
        var at = spot.At;
        var by = at - h.Last;
        void Shift(Member m)
        {
            if (m.Who is { } x) { foreach (var k in x.What.Path) (k[1], k[2]) = (MathF.Round(k[1] + by.X, 2), MathF.Round(k[2] + by.Z, 2)); x.Restart(); }
            if (m.What is { } o) (o.What.At[0], o.What.At[2]) = (MathF.Round(o.What.At[0] + by.X, 2), MathF.Round(o.What.At[2] + by.Z, 2));
        }
        if (h.What is { } one) { MarkDrag("moving " + Named(_sel)); CarryAll(one, by, spot); return; }
        // The fighters go: everything else is counted from them, so it goes the other way.
        if (_camera.Place is not { } was) return;
        MarkDrag("moving the fighters");
        var (from, eye) = (_spot, was.Eye);
        MoveSpot(p.X - _mouse.X, p.Y - _mouse.Y);
        if (_spot == from || _camera.Place is not { } now) return;
        by = now.Eye - eye;                                   // the eye stays where it is in the world: this is how far the middle went
        foreach (var x in _cast) Shift(new Member(x, null));
        foreach (var x in _props) Shift(new Member(null, x));
        foreach (var k in _cast.SelectMany(x => x.What.Path)) if (k.Length > 3) k[3] = MathF.Round(k[3] + by.Y, 2);
        foreach (var o in _props) if (o.What.Level is { } level) o.What.Level = MathF.Round(level + by.Y, 2);
    }

    /// <summary>The rings under those who are chosen.</summary>
    List<(Vector3 At, float Wide)> Rings() => _scenePage.Visible ? [.. _sel.Select(Ring)] : [];
    static (Vector3 At, float Wide) Ring(Member m)
    {
        if (m.Who is { } x) return (x.Stage.Position, 7 * MathF.Max(0.6f, x.Stage.Scale));
        var p = m.What!;
        return (p.World.Translation, MathF.Max(5, Vector3.Distance(p.Low with { Y = 0 }, p.High with { Y = 0 }) / 2 * p.What.Size));
    }

    // ---- Into the game ------------------------------------------------------------------------------------------------------------------

    /// <summary>Saves the scene where PZA's Scene Scouter looks for scenes, asks it for this one, and starts Meitou when it is not running.</summary>
    void SeeInGame()
    {
        if (_camera.Place is null) { Say("Pick a Location first: that is where the scene plays in the game"); return; }
        if (_show.Length <= 0) { Say("The scene is empty: add people on the Scene page, or put clips on the lanes"); return; }
        if (Stages.Any(s => s.Fighter is null)) { Say("A fighter is still dressing"); return; }
        try
        {
            Directory.CreateDirectory(SceneFolder);
            string file = Path.Combine(SceneFolder, "From the Sandbox" + SceneFile.Extension);
            SaveTo(file);
            File.WriteAllText(Path.Combine(SceneFolder, "play-now.txt"), Path.GetFileName(file));
            if (System.Diagnostics.Process.GetProcessesByName("MeitouClient").Any(p => p.MainWindowHandle != 0)) { Say("Sent to the game: its title screen changes to this scene in a moment"); return; }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(PlacePhoto.Client()) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(PlacePhoto.Client())! });
            Say("Meitou is starting: this scene plays on its title screen (it needs PZA's Scene Scouter 0.10)");
        }
        catch (Exception e) when (GameData.BadFile(e) || e is System.ComponentModel.Win32Exception) { Say("Not sent to the game: " + e.Message); }
    }

    /// <summary>All its way at one height: on a floor, or on the ground (null).</summary>
    static void Stand(Member m, float? floor)
    {
        if (m.What is { } o) o.What.Level = floor is { } y ? MathF.Round(y, 2) : null;
        if (m.Who is { } x) for (int i = 0; i < x.What.Path.Count; i++) x.What.Path[i] = floor is { } h ? [.. x.What.Path[i][..3], MathF.Round(h, 2)] : x.What.Path[i][..3];
    }

    /// <summary>Where on the stage somebody stands who is put where a ray points: on the ground, or on a building's floor.</summary>
    (Vector3 At, bool Floor)? SpotUnder(Vector3 ray)
    {
        var land = GroundHit(ray);
        if (_camera.Place is { } place && Floors.Now(place.Place) is { } floors
            && floors.Stand(place.ToWorld(_camera.Eye), place.WayToWorld(ray), land is { } l ? Vector3.Distance(l, _camera.Eye) + 3 : 4000, w => _stage.GroundUnder(place.ToStage(w) + new Vector3(0, 1000, 0)) + place.Origin.Y) is { } on)
            return float.IsFinite(on.At.Y) ? (place.ToStage(on.At), on.Floor) : null;
        return land is { } at ? (at, false) : null;
    }

    Vector3? GroundHit(Vector3 ray)
    {
        for (float far = 1; far < 4000; far += far < 200 ? 0.5f : 2)
        {
            var p = _camera.Eye + ray * far;
            if (_stage.GroundUnder(p) is var y && float.IsFinite(y) && p.Y <= y) return p with { Y = y };
        }
        return null;
    }

    /// <summary>Takes the place of everybody and everything that was there.</summary>
    void SetCast(List<(SceneExtra What, Fighter Look)> cast, List<Prop> props)
    {
        _gl?.MakeCurrent();
        foreach (var x in _cast) { _view?.SetFighter(null, x.Stage.Fighter); x.Dispose(); }
        _cast.Clear();
        (_sel, _chosen) = ([], null);
        foreach (var (what, look) in cast) AddToCast(what, look);
        _props.Clear();
        _props.AddRange(props);
        CastChanged();
    }

    void AddToCast(SceneExtra what, Fighter look)
    {
        var stage = new Stage(_data);
        stage.SetArena(_stage.Arena);
        stage.SetFighter(look);
        _gl?.MakeCurrent();
        _view?.SetFighter(look, null);
        _cast.Add(new Extra { What = what, Stage = stage });
    }

    void CastChanged()
    {
        _show.CastEnd = _cast.Count + _props.Count == 0 ? 0 : MathF.Max(_show.LastEnd > 0 ? 0 : 10, _cast.Select(x => x.End).DefaultIfEmpty().Max());
        if (_view is not null) _view.Props = [.. _props, .. _ledge];
        if (_cast.Count + _props.Count > 0) ShowMode(true); else if (_show.Length <= 0) ShowMode(false);
        ChooseAll(_sel.Where(m => m.Who is { } x ? _cast.Contains(x) : _props.Contains(m.What!)));
        _tracks.Invalidate();
    }

    void MoveCast(float dt)
    {
        var middle = _show.Middle(Stages.Length);
        foreach (var x in _cast) { x.Place(_data, _show.Time, middle); x.Stage.Update(dt); }
        foreach (var p in _props) p.Place(_stage, middle);
        PoseWanderer(dt);
    }

    /// <summary>Everybody the picture shows.</summary>
    List<Stage> Seen => [.. _fightersOn.Checked ? Stages : _camera.Place is not null && _wanderer?.Fighter is not null ? [_wanderer] : [], .. _cast.Select(x => x.Stage)];

    void WriteCast(SceneFile file)
    {
        bool raised = _camera.Place is { Raised: true };
        if (raised) { MoveCast(0); foreach (var p in _props) p.What.Level ??= MathF.Round(p.World.Translation.Y - p.What.At[1], 2); }
        file.Extras = _cast.Count > 0 ? [.. _cast.Select(x => x.What)] : null;
        file.Cast = _cast.Count > 0 ? [.. _cast.Select(x => x.Write(_data, file.Length, _show.Middle(Stages.Length), raised))] : null;
        file.Props = _props.Count > 0 ? [.. _props.Select(p => p.What)] : null;
        file.NoFighters = _fightersOn.Checked ? null : true;
        WriteWanderer(file);
        var mods = _cast.Select(x => GameData.SourceOf(x.What.Record)).Where(m => m != GameData.Vanilla);
        file.Needs = [.. file.Needs.Concat(mods).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }
}
