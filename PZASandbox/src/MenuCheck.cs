// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// --menus <text>: clicks through the real window like a hand would: a gear list, From inside it, a source with that text, then every one of its things.

using System.Runtime.InteropServices;

namespace PZA.Sandbox;

public sealed partial class MainForm
{
    [DllImport("user32.dll")] static extern bool PostMessageW(nint window, uint message, nint w, nint l);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, EachWindow each, nint l);
    delegate bool EachWindow(nint window, nint l);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    static async Task Tap(Control c, int x, int y)
    {
        nint at = (y << 16) | x;
        PostMessageW(c.Handle, 0x201, 1, at);
        PostMessageW(c.Handle, 0x202, 0, at);
        await Task.Delay(120);
    }
    /// <summary>Opens a chooser: the press goes through the window's messages, where open lists watch for it; the click itself is called,
    /// for Windows gives none to a window another one covers.</summary>
    async Task Tap(Control c)
    {
        PostMessageW(c.Handle, 0x201, 1, (c.Height / 2 << 16) | c.Width / 3);
        PostMessageW(c.Handle, 0x1F, 0, 0);
        await Task.Delay(60);
        InvokeOnClick(c, EventArgs.Empty);
        await Task.Delay(120);
    }
    static List<ToolStripDropDown> OpenMenus()
    {
        var all = new List<ToolStripDropDown>();
        EnumThreadWindows(GetCurrentThreadId(), (h, _) => { if (Control.FromHandle(h) is ToolStripDropDown { Visible: true, Items.Count: > 0 } d && d.Items[0] is ToolStripControlHost) all.Add(d); return true; }, 0);
        return all;
    }
    static T Find<T>(Control c) where T : Control => c.Controls.OfType<Control>().Select(x => x as T ?? Find<T>(x)).FirstOrDefault(x => x is not null)!;

    /// <summary>The number of faults.</summary>
    public async Task<int> CheckMenus(string source)
    {
        int bad = 0;
        void That(bool ok, string what) { Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what); if (!ok) bad++; }
        _pages.Open(1);
        await Task.Delay(300);
        foreach (var (key, slot, pick) in _gear)
        {
            var from = _data.GearOf(slot).Where(c => c.Source.Contains(source, StringComparison.OrdinalIgnoreCase)).ToList();
            if (from.Count == 0) continue;
            foreach (var want in from)
            {
                await Task.Delay(220);
                await Tap(pick);
                if (OpenMenus() is not [var menu]) { That(false, $"{key}: the list did not open ({OpenMenus().Count})"); return bad; }
                if (Find<SearchList<Choice>>(menu) is { } list)
                {
                    await Tap(Find<Chooser<string>>(list));
                    var sources = Find<Lines<string>>(list);
                    sources.Reveal(want.Source);
                    await Tap(sources, 40, sources.PlaceOf(want.Source));
                    if (!menu.Visible || menu.IsDisposed) { That(false, $"{key}: the gear list closed under From"); return bad; }
                    var lines = Find<Lines<Choice>>(menu);
                    lines.Reveal(want);
                    await Tap(lines, 40, lines.PlaceOf(want));
                }
                else { var lines = Find<Lines<Choice>>(menu); lines.Reveal(want); await Tap(lines, 40, lines.PlaceOf(want)); }
                int turn = _building[_who];
                for (int i = 0; i < 100 && (_status.Text == "Dressing the fighter" || i < 2); i++) await Task.Delay(100);
                That(Who.Gear.GetValueOrDefault(key) == want.Record!.StringId && OpenMenus().Count == 0 && !_status.Text.StartsWith("Could not"), $"{key}: {want.Label} from {want.Source}: {_status.Text}");
                for (int i = 0; i < 20; i++) Advance(1f / 60, 1f / 60);
                Draw();
            }
            Who.Gear.Remove(key);
        }
        return bad;
    }
}
