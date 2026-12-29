// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The window's own look: every control is drawn here, in the quiet rounded style of Mac and Linux desktops.

using System.Drawing.Drawing2D;

namespace PZA.Sandbox;

static class Skin
{
    public static readonly Color Back = Color.FromArgb(24, 24, 27), Side = Color.FromArgb(33, 33, 37), Card = Color.FromArgb(44, 44, 49), Field = Color.FromArgb(28, 28, 31), Text = Color.FromArgb(242, 242, 245),
        Dim = Color.FromArgb(160, 160, 168), Accent = Color.FromArgb(224, 122, 47), Button = Color.FromArgb(64, 64, 71), Hover = Color.FromArgb(78, 78, 86), Edge = Color.FromArgb(58, 58, 64), Knob = Color.FromArgb(250, 250, 252);
    static readonly string s_family = new Font("Segoe UI Variable Text", 9).Name is "Segoe UI Variable Text" ? "Segoe UI Variable Text" : "Segoe UI";
    public static readonly Font Normal = new(s_family, 9.25f), Bold = new(s_family, 9.25f, FontStyle.Bold), Small = new(s_family, 8.25f), Title = new(s_family, 15f, FontStyle.Bold);

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        float d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90); p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Fill(Graphics g, RectangleF r, float radius, Color c)
    {
        if (r.Width < 1 || r.Height < 1) return;
        using var p = Round(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, p);
    }

    public static void Write(Graphics g, string text, Font font, Rectangle r, Color c, TextFormatFlags at = TextFormatFlags.Left) =>
        TextRenderer.DrawText(g, text, font, r, c, at | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
}

/// <summary>A control that draws itself. Sizes are given for a 100% screen; <see cref="S"/> makes them this screen's.</summary>
abstract class Drawn : Control
{
    protected bool Over, Down;

    protected Drawn(int height)
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        SetStyle(ControlStyles.Selectable, false);
        (Font, Height, TabStop) = (Skin.Normal, LogicalToDeviceUnits(height), false);
    }

    protected int S(float x) => (int)MathF.Round(x * DeviceDpi / 96f);
    protected abstract void Draw(Graphics g);

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        Draw(e.Graphics);
    }

    protected override void OnMouseEnter(EventArgs e) { Over = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Over = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { Down = false; Invalidate(); base.OnMouseUp(e); }
}

/// <summary>Controls one under another (or side by side), some sharing the room that is left. As a card it has a rounded ground of its own.</summary>
sealed class Stack : Panel
{
    readonly List<(Control Control, float Share)> _rows = [];
    readonly bool _card, _across;
    readonly int _gap;

    public Stack(int padding, int gap, bool card, bool across, params (Control Control, float Share)[] rows)
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        (_card, _across, _gap, Padding) = (card, across, LogicalToDeviceUnits(gap), new Padding(LogicalToDeviceUnits(padding)));
        if (card) BackColor = Skin.Card;
        _rows.AddRange(rows);
        Controls.AddRange([.. rows.Select(r => r.Control)]);
        Height = Wanted;
    }

    public static Stack Card(params (Control, float)[] rows) => new(12, 9, true, false, rows);
    public static Stack Row(params (Control, float)[] rows) => new(0, 6, false, true, rows);

    IEnumerable<(Control Control, float Share)> Shown => _rows.Where(r => !_hidden.Contains(r.Control));
    readonly HashSet<Control> _hidden = [];
    public void Show(Control c, bool on) { if (on) _hidden.Remove(c); else _hidden.Add(c); c.Visible = on; PerformLayout(); }

    /// <summary>The height without any shared room.</summary>
    int Wanted => Padding.Vertical + (_across ? _rows.Max(r => r.Control.Height) : _rows.Where(r => r.Share == 0).Sum(r => r.Control.Height) + _gap * (_rows.Count - 1));

    protected override void OnLayout(LayoutEventArgs e)
    {
        var rows = Shown.ToList();
        if (rows.Count == 0) return;
        var room = DisplayRectangle;
        float shares = rows.Sum(r => r.Share);
        int free = (_across ? room.Width : room.Height) - _gap * (rows.Count - 1) - rows.Where(r => r.Share == 0).Sum(r => _across ? r.Control.Width : r.Control.Height);
        int at = _across ? room.X : room.Y;
        foreach (var (c, share) in rows)
        {
            int size = share > 0 ? Math.Max(0, (int)(free * share / shares)) : _across ? c.Width : c.Height;
            if (_across) c.SetBounds(at, room.Y + (room.Height - c.Height) / 2, size, c.Height); else c.SetBounds(room.X, at, room.Width, size);
            at += size + _gap;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (!_card) { base.OnPaintBackground(e); return; }
        e.Graphics.Clear(Parent?.BackColor ?? Skin.Side);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        Skin.Fill(e.Graphics, ClientRectangle, LogicalToDeviceUnits(12), BackColor);
    }
}

sealed class Words : Drawn
{
    readonly Color _colour;
    readonly TextFormatFlags _at;
    public Words(string text, Color colour, Font? font = null, int height = 18, TextFormatFlags at = TextFormatFlags.Left) : base(height)
    {
        (_colour, _at, Text) = (colour, at, text);
        if (font is not null) Font = font;
    }
    public static Words Heading(string text) => new(text, Skin.Text, Skin.Bold);
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    protected override void Draw(Graphics g) => Skin.Write(g, Text, Font, ClientRectangle, _colour, _at);
}

enum Sign { None, Play, Pause, Step, Centre, Down, Plus, Minus, Help }

/// <summary>A rounded button, with a sign, a word or both.</summary>
sealed class Pill : Drawn
{
    readonly bool _strong;
    Sign _sign;
    readonly Action _click;

    public Pill(string text, Action click, bool strong = false, Sign sign = Sign.None) : base(30)
    {
        (_click, _strong, _sign, Text, AccessibleRole) = (click, strong, sign, text, AccessibleRole.PushButton);
        if (strong) Font = Skin.Bold;
        Fit();
    }

    void Fit() => Width = (Text.Length > 0 ? TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width + S(24) : S(30)) + (_sign != Sign.None && Text.Length > 0 ? S(18) : 0);
    public void Set(string text, Sign sign) { (Text, _sign) = (text, sign); Invalidate(); }
    public void Say(string text) { Text = text; Fit(); Invalidate(); }
    protected override void OnClick(EventArgs e) { base.OnClick(e); _click(); }

    protected override void Draw(Graphics g)
    {
        var ground = _strong ? Skin.Accent : Over ? Skin.Hover : Skin.Button;
        if (_strong && Over) ground = ControlPaint.Light(ground, 0.25f);
        if (Down) ground = ControlPaint.Dark(ground, 0.05f);
        Skin.Fill(g, ClientRectangle, S(8), ground);
        var ink = _strong ? Color.White : Skin.Text;
        if (_sign == Sign.None) { Skin.Write(g, Text, Font, ClientRectangle, ink, TextFormatFlags.HorizontalCenter); return; }
        int words = Text.Length == 0 ? 0 : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        int whole = words + (words > 0 ? S(20) : S(12)), x = (Width - whole) / 2;
        PaintSign(g, _sign, new RectangleF(x, (Height - S(12)) / 2f, S(12), S(12)), ink);
        if (words > 0) Skin.Write(g, Text, Font, new Rectangle(x + S(20), 0, Width - x - S(20), Height), ink);
    }

    public static void PaintSign(Graphics g, Sign sign, RectangleF r, Color ink)
    {
        using var b = new SolidBrush(ink);
        using var p = new Pen(ink, r.Width / 7.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        PointF At(float x, float y) => new(r.X + x * r.Width, r.Y + y * r.Height);
        switch (sign)
        {
            case Sign.Play: g.FillPolygon(b, [At(0.15f, 0), At(1, 0.5f), At(0.15f, 1)]); break;
            case Sign.Pause: g.FillRectangle(b, r.X + r.Width * 0.1f, r.Y, r.Width * 0.28f, r.Height); g.FillRectangle(b, r.X + r.Width * 0.62f, r.Y, r.Width * 0.28f, r.Height); break;
            case Sign.Step: g.FillPolygon(b, [At(0, 0), At(0.7f, 0.5f), At(0, 1)]); g.FillRectangle(b, r.X + r.Width * 0.76f, r.Y, r.Width * 0.2f, r.Height); break;
            case Sign.Centre:
                g.DrawEllipse(p, r.X + r.Width * 0.18f, r.Y + r.Height * 0.18f, r.Width * 0.64f, r.Height * 0.64f);
                foreach (var (x, y, u, v) in new[] { (0.5f, 0f, 0.5f, 0.3f), (0.5f, 0.7f, 0.5f, 1f), (0f, 0.5f, 0.3f, 0.5f), (0.7f, 0.5f, 1f, 0.5f) }) g.DrawLine(p, At(x, y), At(u, v));
                break;
            case Sign.Down: g.DrawLines(p, [At(0.15f, 0.35f), At(0.5f, 0.7f), At(0.85f, 0.35f)]); break;
            case Sign.Plus: g.DrawLine(p, At(0.5f, 0.05f), At(0.5f, 0.95f)); g.DrawLine(p, At(0.05f, 0.5f), At(0.95f, 0.5f)); break;
            case Sign.Minus: g.DrawLine(p, At(0.05f, 0.5f), At(0.95f, 0.5f)); break;
        }
    }
}

/// <summary>Choices side by side in one rounded track, one of them on.</summary>
sealed class Choices : Drawn
{
    readonly string[] _names;
    readonly Action<int> _picked;
    int _over = -1;
    public int Selected { get; private set; }

    public Choices(string[] names, int on, Action<int> picked) : base(30)
    {
        (_names, _picked, Selected, AccessibleRole) = (names, picked, on, AccessibleRole.PageTabList);
        Width = names.Sum(n => TextRenderer.MeasureText(n, Font).Width + S(14));
    }

    public void Select(int k) { Selected = k; Invalidate(); }
    int At(int x) => Math.Clamp(x * _names.Length / Math.Max(1, Width), 0, _names.Length - 1);
    protected override void OnMouseMove(MouseEventArgs e) { if (At(e.X) != _over) { _over = At(e.X); Invalidate(); } base.OnMouseMove(e); }
    protected override void OnMouseLeave(EventArgs e) { _over = -1; base.OnMouseLeave(e); }
    protected override void OnMouseClick(MouseEventArgs e) { base.OnMouseClick(e); if (e.Button == MouseButtons.Left && At(e.X) is var k && k != Selected) { Select(k); _picked(k); } }

    protected override void Draw(Graphics g)
    {
        Skin.Fill(g, ClientRectangle, S(8), Skin.Field);
        float w = (float)Width / _names.Length;
        for (int i = 0; i < _names.Length; i++)
        {
            var r = new RectangleF(i * w + S(2), S(2), w - S(4), Height - S(4));
            if (i == Selected) Skin.Fill(g, r, S(6), Skin.Hover);
            Skin.Write(g, _names[i], i == Selected ? Skin.Bold : Font, Rectangle.Round(r), i == Selected || i == _over ? Skin.Text : Skin.Dim, TextFormatFlags.HorizontalCenter);
        }
    }
}

/// <summary>A line of words with a switch at its end.</summary>
sealed class Switch : Drawn
{
    readonly Action<bool> _changed;
    bool _on;
    public Switch(string text, bool on, Action<bool> changed) : base(24)
    {
        (_changed, _on, Text, AccessibleRole) = (changed, on, text, AccessibleRole.CheckButton);
        Width = TextRenderer.MeasureText(text, Font).Width + S(46);
    }
    public bool Checked => _on;
    /// <summary>Changes how it stands without telling anybody.</summary>
    public void Set(bool on) { _on = on; Invalidate(); }
    protected override void OnClick(EventArgs e) { base.OnClick(e); _on = !_on; Invalidate(); _changed(_on); }

    protected override void Draw(Graphics g)
    {
        Skin.Write(g, Text, Font, new Rectangle(0, 0, Width - S(40), Height), Skin.Text);
        PaintSwitch(g, new RectangleF(Width - S(34), (Height - S(20)) / 2f, S(34), S(20)), _on, Over);
    }

    public static void PaintSwitch(Graphics g, RectangleF r, bool on, bool over)
    {
        Skin.Fill(g, r, r.Height / 2, on ? Skin.Accent : over ? Skin.Hover : Skin.Button);
        float d = r.Height * 0.8f, gap = (r.Height - d) / 2;
        Skin.Fill(g, new RectangleF(on ? r.Right - d - gap : r.X + gap, r.Y + gap, d, d), d / 2, Skin.Knob);
    }
}

/// <summary>A line to drag along: its name and value above it when it has them.</summary>
sealed class Slider : Drawn
{
    readonly float _min, _max, _step;
    readonly string _format;
    readonly Action<float> _changed;
    float _value;
    public bool Held => Down;

    public Slider(string name, float min, float max, float step, float value, string format, Action<float> changed, string? hint = null, ToolTip? tips = null) : base(name.Length > 0 ? 40 : 30)
    {
        (Text, _min, _max, _step, _format, _changed, _value, AccessibleRole) = (name, min, max, step, format, changed, value, AccessibleRole.Slider);
        if (hint is not null) tips?.SetToolTip(this, hint);
    }

    public float Value
    {
        get => _value;
        set { value = Math.Clamp(value, _min, _max); if (value != _value) { _value = value; Invalidate(); if (Text.Length > 0) _changed(value); } }
    }

    int End => S(8);
    void To(int x)
    {
        float t = Math.Clamp((x - End) / (float)Math.Max(1, Width - 2 * End), 0, 1), v = _min + MathF.Round(t * (_max - _min) / _step) * _step;
        Value = v;
        if (Text.Length == 0) _changed(Value);
    }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (Down) To(e.X); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (Down) To(e.X); }

    protected override void Draw(Graphics g)
    {
        float y = Height / 2f;
        if (Text.Length > 0)
        {
            var line = new Rectangle(0, 0, Width, S(20));
            Skin.Write(g, Text, Font, line, Skin.Text);
            Skin.Write(g, Value.ToString(_format, System.Globalization.CultureInfo.InvariantCulture), Font, line, Skin.Dim, TextFormatFlags.Right);
            y = Height - S(10);
        }
        float x = End + (Width - 2 * End) * (_value - _min) / (_max - _min), h = S(4), d = S(Over || Down ? 16 : 14);
        Skin.Fill(g, new RectangleF(End, y - h / 2, Width - 2 * End, h), h / 2, Skin.Button);
        Skin.Fill(g, new RectangleF(End, y - h / 2, x - End, h), h / 2, Skin.Accent);
        Skin.Fill(g, new RectangleF(x - d / 2, y - d / 2, d, d), d / 2, Skin.Knob);
    }
}

/// <summary>Lines of text with a thin scroll bar; each may have a switch.</summary>
sealed class Lines<T> : Drawn where T : class
{
    readonly Func<T, string> _label;
    IReadOnlyList<T> _items = [];
    int _top, _over = -1;
    int? _grab;
    public T? Current { get; private set; }
    /// <summary>With this every line has a switch, and a click turns it.</summary>
    public Func<T, bool>? IsOn;
    public Action<T>? Picked;
    /// <summary>These are chosen beside the current one.</summary>
    public Func<T, bool>? Also;
    public string Nothing = "Nothing found";
    /// <summary>Said in small letters at the end of each line.</summary>
    public Func<T, string>? Note;
    /// <summary>Lines can be dragged out; a click then counts when the button comes up.</summary>
    public bool DragsOut;
    (Point At, int Line)? _pull;

    public Lines(Func<T, string> label) : base(120) { (_label, AccessibleRole) = (label, AccessibleRole.List); SetStyle(ControlStyles.Selectable, true); }

    int Line => S(IsOn is null ? 26 : 32);
    int Most => Math.Max(0, _items.Count * Line + S(8) - Height);
    int At(int y) => (y + _top - S(4)) / Line is var k && y + _top >= S(4) && k < _items.Count ? k : -1;

    public void SetItems(IReadOnlyList<T> items, T? current)
    {
        bool same = ReferenceEquals(items, _items);
        (_items, Current, _over) = (items, current, -1);
        if (!same) ShowCurrent();
        Invalidate();
    }

    void ShowCurrent()
    {
        int k = -1;
        for (int i = 0; i < _items.Count && k < 0; i++) if (Equals(_items[i], Current)) k = i;
        if (k >= 0 && (k * Line < _top || (k + 1) * Line + S(8) > _top + Height)) _top = k * Line - Height / 3;
        else if (k < 0) _top = 0;
        _top = Math.Clamp(_top, 0, Most);
    }

    /// <summary>Scrolls a line into sight, and where its middle is (for the check).</summary>
    public bool Reveal(T item) { for (int i = 0; i < _items.Count; i++) if (Equals(_items[i], item)) { _top = Math.Clamp(i * Line - Height / 3, 0, Most); return true; } return false; }
    public int PlaceOf(T item) { for (int i = 0; i < _items.Count; i++) if (Equals(_items[i], item)) return S(4) + i * Line + Line / 2 - _top; return -1; }

    void Pick(int k)
    {
        if (k < 0 || k >= _items.Count) return;
        Current = _items[k];
        ShowCurrent();
        Invalidate();
        Picked?.Invoke(_items[k]);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); ShowCurrent(); }
    protected override void OnMouseWheel(MouseEventArgs e) { _top = Math.Clamp(_top - e.Delta * Line * 3 / 120, 0, Most); _over = At(e.Y); Invalidate(); if (e is HandledMouseEventArgs h) h.Handled = true; }
    protected override void OnMouseLeave(EventArgs e) { _over = -1; base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button != MouseButtons.Left) return;
        if (Most > 0 && e.X > Width - S(14)) { _grab = 1; Scroll(e.Y); } else if (DragsOut) _pull = (e.Location, At(e.Y)); else Pick(At(e.Y));
    }
    void Scroll(int y) { _top = Math.Clamp((int)((y - Thumb / 2f) / Math.Max(1, Height - Thumb) * Most), 0, Most); Invalidate(); }
    int Thumb => Math.Max(S(28), (int)((float)Height * Height / Math.Max(1, _items.Count * Line)));
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_grab is not null) { Scroll(e.Y); return; }
        if (_pull is { Line: >= 0 } p && Math.Abs(e.X - p.At.X) + Math.Abs(e.Y - p.At.Y) > S(7))
        {
            _pull = null;
            Tracks.Carried = _items[p.Line];
            try { DoDragDrop("clip", DragDropEffects.Copy); } finally { Tracks.Carried = null; Down = false; }
            return;
        }
        if (At(e.Y) is var k && k != _over) { _over = k; Invalidate(); }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        _grab = null;
        base.OnMouseUp(e);
        if (_pull is not { } p) return;
        _pull = null;
        Pick(p.Line);
    }
    protected override bool IsInputKey(Keys k) => k is Keys.Up or Keys.Down || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (IsOn is not null || e.KeyCode is not (Keys.Up or Keys.Down)) return;
        int now = -1;
        for (int i = 0; i < _items.Count && now < 0; i++) if (Equals(_items[i], Current)) now = i;
        Pick(Math.Clamp(now + (e.KeyCode == Keys.Up ? -1 : 1), 0, _items.Count - 1));
    }

    protected override void Draw(Graphics g)
    {
        Skin.Fill(g, ClientRectangle, S(8), Skin.Field);
        if (_items.Count == 0) { Skin.Write(g, Nothing, Skin.Small, Rectangle.Inflate(ClientRectangle, -S(8), 0), Skin.Dim, TextFormatFlags.HorizontalCenter); return; }
        g.SetClip(new Rectangle(0, S(3), Width, Height - S(6)));
        int right = Width - S(Most > 0 ? 12 : 4);
        for (int i = Math.Max(0, _top / Line); i < _items.Count && i * Line - _top < Height; i++)
        {
            var r = new Rectangle(S(4), S(4) + i * Line - _top, right - S(4), Line);
            bool on = IsOn is null && (Equals(_items[i], Current) || Also?.Invoke(_items[i]) is true);
            if (on || i == _over) Skin.Fill(g, Rectangle.Inflate(r, 0, -1), S(6), on ? Skin.Accent : Skin.Card);
            int end = IsOn is null ? 0 : S(40);
            // Clipped by hand: the text drawing does not know the clip.
            if (Note?.Invoke(_items[i]) is { Length: > 0 } note)
            {
                int wide = Math.Min(TextRenderer.MeasureText(note, Skin.Small, Size.Empty, TextFormatFlags.NoPadding).Width + S(2), r.Width * 2 / 5);
                Skin.Write(g, note, Skin.Small, new Rectangle(r.Right - S(6) - wide, r.Y, wide, r.Height), on ? Color.White : Skin.Dim, TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.Right);
                end = wide + S(6);
            }
            Skin.Write(g, _label(_items[i]), Font, new Rectangle(r.X + S(8), r.Y, r.Width - S(14) - end, r.Height), on ? Color.White : Skin.Text, TextFormatFlags.PreserveGraphicsClipping);
            if (IsOn is { } ask) Switch.PaintSwitch(g, new RectangleF(r.Right - S(38), r.Y + (Line - S(18)) / 2f, S(31), S(18)), ask(_items[i]), i == _over);
        }
        g.ResetClip();
        if (Most > 0) Skin.Fill(g, new RectangleF(Width - S(8), (float)_top / Most * (Height - Thumb - S(6)) + S(3), S(4), Thumb), S(2), Over ? Skin.Dim : Skin.Hover);
    }
}

/// <summary>The rounded field round a text box.</summary>
sealed class SearchBox : Drawn
{
    public readonly TextBox Box;
    public SearchBox(string hint, Action<string> changed) : base(32)
    {
        Box = new TextBox { BorderStyle = BorderStyle.None, PlaceholderText = hint, BackColor = Skin.Field, ForeColor = Skin.Text, Font = Skin.Normal, TabStop = false };
        Controls.Add(Box);
        Box.TextChanged += (_, _) => { Invalidate(); changed(Box.Text); };
        Box.GotFocus += (_, _) => Invalidate(); Box.LostFocus += (_, _) => Invalidate();
        Box.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { Box.Text = ""; e.SuppressKeyPress = true; } };
    }
    protected override void OnLayout(LayoutEventArgs e) => Box?.SetBounds(S(30), (Height - Box.Height) / 2, Width - S(56), Box.Height);
    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (PointToClient(Cursor.Position).X > Width - S(26)) Box.Text = "";
        Box.Focus();
    }
    protected override void Draw(Graphics g)
    {
        Skin.Fill(g, ClientRectangle, S(8), Box.Focused ? Skin.Accent : Skin.Edge);
        Skin.Fill(g, RectangleF.Inflate(ClientRectangle, -S(1), -S(1)), S(7), Skin.Field);
        using var p = new Pen(Skin.Dim, S(1.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        float y = Height / 2f;
        g.DrawEllipse(p, S(11), y - S(6), S(9), S(9));
        g.DrawLine(p, S(19), y + S(2), S(22), y + S(5));
        if (Box.TextLength == 0) return;
        float x = Width - S(16);
        g.DrawLine(p, x - S(3), y - S(3), x + S(3), y + S(3)); g.DrawLine(p, x - S(3), y + S(3), x + S(3), y - S(3));
    }
}

/// <summary>A list with a search field above it: every word typed must be in the text. With a source, it can show one mod's things alone.</summary>
sealed class SearchList<T> : Panel where T : class
{
    const string Everywhere = "everywhere";
    readonly SearchBox _search;
    readonly Lines<T> _list;
    readonly Chooser<string>? _from;
    /// <summary>The sources, shown in the list's own place: a list opened over an open gear list would close that one.</summary>
    readonly Lines<string>? _sources;
    IReadOnlyList<T> _all = [];
    readonly Func<T, string> _label;
    readonly Func<T, string>? _source;

    public event Action<T>? Picked;
    public T? Current { get; private set; }

    public SearchList(Func<T, string> label, string hint, Func<T, string>? source = null, bool dragsOut = false)
    {
        (_label, _source) = (label, source);
        _list = new Lines<T>(label) { Picked = t => { Current = t; Picked?.Invoke(t); }, Note = source, DragsOut = dragsOut };
        _search = new SearchBox(hint, _ => Fill());
        if (source is not null)
        {
            _from = new Chooser<string>("From", s => s, _ => { });
            _sources = new Lines<string>(s => s) { Visible = false, Picked = s => { _from.SetItems(_from.Items, s); ShowSources(false); } };
            _from.Instead = () => ShowSources(!_choosing);
        }
        Controls.Add(_search); Controls.Add(_list);
        if (_from is not null) { Controls.Add(_from); Controls.Add(_sources); }
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        if (_list is null || _search is null) return;
        int gap = LogicalToDeviceUnits(8), top = _search.Height + gap;
        _search.SetBounds(0, 0, Width, _search.Height);
        if (_from is not null) { _from.SetBounds(0, top, Width, _from.Height); top += _from.Height + gap; }
        _list.SetBounds(0, top, Width, Math.Max(0, Height - top));
        _sources?.SetBounds(0, top, Width, Math.Max(0, Height - top));
    }

    public void SetItems(IReadOnlyList<T> items, T? current)
    {
        bool same = ReferenceEquals(items, _all);
        (_all, Current) = (items, current);
        if (_from is not null && !same)
        {
            var from = items.Select(_source!).Where(s => s.Length > 0).Distinct().OrderBy(s => s == GameData.Vanilla ? 0 : 1).ThenBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            _from.SetItems([Everywhere, .. from], _from.Current is { } c && from.Contains(c) ? c : Everywhere);
        }
        Fill();
    }

    public void Search() => _search.Box.Focus();

    /// <summary>One source alone; null: the list of sources.</summary>
    public void ShowFrom(string? source)
    {
        if (source is null) { ShowSources(true); return; }
        _from!.SetItems(_from.Items, source);
        ShowSources(false);
    }

    bool _choosing;
    void ShowSources(bool on)
    {
        _choosing = on;
        _search.Box.Text = "";
        (_sources!.Visible, _list.Visible) = (on, !on);
        Fill();
        _search.Box.Focus();
    }

    void Fill()
    {
        var words = _search.Box.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (_choosing) { _sources!.SetItems([.. _from!.Items.Where(s => words.All(w => s.Contains(w, StringComparison.OrdinalIgnoreCase)))], _from.Current); return; }
        string? from = _from?.Current is { } f && f != Everywhere ? f : null;
        _list.SetItems(words.Length == 0 && from is null ? _all : [.. _all.Where(i => (from is null || _source!(i) == from) && words.All(w => _label(i).Contains(w, StringComparison.OrdinalIgnoreCase)))], Current);
    }
}

/// <summary>A button that shows what is chosen and opens the list of the others.</summary>
sealed class Chooser<T> : Drawn where T : class
{
    readonly Func<T, string> _label;
    readonly Action<T> _picked;
    readonly string _name;
    readonly int _wide;
    IReadOnlyList<T> _items = [];
    long _closed;
    readonly Func<T, string>? _source;
    public T? Current { get; private set; }

    public Chooser(string name, Func<T, string> label, Action<T> picked, int wide = 160, Func<T, string>? source = null) : base(32) => (_name, _label, _picked, _wide, _source, Width, AccessibleRole) = (name, label, picked, wide, source, LogicalToDeviceUnits(wide), AccessibleRole.ComboBox);
    /// <summary>Called for a click instead of opening a list.</summary>
    public Action? Instead;
    public IReadOnlyList<T> Items => _items;
    public void SetItems(IReadOnlyList<T> items, T? current) { (_items, Current) = (items, current); Invalidate(); }

    public void OpenList() => OnClick(EventArgs.Empty);

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (Instead is not null) { Instead(); return; }
        if (Environment.TickCount64 - _closed < 200) return;   // the click that closed it
        bool many = _items.Count > 14;
        var inside = new Panel { BackColor = Skin.Side, Padding = new Padding(S(8)) };
        var size = new Size(Math.Max(Width, S(many && _source is not null ? Math.Max(_wide, 340) : _wide)), many ? S(440) : _items.Count * S(26) + S(24));
        var menu = new ToolStripDropDown { AutoSize = false, Padding = Padding.Empty, Margin = Padding.Empty, BackColor = Skin.Side, DropShadowEnabled = true };
        void Take(T t) { menu.Close(); Current = t; Invalidate(); _picked(t); }
        SearchList<T>? search = null;
        Lines<T>? lines = null;
        if (many) { search = new SearchList<T>(_label, "Search", _source) { Dock = DockStyle.Fill }; search.Picked += Take; inside.Controls.Add(search); }
        else { lines = new Lines<T>(_label) { Dock = DockStyle.Fill, Picked = Take, Note = _source }; inside.Controls.Add(lines); }
        var host = new ToolStripControlHost(inside) { AutoSize = false, Margin = Padding.Empty, Padding = Padding.Empty };
        (menu.Size, host.Size, inside.Size) = (size, size, size);
        menu.Items.Add(host);
        search?.SetItems(_items, Current);
        lines?.SetItems(_items, Current);
        var later = SynchronizationContext.Current!;   // not through this control: it may be gone by then
        menu.Closed += (_, _) => { _closed = Environment.TickCount64; later.Post(_ => menu.Dispose(), null); };
        menu.HandleCreated += (_, _) => WindowLook.RoundCorners(menu.Handle);
        menu.Show(this, new Point(0, Height + S(4)));
        search?.Search();
        lines?.Focus();
    }

    protected override void Draw(Graphics g)
    {
        Skin.Fill(g, ClientRectangle, S(8), Over ? Skin.Hover : Skin.Button);
        int x = S(12);
        if (_name.Length > 0)
        {
            Skin.Write(g, _name, Font, new Rectangle(x, 0, Width - x, Height), Skin.Dim);
            x += TextRenderer.MeasureText(_name, Font, Size.Empty, TextFormatFlags.NoPadding).Width + S(6);
        }
        Skin.Write(g, Current is null ? "" : _label(Current), Font, new Rectangle(x, 0, Width - x - S(28), Height), Skin.Text);
        Pill.PaintSign(g, Sign.Down, new RectangleF(Width - S(23), (Height - S(11)) / 2f, S(11), S(11)), Skin.Dim);
    }
}

/// <summary>Pages in one place, chosen by the track above them.</summary>
sealed class Pages : Panel
{
    readonly Choices _tabs;
    readonly Control[] _pages;

    public Pages(params (string Name, Control Page)[] pages)
    {
        (Dock, BackColor, _pages) = (DockStyle.Fill, Skin.Side, [.. pages.Select(p => p.Page)]);
        _tabs = new Choices([.. pages.Select(p => p.Name)], 0, Open);
        Controls.Add(_tabs);
        Controls.AddRange(_pages);
        Open(0);
    }

    public void Open(int k)
    {
        _tabs.Select(k);
        for (int i = 0; i < _pages.Length; i++) _pages[i].Visible = i == k;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        if (_tabs is null || _pages is null) return;
        int edge = LogicalToDeviceUnits(12), top = edge + _tabs.Height + edge;
        _tabs.SetBounds(edge, edge, Math.Max(0, Width - 2 * edge), _tabs.Height);
        foreach (var p in _pages) p.SetBounds(edge, top, Math.Max(0, Width - 2 * edge), Math.Max(0, Height - top - edge));
    }
}

/// <summary>The bar at the top of the window: round buttons to close, hide and fill, the name, and room to drag the window by.</summary>
sealed class TitleBar : Drawn
{
    readonly Form _form;
    static readonly Color[] s_lights = [Color.FromArgb(255, 95, 87), Color.FromArgb(254, 188, 46), Color.FromArgb(40, 200, 64)];

    readonly Pill _update;
    /// <summary>The button at the right end, there only while there is something to say: null hides it.</summary>
    public void Offer(string? text) { if (text is not null) _update.Say(text); _update.Visible = text is not null; PlaceUpdate(); }
    void PlaceUpdate() => _update.Location = new Point(Width - _update.Width - S(10), (Height - _update.Height) / 2);
    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); if (_update is not null) PlaceUpdate(); }

    public TitleBar(Form form, Action update) : base(44)
    {
        (_form, Dock, BackColor) = (form, DockStyle.Fill, Skin.Side);
        Controls.Add(_update = new Pill("", update, strong: true) { Visible = false });
    }

    RectangleF Light(int k) => new(S(16 + 21 * k), (Height - S(13)) / 2f, S(13), S(13));
    int At(Point p) => Enumerable.Range(0, 3).FirstOrDefault(k => RectangleF.Inflate(Light(k), S(4), S(6)).Contains(p), -1);

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Cursor = e.Y < S(5) && _form.WindowState != FormWindowState.Maximized ? Cursors.SizeNS : Cursors.Default; Invalidate(); }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        switch (At(e.Location))
        {
            case 0: _form.Close(); break;
            case 1: _form.WindowState = FormWindowState.Minimized; break;
            case 2: _form.WindowState = _form.WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; break;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ReleaseCapture();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint SendMessageW(nint window, int message, nint w, nint l);

    /// <summary>A press on the bar goes on as one on a window's own title: Windows then moves, snaps or resizes it, and fills the screen on a double click.</summary>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || At(e.Location) >= 0) return;
        const int Press = 0xA1, Twice = 0xA3, Title = 2, TopEdge = 12;
        Down = false;
        ReleaseCapture();
        bool top = e.Y < S(5) && _form.WindowState != FormWindowState.Maximized;
        var at = PointToScreen(e.Location);
        SendMessageW(_form.Handle, e.Clicks == 2 ? Twice : Press, top ? TopEdge : Title, (at.Y << 16) | (at.X & 0xFFFF));
    }

    protected override void Draw(Graphics g)
    {
        bool near = Over && At(PointToClient(Cursor.Position)) >= 0;
        for (int k = 0; k < 3; k++)
        {
            var r = Light(k);
            using var b = new SolidBrush(Form.ActiveForm == _form || near || _form.ContainsFocus ? s_lights[k] : Skin.Hover);
            g.FillEllipse(b, r);
            if (!near) continue;
            using var p = new Pen(Color.FromArgb(150, 0, 0, 0), S(1.4f));
            float x = r.X + r.Width / 2, y = r.Y + r.Height / 2, d = r.Width * 0.22f;
            if (k == 0) { g.DrawLine(p, x - d, y - d, x + d, y + d); g.DrawLine(p, x - d, y + d, x + d, y - d); }
            else { g.DrawLine(p, x - d * 1.3f, y, x + d * 1.3f, y); if (k == 2) g.DrawLine(p, x, y - d * 1.3f, x, y + d * 1.3f); }
        }
        Skin.Write(g, _form.Text, Skin.Bold, ClientRectangle, Skin.Text, TextFormatFlags.HorizontalCenter);
    }
}

/// <summary>A window without Windows' own title bar that still moves, snaps, resizes and throws a shadow like one.</summary>
static class WindowLook
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint window, int what, ref int value, int size);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int what, uint dpi);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(nint w, nint after, int x, int y, int cx, int cy, uint flags);

    public static void RoundCorners(nint window) { int round = 2; _ = DwmSetWindowAttribute(window, 33, ref round, 4); }
    /// <summary>Tells Windows to ask for the frame's size again.</summary>
    public static void Refresh(nint window) => SetWindowPos(window, 0, 0, 0, 0, 0, 0x27);

    /// <summary>Handles the messages about the frame; false: not one of them.</summary>
    public static bool Message(Form form, ref Message m, int bar, Func<Message, Message> usual)
    {
        int edge = GetSystemMetricsForDpi(33, (uint)form.DeviceDpi) + GetSystemMetricsForDpi(92, (uint)form.DeviceDpi);
        if (m.Msg == 0x83 && m.WParam != 0)   // the size of the inside
        {
            int top = System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 4);
            m = usual(m);
            System.Runtime.InteropServices.Marshal.WriteInt32(m.LParam, 4, top + (form.WindowState == FormWindowState.Maximized || IsMaximized(form.Handle) ? edge : 0));
            m.Result = 0;
            return true;
        }
        if (m.Msg == 0x84)   // what is under the mouse
        {
            m = usual(m);
            if (m.Result != 1) return true;
            var p = form.PointToClient(new Point((short)(m.LParam & 0xFFFF), (short)(m.LParam >> 16)));
            if (p.Y < edge / 2 && form.WindowState != FormWindowState.Maximized) m.Result = 12;
            else if (p.Y < bar) m.Result = 2;
            return true;
        }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "IsZoomed")] static extern bool IsMaximized(nint window);
}
