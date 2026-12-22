// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The lanes under the stage: clips are dragged in from the list, moved along, and thrown out again.

using System.Drawing.Drawing2D;

namespace PZA.Sandbox;

sealed class Tracks : Drawn
{
    /// <summary>What is being dragged out of a list.</summary>
    public static object? Carried;

    readonly Show _show;
    readonly Func<int> _lanes;
    /// <summary>A clip was dropped on a lane at a time.</summary>
    public Action<ClipRef, int, float>? Dropped;
    public Action<float>? Sought;
    public Action? Changed;

    Block? _held, _over;
    float _grab, _scale = 1;
    bool _seeking, _out;
    (int Lane, float Time)? _ghost;

    public Tracks(Show show, Func<int> lanes) : base(104)
    {
        (_show, _lanes, AllowDrop, AccessibleRole) = (show, lanes, true, AccessibleRole.Diagram);
    }

    int Left0 => S(34);
    int Ruler => S(18);
    int Row => (Height - Ruler - S(4)) / 2;
    float Span => Math.Max(8, _show.Length * 1.12f + 0.5f);
    float X(float t) => Left0 + t * _scale;
    float T(int x) => Math.Max(0, (x - Left0) / _scale);
    int Lane(int y) => y >= Ruler + Row ? 1 : 0;
    RectangleF Box(Block b, int lane) => new(X(b.Start) + 1, Ruler + lane * Row + S(2), Math.Max(S(6), b.Length * _scale - 2), Row - S(4));
    Block? At(Point p) => _show.Lanes[Lane(p.Y)].LastOrDefault(b => p.Y > Ruler && Box(b, Lane(p.Y)).Contains(p));
    RectangleF Cross(Block b, int lane) { var r = Box(b, lane); return new(r.Right - S(18), r.Y + S(3), S(14), S(14)); }

    /// <summary>To the edge of a neighbour, or the start, when it is close.</summary>
    float Snap(int lane, float t, float length, Block? self)
    {
        float near = S(8) / _scale, best = t;
        foreach (float edge in _show.Lanes.SelectMany(l => l).Where(b => b != self).SelectMany(b => new[] { b.Start, b.End }).Append(0))
            foreach (float at in new[] { edge, edge - length })
                if (at >= 0 && Math.Abs(at - t) < near) (near, best) = (Math.Abs(at - t), at);
        return Math.Max(0, best);
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        var p = PointToClient(new Point(e.X, e.Y));
        if (Carried is not ClipRef || Lane(p.Y) >= _lanes()) { (e.Effect, _ghost) = (DragDropEffects.None, null); return; }
        e.Effect = DragDropEffects.Copy;
        _ghost = (Lane(p.Y), Snap(Lane(p.Y), T(p.X), 1, null));
        Invalidate();
    }
    protected override void OnDragLeave(EventArgs e) { base.OnDragLeave(e); _ghost = null; Invalidate(); }
    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        if (Carried is ClipRef c && _ghost is { } g) Dropped?.Invoke(c, g.Lane, g.Time);
        _ghost = null;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var b = At(e.Location);
        if (b is not null && (e.Button == MouseButtons.Right || Cross(b, Lane(e.Y)).Contains(e.Location))) { _show.Remove(b); Changed?.Invoke(); Invalidate(); return; }
        if (e.Button != MouseButtons.Left) return;
        if (b is not null) (_held, _grab) = (b, T(e.X) - b.Start);
        else { _seeking = true; Sought?.Invoke(T(e.X)); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_seeking) { Sought?.Invoke(T(e.X)); Invalidate(); return; }
        if (_held is { } h)
        {
            _out = e.Y < -S(30) || e.Y > Height + S(30);
            int lane = Math.Min(Lane(e.Y), _lanes() - 1);
            _ghost = _out ? null : (lane, Snap(lane, Math.Max(0, T(e.X) - _grab), h.Length, h));
            Invalidate();
            return;
        }
        if (At(e.Location) is var o && o != _over) { _over = o; }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_held is { } h)
        {
            if (_out) _show.Remove(h);
            else if (_ghost is { } g && Math.Abs(g.Time - h.Start) + Math.Abs(g.Lane - (_show.Lanes[1].Contains(h) ? 1 : 0)) > 0.001f)
            {
                foreach (var l in _show.Lanes) l.Remove(h);
                (h.Start, h.Place) = (g.Time, null);
                _show.Put(g.Lane, h);
            }
            Changed?.Invoke();
        }
        (_held, _ghost, _seeking, _out) = (null, null, false, false);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { _over = null; base.OnMouseLeave(e); }

    protected override void Draw(Graphics g)
    {
        if (_held is null && Carried is null) _scale = (Width - Left0 - S(6)) / Span;
        Skin.Fill(g, ClientRectangle, S(8), Skin.Field);
        float step = new[] { 0.25f, 0.5f, 1, 2, 5, 10, 30, 60 }.First(x => x * _scale >= S(44) || x == 60);
        using var tick = new Pen(Skin.Edge);
        for (float t = 0; X(t) < Width - S(10); t += step)
        {
            g.DrawLine(tick, X(t), Ruler - S(4), X(t), Height - S(4));
            Skin.Write(g, t.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " s", Skin.Small, new Rectangle((int)X(t) + S(3), 0, S(44), Ruler), Skin.Dim);
        }
        for (int lane = 0; lane < 2; lane++)
        {
            bool there = lane < _lanes();
            Skin.Write(g, lane == 0 ? "A" : "B", Skin.Bold, new Rectangle(0, Ruler + lane * Row, Left0, Row), there ? Skin.Text : Skin.Edge, TextFormatFlags.HorizontalCenter);
            if (there && _show.Lanes[lane].Count == 0 && _ghost is null)
                Skin.Write(g, lane == 0 ? "Drag clips here from the list" : "and here for the second fighter", Skin.Small, new Rectangle(Left0 + S(10), Ruler + lane * Row, Width - Left0, Row), Skin.Dim);
            foreach (var b in _show.Lanes[lane])
            {
                var r = Box(b, lane);
                var c = b.Guards ? Color.FromArgb(70, 104, 140) : lane == 0 ? Color.FromArgb(166, 88, 34) : Color.FromArgb(52, 118, 104);
                if (b == _held) c = Color.FromArgb(110, c); else if (b == _over) c = ControlPaint.Light(c, 0.2f);
                Skin.Fill(g, r, S(6), c);
                Skin.Write(g, b.Clip.Label, Skin.Small, Rectangle.Round(new RectangleF(r.X + S(7), r.Y, Math.Max(0, r.Width - S(b == _over ? 26 : 10)), r.Height)), Color.White);
                if (b != _over || r.Width < S(24)) continue;
                var x = RectangleF.Inflate(Cross(b, lane), -S(4), -S(4));
                using var p = new Pen(Color.White, S(1.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(p, x.Left, x.Top, x.Right, x.Bottom); g.DrawLine(p, x.Left, x.Bottom, x.Right, x.Top);
            }
        }
        if (_ghost is { } o)
        {
            float w = Math.Max(S(20), (_held?.Length ?? 1) * _scale);
            using var path = Skin.Round(new RectangleF(X(o.Time), Ruler + o.Lane * Row + S(2), w, Row - S(4)), S(6));
            using var p = new Pen(Skin.Accent, S(2));
            using var f = new SolidBrush(Color.FromArgb(50, Skin.Accent));
            g.FillPath(f, path); g.DrawPath(p, path);
        }
        using var head = new Pen(Color.White, S(1.6f));
        float at = X(_show.Time);
        if (at < Width - S(4)) { g.DrawLine(head, at, S(8), at, Height - S(3)); Skin.Fill(g, new RectangleF(at - S(5), S(4), S(10), S(9)), S(3), Color.White); }
    }
}
