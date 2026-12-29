// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Copying and pasting the others of a scene, and where in a location somebody can stand and be seen.

using System.Numerics;
using System.Text.Json;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Simulation.Factions;

namespace PZA.Sandbox;

public sealed partial class MainForm
{
    /// <summary>What Ctrl+C took: its own copies, so that they stay as they were. The first is the one the mouse puts down.</summary>
    List<(SceneExtra? Who, SceneProp? What, string Name)>? _copied;
    bool _copyOnDrag;
    Point? _rightAt;
    Point? _pretend;     // where a check says the mouse is
    Point MouseSpot => _pretend ?? _port.PointToClient(Cursor.Position);

    Pill CopyPill() { var p = new Pill("Copy", CopyChosen); _tips.SetToolTip(p, "Ctrl+C. Or hold Ctrl and drag one out of it in the picture"); return p; }
    Pill PastePill() { var p = new Pill("Paste", () => Paste(null)); _tips.SetToolTip(p, "Beside the last one. Ctrl+V puts it where the mouse is"); return p; }

    static T Twin<T>(T of) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(of))!;

    static (SceneExtra? Who, SceneProp? What, string Name) CopyOf(Member m) => (m.Who is { } x ? Twin(x.What) : null, m.What is { } p ? Twin(p.What) : null, m.Name);

    void CopyChosen()
    {
        if (_chosen is not { } first) { Say("Click somebody or something in the picture first, then copy it"); return; }
        _copied = [CopyOf(first), .. _sel.Where(m => m != first).Select(CopyOf)];
        Say(Named(_sel) + $" {Are(_sel.Count)} copied. Point at the ground and press Ctrl+V, as often as you like, in any location");
    }

    void Duplicate()
    {
        var had = _copied;
        CopyChosen();
        if (_chosen is not null) Paste(null);
        _copied = had ?? _copied;
    }

    bool Full(IEnumerable<(SceneExtra? Who, SceneProp? What, string Name)> more)
    {
        if (_cast.Count + more.Count(c => c.Who is not null) <= 24 && _props.Count + more.Count(c => c.What is not null) <= 100) return false;
        Say("That is more than a scene can hold: 24 others and 100 props");
        return true;
    }

    /// <summary>More of what was copied, the first of them where the picture's point is on the ground; null: beside the last ones.</summary>
    async void Paste(Point? at)
    {
        if (_copied is not { } those) { Say("Nothing is copied yet: click somebody and press Ctrl+C"); return; }
        if (Full(those)) return;
        var middle = _show.Middle(Stages.Length);
        (Vector3 At, bool Floor)? to = at is { } p ? SpotUnder(RayAt(p)) : null;
        if (at is not null && to is null) { Say("There is no ground there"); return; }
        List<(SceneExtra? Who, SceneProp? What, string Name)> next = [.. those.Select(c => (c.Who is null ? null : Twin(c.Who), c.What is null ? null : Twin(c.What), c.Name))];
        // Everybody keeps his whole way and his place among the others; the first one begins where the mouse is.
        var by = new Vector3(10, 0, 0);
        if (to is { } t)
        {
            var f = next[0];
            float[] k = f.Who is { } w ? w.Path[0] : f.What!.Level is { } level ? [0, f.What.At[0], f.What.At[2], level] : [0, f.What.At[0], f.What.At[2]];
            var was = middle + new Vector3(k[1], 0, k[2]);
            by = t.At - was with { Y = k.Length > 3 ? k[3] : Extra.Ground(_stage, was) };
        }
        else
        {
            // Beside them, on whichever side none of them falls off something.
            float Drop(Vector3 way) => next.Max(c => (c.Who?.Path[0] ?? (c.What!.Level is { } l ? [0, c.What.At[0], c.What.At[2], l] : [0, c.What.At[0], c.What.At[2]])) is var k ? MathF.Abs(HeightOf(Moved(k, way, middle)) - HeightOf(k)) : 0);
            by = new[] { by, -by, new Vector3(0, 0, 10), new Vector3(0, 0, -10) }.OrderBy(w => MathF.Floor(Drop(w) / 5)).First();
        }
        foreach (var c in next) { if (c.Who is { } x) MoveBy(x, by, middle); if (c.What is { } thing) MoveBy(thing, by, middle); }
        await Add(next, "pasting ", to is null);
    }

    async Task Add(List<(SceneExtra? Who, SceneProp? What, string Name)> next, string does, bool goOn)
    {
        string names = Named([.. next.Select(c => c.Name)]);
        try
        {
            if (next.Any(c => c.Who is not null)) Say(names + " " + Are(next.Count) + " dressing");
            string place = Here;
            List<Fighter?> Looks() => [.. next.Select(c => c.Who is { } x ? Extra.Build(_data, x) : null)];
            var looks = _quiet ? Looks() : await Task.Run(Looks);
            if (IsDisposed || place != Here || Full(next)) return;
            var things = next.Select(c => c.What is { } w ? Prop.Build(_data, w) : null).ToList();
            Mark(does + names);
            var made = new List<Member>();
            for (int i = 0; i < next.Count; i++)
            {
                if (things[i] is { } thing) { _props.Add(thing); made.Add(new(null, thing)); }
                else { AddToCast(next[i].Who!, looks[i]!); made.Add(new(_cast[^1], null)); }
            }
            if (goOn) _copied = [.. made.Select(CopyOf)];
            _rightPages.Open(1);
            _sel = made;
            CastChanged();
            Say($"{(next.Count == 1 ? "Another " : "")}{names} {Are(next.Count)} there. Ctrl+V: once more. Ctrl+Z takes it back");
        }
        catch (Exception e) when (GameData.BadFile(e)) { Say($"{names} not pasted: {e.Message}"); }
    }

    /// <summary>Ctrl was held when the drag began: copies stay where they were, and the mouse goes on with those it holds.</summary>
    async void LeaveCopy()
    {
        _copyOnDrag = false;
        List<(SceneExtra? Who, SceneProp? What, string Name)> those = [.. _from.Select(f => (f.Way, f.Thing, f.Who.Name))];
        if (Full(those)) return;
        MarkDrag("copying " + Named([.. those.Select(c => c.Name)]));
        try
        {
            string place = Here;
            List<(SceneExtra? Who, SceneProp? What, string Name)> own = [.. those.Select(c => (c.Who is null ? null : Twin(c.Who), c.What is null ? null : Twin(c.What), c.Name))];
            var looks = await Task.Run(() => own.Select(c => c.Who is { } x ? Extra.Build(_data, x) : null).ToList());
            if (IsDisposed || place != Here || Full(own)) return;
            for (int i = 0; i < own.Count; i++) if (own[i].What is { } w) _props.Add(Prop.Build(_data, w)); else AddToCast(own[i].Who!, looks[i]!);
            CastChanged();
        }
        catch (Exception e) when (GameData.BadFile(e)) { Say("Not copied: " + e.Message); }
    }

    public void FightersOut() => _fightersOn.Set(false);

    void MenuOfGround(Point p)
    {
        if (_copied is not { } c) return;
        _menu?.Dispose();
        _menu = new ContextMenuStrip { Font = Skin.Normal, BackColor = Skin.Card, ForeColor = Skin.Text, ShowImageMargin = false, Renderer = new ToolStripProfessionalRenderer(new MenuColours()) { RoundedEdges = false } };
        _menu.Items.Add(new ToolStripMenuItem("Paste " + Named([.. c.Select(x => x.Name)]) + " here", null, (_, _) => Paste(p)) { ForeColor = Skin.Text, ShortcutKeyDisplayString = "Ctrl+V" });
        _menu.Show(_port, p);
    }

    /// <summary>For a check: Ctrl+C on what is at one point of the picture, Ctrl+V at another; then a duplicate that is taken back.</summary>
    public string CopyOn(PointF from, PointF to)
    {
        Point P(PointF f) => new((int)(f.X * _port.Width), (int)(f.Y * _port.Height));
        if (Under(P(from)) is not { Any: true, What: { } m }) return "nothing there";
        if (!_sel.Contains(m)) Choose(m);
        ActiveControl = null;
        var key = new Message();
        int had = _cast.Count + _props.Count;
        bool took = ProcessCmdKey(ref key, Keys.Control | Keys.C);
        _pretend = P(to);
        bool put = ProcessCmdKey(ref key, Keys.Control | Keys.V);
        _pretend = null;
        string said = $"{m.Name}: {(took && put ? _cast.Count + _props.Count - had : 0)} more";
        ProcessCmdKey(ref key, Keys.Control | Keys.D);
        int most = _cast.Count + _props.Count - had;
        ProcessCmdKey(ref key, Keys.Control | Keys.Z);
        return $"{said}, {most} with a duplicate, {_cast.Count + _props.Count - had} after undo";
    }

    // ---- The title screen's wanderer ----------------------------------------------------------------------------------------------------

    Stage? _wanderer;
    bool _wandererComes, _floorKnown;
    List<Prop> _ledge = [];
    PlaceView? _ledgeOf;
    Vector3 _feet;

    /// <summary>Where the player put him, in the world of the location with this camera, how far he is turned from the title's own way in degrees, and whether the title's rock came with him.</summary>
    (string Code, Vector3 At, float Turn, bool Rock)? _put;
    bool WandererHere => _camera.Place is not null && !_fightersOn.Checked && _wanderer?.Fighter is not null;
    (string Code, Vector3 At, float Turn, bool Rock)? Put => _camera.Place is { } here && _put is { } p && p.Code == here.Place.Code ? p : null;
    bool OnRock => WandererHere && (Put?.Rock ?? _camera.Place!.OnFloor is null);

    void PutWanderer(Vector3? to, float? turn = null, bool? rock = null)
    {
        if (_camera.Place is not { } here) return;
        _put = (here.Place.Code, here.ToWorld(to ?? _feet), turn ?? Put?.Turn ?? 0, rock ?? OnRock);
        _ledgeOf = null;
    }

    /// <summary>Drags him: with his rock he keeps his distance from the eye, else he goes along the floors and the ground.</summary>
    void CarryWanderer(Vector3 ray)
    {
        if (_camera.Place is not { } here) return;
        if (!OnRock) { if (SpotUnder(ray) is { } spot) PutWanderer(spot.At); return; }
        PutWanderer(Along(here, ray, Away(here)));
    }
    float Away(PlaceView here) => new Vector2(_feet.X - here.Eye.X, _feet.Z - here.Eye.Z).Length();
    static Vector3 Along(PlaceView here, Vector3 ray, float far) => here.Eye + ray * (far / MathF.Max(new Vector2(ray.X, ray.Z).Length(), 0.05f));

    /// <summary>The wheel over him on his rock: nearer to the eye or further back, his feet staying where they are in the picture.</summary>
    public bool WheelWanderer(Point p, int notches)
    {
        if (_camera.Place is not { } here || !OnRock || Under(p) is not { Any: true, What: null }) return false;
        Mark("moving the wanderer", "wheel");
        float far = Math.Clamp(Away(here) * MathF.Pow(1.08f, notches), 25, 400);
        PutWanderer(Along(here, Vector3.Normalize(_feet - here.Eye), far));
        Say($"The wanderer is {far / 10:0.0} m away");
        return true;
    }

    public bool WheelOn(PointF at, int notches) => WheelWanderer(new((int)(at.X * _port.Width), (int)(at.Y * _port.Height)), notches);

    void WandererMenu(Point p)
    {
        _menu?.Dispose();
        _menu = new ContextMenuStrip { Font = Skin.Normal, BackColor = Skin.Card, ForeColor = Skin.Text, ShowImageMargin = false, Renderer = new ToolStripProfessionalRenderer(new MenuColours()) { RoundedEdges = false } };
        void Add(string name, Action go) => _menu.Items.Add(new ToolStripMenuItem(name, null, (_, _) => go()) { ForeColor = Skin.Text });
        float turn = Put?.Turn ?? 0;
        void Put1(Action go) { Mark("moving the wanderer"); go(); }
        Add("Look at me", () => Put1(() => PutWanderer(null, 170)));
        Add("Turn left", () => Put1(() => PutWanderer(null, turn - 45)));
        Add("Turn right", () => Put1(() => PutWanderer(null, turn + 45)));
        Add("Turn around", () => Put1(() => PutWanderer(null, turn + 180)));
        if (OnRock) Add("Stand on the ground there", () => { if (InPicture(_feet) is { } q && SpotUnder(RayAt(q)) is { } spot) Put1(() => PutWanderer(spot.At, null, false)); });
        else Add("Stand on the title's rock", () => { if (_camera.Place is { } here) Put1(() => PutWanderer(here.OnLedge, null, true)); });
        Add("Back to the title's own spot", () => Put1(() => (_put, _ledgeOf) = (null, null)));
        _menu.Show(_port, p);
    }

    void WriteWanderer(SceneFile file)
    {
        if (file.Place is not { } place || _camera.Place is not { } here || Put is not { } put) return;
        place.Wanderer = [MathF.Round(put.At.X, 2), MathF.Round(put.At.Y, 2), MathF.Round(put.At.Z, 2)];
        var way = here.WayToWorld(Turned(here.WandererWay, put.Turn));
        place.WandererRock = put.Rock ? true : null;
        place.WandererYaw = MathF.Round(MathF.Atan2(way.X, way.Z), 4);
    }

    /// <summary>A scene that was opened has him where it says.</summary>
    void ReadWanderer(ScenePlace there)
    {
        (_put, _ledgeOf) = (null, null);
        if (_camera.Place is not { } here || there is not { Wanderer: [var x, var y, var z], WandererYaw: { } yaw }) return;
        var own = here.WayToWorld(here.WandererWay);
        _put = (here.Place.Code, new(x, y, z), MathF.IEEERemainder((yaw - MathF.Atan2(own.X, own.Z)) * 180 / MathF.PI, 360), there.WandererRock is true);
    }
    static Vector3 Turned(Vector3 way, float degrees) => Vector3.TransformNormal(way, Matrix4x4.CreateRotationY(degrees * MathF.PI / 180));

    /// <summary>He stands in every location as the title screen has him, so that a scene can be laid out round him. He is not part of it: the game brings its own.</summary>
    async Task BringWanderer(bool wait)
    {
        if (_wandererComes) return;
        _wandererComes = true;
        try
        {
            var look = wait ? Wanderer.Build(_data) : await Task.Run(() => Wanderer.Build(_data));
            if (IsDisposed) return;
            var stage = new Stage(_data);
            stage.SetArena(_stage.Arena);
            stage.SetFighter(look);
            _gl?.MakeCurrent();
            _view?.SetFighter(look, null);
            _wanderer = stage;
        }
        catch (Exception e) when (GameData.BadFile(e)) { Say("The wanderer did not come: " + e.Message); }
    }

    void PoseWanderer(float dt)
    {
        var here = _fightersOn.Checked || _wanderer?.Fighter is null ? null : _camera.Place;
        if (here != _ledgeOf || here is not null && _floorKnown != (Floors.Now(here.Place) is not null))
        {
            (_ledgeOf, _floorKnown) = (here, here is not null && Floors.Now(here.Place) is not null);
            _feet = here is null ? default : Put is { } put ? here.ToStage(put.At) : here.OnFloor ?? here.OnLedge;
            _ledge = here is null || !OnRock ? [] : Wanderer.Ledge(_data, here, _feet);
            if (_view is not null) _view.Props = [.. _props, .. _ledge];
        }
        if (here is null || _wanderer is not { Fighter: { } f } s) return;
        s.Position = _feet;
        s.Yaw = PZA.Sandbox.Show.Facing(s, Turned(here.WandererWay, Put?.Turn ?? 0));
        s.WeaponDrawn = false;
        List<ActiveLayer> layers = [.. f.Setup.Fixed.Select(x => new ActiveLayer(x.Item1, x.Item2, 1))];
        if (f.Plain("idle_stand_confident") is { } idle) layers.Insert(0, new ActiveLayer(idle, 0.5f, 1));
        s.Own = [.. layers];
        s.Update(dt);
    }

    // ---- Who can be seen where ----------------------------------------------------------------------------------------------------------

    static bool Free(Floors floors, PlaceView view, Vector3 feet) => floors.Free(view.ToWorld(view.Eye), view.ToWorld(feet + new Vector3(0, 13, 0)));

    /// <summary>Points of the picture where somebody could stand, dry and in full view, near enough to be made out.</summary>
    List<(PointF On, Vector3 At, bool Floor)> Spots(Floors floors)
    {
        var list = new List<(PointF, Vector3, bool)>();
        if (_camera.Place is not { } view) return list;
        for (float y = 0.5f; y < 0.95f; y += 0.04f)
            for (float x = 0.08f; x < 0.93f; x += 0.05f)
            {
                if (SpotUnder(view.Ray(x, y, view.PhotoAspect)) is not { } s || Vector3.Distance(s.At, view.Eye) is < 55 or > 2000) continue;
                if (!s.Floor && s.At.Y + view.Origin.Y < WorldWaterHeight + 1 || !Free(floors, view, s.At) || Behind(s.At)) continue;
                list.Add((new(x, y), s.At, s.Floor));
            }
        return list;
    }
    static float WorldWaterHeight => Meitou.Data.World.WorldWater.Height;

    /// <summary>Whoever came to stand behind a wall goes to the nearest place where it is seen.</summary>
    void OutOfHiding(Floors floors, Func<Extra, bool> not)
    {
        if (_camera.Place is not { } view) return;
        var middle = _show.Middle(Stages.Length);
        MoveCast(0);
        bool Seen(Extra x) => Free(floors, view, x.Stage.Position) && !Behind(x.Stage.Position) && InPicture(x.Stage.Position + new Vector3(0, 9, 0)) is { } on && _port.ClientRectangle.Contains(on);
        var free = Spots(floors);
        var taken = new List<Vector3>(_cast.Where(x => !not(x) && Seen(x)).Select(x => x.Stage.Position));
        taken.Add(_fightersOn.Checked ? middle : _wanderer is null ? _camera.Place!.OnFloor ?? _camera.Place.OnLedge : _feet);
        foreach (var x in _cast)
        {
            if (not(x) || Seen(x)) continue;
            var open = free.Where(s => taken.All(t => Vector3.Distance(t, s.At) > 13)).OrderBy(s => Vector3.Distance(s.At, x.Stage.Position)).Take(1).ToList();
            if (open.Count == 0) continue;
            var at = open[0];
            taken.Add(at.At);
            float[] k = [0, MathF.Round(at.At.X - middle.X, 2), MathF.Round(at.At.Z - middle.Z, 2)];
            x.What.Path = [at.Floor ? [.. k, MathF.Round(at.At.Y, 2)] : k];
            x.Restart();
        }
    }
}
