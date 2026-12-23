// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// New versions: asks GitHub at the start, and on one click fetches the new one, checks it and puts it in the place of this one.
// Nothing about the player or the PC is sent; the request is the same as opening the releases page.

using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PZA.Sandbox;

/// <summary>A version on GitHub, newer than this one.</summary>
public sealed record NewVersion(Version Number, string Url, string Sha256, long Size);

public static class Updater
{
    const string Repo = "PZA-Mods/PZASandbox", Top = "PZASandbox/", Old = ".old";
    static readonly string s_home = AppContext.BaseDirectory;
    static string Fetched => Path.Combine(s_home, "update");
    public static Version Mine { get; } = Three(typeof(Updater).Assembly.GetName().Version!);
    static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    static HttpClient Client()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PZASandbox", Mine.ToString()));
        return c;
    }

    /// <summary>What a failed look or fetch can throw; none of it may stop the program.</summary>
    public static bool Failed(Exception e) => e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException or OperationCanceledException or KeyNotFoundException or InvalidOperationException or FormatException;

    /// <summary>The newest version there is, or null when this is it.</summary>
    public static async Task<NewVersion?> Look()
    {
        using var client = Client();
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        return Newest(await client.GetStringAsync($"https://api.github.com/repos/{Repo}/releases?per_page=10", soon.Token).ConfigureAwait(false), Mine);
    }

    public static NewVersion? Newest(string releases, Version mine)
    {
        using var json = JsonDocument.Parse(releases);
        NewVersion? best = null;
        foreach (var r in json.RootElement.EnumerateArray())
        {
            if (r.GetProperty("draft").GetBoolean() || Regex.Match(r.GetProperty("tag_name").GetString() ?? "", @"^v(\d{1,5}\.\d{1,5}\.\d{1,5})(-|$)") is not { Success: true } m) continue;
            var number = Version.Parse(m.Groups[1].Value);
            if (number <= (best?.Number ?? mine)) continue;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                string name = a.GetProperty("name").GetString() ?? "", url = a.GetProperty("browser_download_url").GetString() ?? "";
                if (!Regex.IsMatch(name, @"^PZASandbox-[\w.-]+\.zip$") || name.Contains("source") || !url.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.Ordinal)) continue;
                // Without GitHub's own checksum there is nothing to check the file against: then it is not offered.
                if (!a.TryGetProperty("digest", out var d) || d.GetString() is not { } sum || !sum.StartsWith("sha256:", StringComparison.Ordinal)) continue;
                best = new NewVersion(number, url, sum[7..], a.GetProperty("size").GetInt64());
                break;
            }
        }
        return best;
    }

    /// <summary>Downloads a version, checks it and unpacks it beside this one. Nothing of this one is touched yet.</summary>
    public static async Task Fetch(NewVersion v, Action<int>? percent = null)
    {
        if (v.Size is <= 0 or > 500_000_000) throw new InvalidDataException("the download has a strange size");
        if (Directory.Exists(Fetched)) Directory.Delete(Fetched, true);
        Directory.CreateDirectory(Fetched);
        using var client = Client();
        using var answer = (await client.GetAsync(v.Url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false)).EnsureSuccessStatusCode();
        using var zip = new MemoryStream((int)v.Size);
        using (var from = await answer.Content.ReadAsStreamAsync().ConfigureAwait(false))
        {
            var part = new byte[1 << 16];
            int n, said = -1;
            while ((n = await from.ReadAsync(part).ConfigureAwait(false)) > 0)
            {
                zip.Write(part, 0, n);
                if (zip.Length > v.Size) break;
                if ((int)(zip.Length * 100 / v.Size) is var p && p != said) percent?.Invoke(said = p);
            }
        }
        Unpack(zip, v.Sha256, Fetched);
    }

    /// <summary>Only the exact file GitHub lists, and only plain files of the one folder in it.</summary>
    public static void Unpack(MemoryStream zip, string sha256, string to)
    {
        zip.Position = 0;
        if (!Convert.ToHexString(SHA256.HashData(zip)).Equals(sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("the download is damaged");
        zip.Position = 0;
        using var files = new ZipArchive(zip);
        foreach (var f in files.Entries)
        {
            var name = f.FullName.Replace('\\', '/');
            if (name == Top) continue;
            if (!name.StartsWith(Top, StringComparison.Ordinal) || !Regex.IsMatch(name[Top.Length..], @"^[\w][\w. -]*$") || name.EndsWith(Old, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("the download holds something unexpected: " + name);
            f.ExtractToFile(Path.Combine(to, name[Top.Length..]), true);
        }
        if (!File.Exists(Path.Combine(to, "PZASandbox.exe")) || !File.Exists(Path.Combine(to, "PZASandbox.dll"))) throw new InvalidDataException("the download is not complete");
    }

    /// <summary>Puts the fetched version in this one's place. Windows lets a running program's files be renamed, not overwritten: the old ones
    /// step aside and are cleared at the next start. When a file refuses, everything goes back as it was.</summary>
    public static void Swap() => Swap(Fetched, s_home);
    public static void Swap(string from, string home)
    {
        var done = new List<(string At, bool Had)>();
        void Aside(string at)
        {
            bool had = File.Exists(at);
            if (had) File.Move(at, Free(at));
            done.Add((at, had));
        }
        var aside = new Dictionary<string, string>();
        string Free(string at)
        {
            string to = at + Old;
            for (int i = 2; File.Exists(to); i++) to = $"{at}.{i}{Old}";   // another window of the old version may still run from the first
            return aside[at] = to;
        }
        try
        {
            foreach (var f in Directory.GetFiles(from))
            {
                var at = Path.Combine(home, Path.GetFileName(f));
                Aside(at);
                File.Move(f, at);
            }
            // Left from the version before: its source, and a list of its parts that would be wrong for the new one.
            foreach (var f in Directory.GetFiles(home, "PZASandbox-*-source.zip").Append(Path.Combine(home, "PZASandbox.deps.json")))
                if (File.Exists(f) && !done.Any(d => d.At == f)) Aside(f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            foreach (var (at, had) in Enumerable.Reverse(done))
            {
                File.Delete(at);
                if (had) File.Move(aside[at], at);
            }
            foreach (var (at, to) in aside) if (!File.Exists(at) && File.Exists(to)) File.Move(to, at);
            throw;
        }
        Directory.Delete(from, true);
    }

    public static void Restart() => Process.Start(new ProcessStartInfo(Path.Combine(s_home, "PZASandbox.exe")) { WorkingDirectory = s_home, UseShellExecute = false })?.Dispose();

    /// <summary>Clears what an update left behind.</summary>
    public static void Tidy()
    {
        try { foreach (var f in Directory.GetFiles(s_home, "*" + Old)) try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }   // still in use: next time
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>--update: the same without a window.</summary>
    public static int Now()
    {
        try
        {
            if (Look().GetAwaiter().GetResult() is not { } v) { Console.WriteLine($"PZA Sandbox {Mine} is the newest"); return 0; }
            Console.WriteLine($"{Mine} -> {v.Number}");
            Fetch(v).GetAwaiter().GetResult();
            Swap();
            Console.WriteLine($"updated to {v.Number}");
            return 0;
        }
        catch (Exception e) when (Failed(e)) { Console.WriteLine("The update did not work: " + e.Message); return 1; }
    }
}

static partial class Check
{
    /// <summary>--updater: the updater on made-up releases and folders, without the net.</summary>
    public static int Updates()
    {
        s_bad = 0;
        const string Site = "https://github.com/PZA-Mods/PZASandbox/releases/download/x/";
        static string R(string tag, string url, string digest = "\"sha256:ab\"", string draft = "false", string name = "PZASandbox-9-test.zip") => $$"""{"draft":{{draft}},"tag_name":"{{tag}}","assets":[{"name":"{{name}}","browser_download_url":"{{url}}","digest":{{digest}},"size":5}]}""";
        static string? Of(params string[] r) => Updater.Newest("[" + string.Join(",", r) + "]", new Version(0, 5, 0))?.Number.ToString();
        That(Of(R("v0.4.2-test", Site)) is null && Of(R("v0.5.0", Site)) is null, "the same or an older version is not offered");
        That(Of(R("v0.5.1-test", Site), R("v0.10.0-test", Site), R("v0.9.0", Site)) == "0.10.0", "the newest is found, 0.10 after 0.9");
        That(Of(R("v0.6.0", Site, draft: "true"), R("v0.6.0", "https://example.com/a.zip"), R("v0.6.0", Site, "null"), R("latest", Site), R("v0.6.0", Site, name: "PZASandbox-9-source.zip")) is null, "drafts, other sites, no checksum, odd names: not offered");

        var root = Directory.CreateTempSubdirectory("pzasandbox-check").FullName;
        try
        {
            static (MemoryStream Zip, string Sum) Zip(params (string Name, string Text)[] files)
            {
                var m = new MemoryStream();
                using (var z = new ZipArchive(m, ZipArchiveMode.Create, true)) foreach (var (n, t) in files) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(t); }
                return (m, Convert.ToHexString(SHA256.HashData(m.ToArray())));
            }
            string Home(string n) => Directory.CreateDirectory(Path.Combine(root, n)).FullName;
            bool Refuses(Action a) { try { a(); return false; } catch (InvalidDataException) { return true; } }
            (string, string)[] good = [("PZASandbox/PZASandbox.exe", "new"), ("PZASandbox/PZASandbox.dll", "new"), ("PZASandbox/PZASandbox-2-source.zip", "new")];
            var ok = Zip(good);
            That(Refuses(() => Updater.Unpack(new MemoryStream(ok.Zip.ToArray()), new string('0', 64), Home("a"))), "a damaged download is refused");
            foreach (var bad in new[] { "PZASandbox/../evil.dll", "../evil.dll", "PZASandbox/sub/x.dll", "C:/evil.dll" })
                That(Refuses(() => { var z = Zip([.. good, (bad, "x")]); Updater.Unpack(z.Zip, z.Sum, Home("b")); }) && Directory.GetFiles(root, "evil*", SearchOption.AllDirectories).Length == 0, "refused: " + bad);

            string home = Home("home"), from = Home("home/update");
            foreach (var n in new[] { "PZASandbox.exe", "PZASandbox.dll", "PZASandbox-1-source.zip", "PZASandbox.deps.json", "mine.txt" }) File.WriteAllText(Path.Combine(home, n), "old");
            Dictionary<string, string> Now() => Directory.GetFiles(home).ToDictionary(f => Path.GetFileName(f)!, f => { using var s = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); return s.ReadToEnd(); });
            var before = Now();
            Updater.Unpack(new MemoryStream(ok.Zip.ToArray()), ok.Sum, from);
            using (File.Open(Path.Combine(home, "PZASandbox.exe"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))   // held: cannot be renamed
            {
                bool threw = false;
                try { Updater.Swap(from, home); } catch (IOException) { threw = true; }
                var after = Now();
                That(threw && after.Count == before.Count && after.All(x => before[x.Key] == x.Value), "a file in the way: everything is back as it was");
            }
            Directory.Delete(from, true); Directory.CreateDirectory(from);
            Updater.Unpack(new MemoryStream(ok.Zip.ToArray()), ok.Sum, from);
            Updater.Swap(from, home);
            var now = Now();
            That(now["PZASandbox.exe"] == "new" && now["PZASandbox.dll"] == "new" && now["mine.txt"] == "old" && now["PZASandbox.exe.old"] == "old" && !now.ContainsKey("PZASandbox.deps.json") && !now.ContainsKey("PZASandbox-1-source.zip") && !Directory.Exists(from), "the new version is in place, other files stay");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine(s_bad == 0 ? "PASS" : $"{s_bad} FAILED");
        return s_bad == 0 ? 0 : 1;
    }
}
