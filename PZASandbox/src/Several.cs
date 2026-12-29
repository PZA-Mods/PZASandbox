// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Choosing several of a scene's people and things at once, moving them together, and taking back what was done to them.

using System.Numerics;

namespace PZA.Sandbox;

public sealed partial class MainForm
{
    // ---- Who is chosen ------------------------------------------------------------------------------------------------------------------

    /// <summary>Everybody and everything that is chosen; <see cref="_chosen"/> is the last of them, whose settings the page shows.</summary>
    List<Member> _sel = [];
    /// <summary>The box drawn with the mouse, and who was chosen before it.</summary>
    (Point From, Point To, List<Member> Had)? _box;
    bool _toggled;

    IEnumerable<Member> Everybody => [.. _cast.Select(x => new Member(x, null)), .. _props.Select(x => new Member(null, x))];

    void Choose(Member? m) { _sel = m is null ? [] : [m]; ShowChosen(m); }
    void ChooseAll(IEnumerable<Member> some) { _sel = [.. some.Distinct()]; ShowChosen(_sel.LastOrDefault()); }
    void Toggle(Member m) => ChooseAll(_sel.Contains(m) ? _sel.Where(x => x != m) : _sel.Append(m));

    /// <summary>A click in the list: Ctrl takes one more or one less, Shift all up to it.</summary>
    void PickLine(Member m)
    {
        if ((ModifierKeys & Keys.Control) != 0) { Toggle(m); return; }
        var all = Everybody.ToList();
        if ((ModifierKeys & Keys.Shift) == 0 || _chosen is not { } from || all.IndexOf(from) is not (>= 0 and var a)) { Choose(m); return; }
        int b = all.IndexOf(m);
        ChooseAll([.. all.GetRange(Math.Min(a, b), Math.Abs(a - b) + 1).Where(x => x != from), from]);
    }

    static string Named(IReadOnlyList<Member> some) => Named([.. some.Select(m => m.Name)]);
    static string Named(IReadOnlyList<string> names) => names.Count == 1 ? names[0] : names.Distinct().Count() == 1 ? $"{names.Count} {names[0]}" : $"{names.Count} of them";
    static string Are(int n) => n == 1 ? "is" : "are";

    void SayChosen()
    {
        if (_sel.Count == 0) Say("Nobody is chosen");
        else Say(Named(_sel) + $" {Are(_sel.Count)} chosen. Drag: move. Right-drag: turn. " + (_sel.Count == 1 ? "Shift+click or a box: more of them. " : "") + "Ctrl+C, Ctrl+V: copy. Delete: remove");
    }

    void SelectAll() { OpenScene1(); ChooseAll(Everybody); SayChosen(); }
    void OpenScene1() { if (!_scenePage.Visible) _rightPages.Open(1); }

    /// <summary>The left button went down.</summary>
    void PressAt(Point p, bool shift, bool ctrl)
    {
        (_press, _toggled, _box, _held) = ((p, false), false, null, null);
        var under = Under(p);
        if (shift && under is { Any: true, What: { } m }) { OpenScene1(); Toggle(m); _toggled = true; if (!_sel.Contains(m)) return; }
        if (under.Any) { _copyOnDrag = Take(p) && _held?.What is not null && ctrl; return; }
        // In a location the picture cannot turn, so a drag beside everybody draws a box; in the studio with Shift.
        if (shift || _camera.Place is not null) _box = (p, p, shift ? [.. _sel] : []);
    }

    /// <summary>The left button came up.</summary>
    void ReleaseAt(Point p)
    {
        bool still = _press is { Moved: false };
        var held = _held;
        (_press, _held) = (null, null);
        if (_box is { } box) { _box = null; if (!still) { if (_sel.Count > 0) OpenScene1(); SayChosen(); return; } }
        if (!still) { if (held is not null) CastChanged(); return; }
        if (_toggled) { SayChosen(); return; }
        if (held?.What is { } one) { if (_sel.Count > 1) Choose(one); SayChosen(); }
        else if (_sel.Count > 1) { Choose(null); SayChosen(); }      // a click beside many lets them go; it does not send them all there
        else HitAt(p, _port.ClientSize);
    }

    void DrawBox(Point to)
    {
        if (_box is not { } b) return;
        _box = b with { To = to };
        var r = Rectangle.FromLTRB(Math.Min(b.From.X, to.X), Math.Min(b.From.Y, to.Y), Math.Max(b.From.X, to.X), Math.Max(b.From.Y, to.Y));
        List<Member> now = [.. b.Had.Concat(Everybody.Where(m => BoxOf(PointsOf(m)) is { } on && r.Contains((int)(on.X + on.Width / 2), (int)(on.Y + on.Height / 2)) && !Hidden(m))).Distinct()];
        if (!now.SequenceEqual(_sel)) ChooseAll(now);
    }

    /// <summary>Somebody behind a wall is not in the picture, so a box does not take it.</summary>
    bool Hidden(Member m) => m.Who is { } x && _camera.Place is { } view && Floors.Now(view.Place) is { } floors && !Free(floors, view, x.Stage.Position);

    // ---- Moving them together -----------------------------------------------------------------------------------------------------------

    /// <summary>Everybody who goes with the mouse, as they were when it took hold.</summary>
    List<(Member Who, SceneExtra? Way, SceneProp? Thing)> _from = [];

    static (Member, SceneExtra?, SceneProp?) AsIs(Member m) => (m, m.Who is { } x ? Twin(x.What) : null, m.What is { } p ? Twin(p.What) : null);

    static float R(float x) => MathF.Round(x, 2);

    /// <summary>The floor of a building under a spot of the stage, near a height; null: the ground is what is there.</summary>
    float? FloorNear(float x, float z, float y)
    {
        if (_camera.Place is not { } view || Floors.Now(view.Place) is not { } floors) return null;
        var p = new Vector3(x, y + 12, z);
        float land = _stage.GroundUnder(p with { Y = p.Y - 30 });     // it looks from 30 over the point
        return float.IsFinite(land) && land < p.Y && floors.Under(view.ToWorld(p), p.Y - land + 1) is { } f ? f - view.Origin.Y : null;
    }

    /// <summary>One place of a way, moved: on the floor that is there, or on the ground.</summary>
    float[] Moved(float[] k, Vector3 by, Vector3 middle)
    {
        var was = middle + new Vector3(k[1], 0, k[2]);
        float y = k.Length > 3 ? k[3] : Extra.Ground(_stage, was);
        var to = was + by;
        float[] now = [k[0], R(k[1] + by.X), R(k[2] + by.Z)];
        return FloorNear(to.X, to.Z, y + by.Y) is { } f ? [.. now, R(f)] : now;
    }

    void MoveBy(SceneExtra x, Vector3 by, Vector3 middle) { for (int i = 0; i < x.Path.Count; i++) x.Path[i] = Moved(x.Path[i], by, middle); }

    void MoveBy(SceneProp p, Vector3 by, Vector3 middle)
    {
        var k = Moved(p.Level is { } level ? [0, p.At[0], p.At[2], level] : [0, p.At[0], p.At[2]], by, middle);
        (p.At[0], p.At[2], p.Level) = (k[1], k[2], k.Length > 3 ? k[3] : null);
    }

    /// <summary>Puts everybody who is held where the one under the mouse went: they keep their places among each other.</summary>
    void CarryAll(Member held, Vector3 by, (Vector3 At, bool Floor) spot)
    {
        var middle = _show.Middle(Stages.Length);
        foreach (var (m, way, thing) in _from)
        {
            if (m.Who is { } x) { var to = Twin(way!); MoveBy(to, by, middle); x.What.Path = to.Path; x.Restart(); }
            if (m.What is { } p) { var to = Twin(thing!); MoveBy(to, by, middle); (p.What.At, p.What.Level) = (to.At, to.Level); }
            if (m == held && m.Who is not { What.Path.Count: > 1 }) Stand(m, spot.Floor ? spot.At.Y : null);
        }
    }

    // ---- Taking back --------------------------------------------------------------------------------------------------------------------

    /// <summary>Everybody and everything as they were before something was done.</summary>
    sealed record Snap(string? Key, string Says, PointF Spot, bool Raised, (string Code, Vector3 At, float Turn, bool Rock)? Put, List<(SceneExtra What, Fighter Look)> Cast, List<(Prop Thing, SceneProp What)> Props);
    readonly List<Snap> _undo = [], _redo = [];
    bool _marked;

    Snap Now(string says, string? key = null) => new(key, says, _spot, _camera.Place?.Raised is true, _put, [.. _cast.Where(x => x.Stage.Fighter is not null).Select(x => (Twin(x.What), x.Stage.Fighter!))], [.. _props.Select(p => (p, Twin(p.What)))]);

    /// <summary>Before something is done to the scene. The same <paramref name="key"/> again (a slider on its way) is one thing.</summary>
    void Mark(string says, string? key = null)
    {
        if (key is not null && _undo.Count > 0 && _undo[^1].Key == key) return;
        _undo.Add(Now(says, key));
        if (_undo.Count > 60) _undo.RemoveAt(0);
        _redo.Clear();
    }

    /// <summary>The same for a drag: once, when it really moves something.</summary>
    void MarkDrag(string says) { if (_marked) return; _marked = true; Mark(says); }

    void Undo() => Back(_undo, _redo, "Taken back: ");
    void Redo() => Back(_redo, _undo, "Done again: ");

    void Back(List<Snap> from, List<Snap> to, string says)
    {
        if (from.Count == 0) { Say(from == _undo ? "Nothing to take back" : "Nothing to do again"); return; }
        var s = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(Now(s.Says));
        Bring(s);
        Say(says + s.Says);
    }

    void Bring(Snap s)
    {
        (_held, _turning, _box, _ledgeOf) = (null, null, null, null);
        _put = s.Put;
        if (_camera.Place is { } was && (s.Spot != _spot || s.Raised != was.Raised))
            try { Stand(was.At(_data, s.Spot.X, s.Spot.Y, s.Raised)); _spot = s.Spot; } catch (Exception e) when (GameData.BadFile(e)) { }
        var had = Everybody.ToHashSet();
        var old = _cast.ToList();
        _gl?.MakeCurrent();
        foreach (var x in old) if (!s.Cast.Any(c => c.Look == x.Stage.Fighter)) { _view?.SetFighter(null, x.Stage.Fighter); x.Dispose(); }
        _cast.Clear();
        foreach (var (what, look) in s.Cast)
        {
            if (old.FirstOrDefault(x => x.Stage.Fighter == look) is { } there) { there.What = Twin(what); there.Restart(); _cast.Add(there); }
            else AddToCast(Twin(what), look);
        }
        _props.Clear();
        foreach (var (thing, what) in s.Props) { thing.What = Twin(what); _props.Add(thing); }
        // Whoever came back is chosen; else those who were and are still there.
        var back = Everybody.Where(m => !had.Contains(m)).ToList();
        if (back.Count > 0 && had.Count > 0) _sel = back;
        CastChanged();
    }

    // ---- For checks ---------------------------------------------------------------------------------------------------------------------

    Point Px(PointF f) => new((int)(f.X * _port.Width), (int)(f.Y * _port.Height));

    /// <summary>The mouse goes down at one point of the picture, moves to another and comes up there.</summary>
    public string Mouse(PointF from, PointF to, bool shift = false, bool ctrl = false, bool letGo = true)
    {
        ActiveControl = null;
        _mouse = Px(from);
        PressAt(_mouse, shift, ctrl);
        if (from != to) for (int k = 1; k <= 10; k++) Drag(new MouseEventArgs(MouseButtons.Left, 0, Px(new(from.X + (to.X - from.X) * k / 10, 0)).X, Px(new(0, from.Y + (to.Y - from.Y) * k / 10)).Y, 0));
        if (letGo) ReleaseAt(Px(to));
        return $"{_sel.Count} chosen. {_status.Text}";
    }

    public string Press(Keys key) { var m = new Message(); ActiveControl = null; return (ProcessCmdKey(ref m, key) ? "" : "NOT TAKEN: ") + _status.Text; }
    public int Chosen => _sel.Count;
}
