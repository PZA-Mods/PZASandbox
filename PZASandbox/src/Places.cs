// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The title screen's locations: Meitou's own list of views (GPLv3), the game's own ground under them, and a photograph of each behind the fighters.

using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meitou.Data.World;
using Meitou.Data.Textures;
using Meitou.Game.Rendering.Frame;

namespace PZA.Sandbox;

public sealed record TitlePlace(string Name, string Code, float? Hour = null, string? Weather = null, bool Indoors = false, IReadOnlyList<TitlePlace.Mob>? Mobs = null)
{
    /// <summary>Who is about there in PZA's Scene Scouter: a creature's name (or some, with | between), how many, the clip; and what they do as its
    /// table has it: Move "cross" (run through the picture), "wander" or "comego"; Kind "chat", "brawl" (Side a against b), "corpse" or "feeding".</summary>
    public sealed record Mob(string Creature, int Count, string? Clip = null, string? Move = null, string? Kind = null, string? Side = null, float? Speed = null, float? Radius = null, float? Pause = null, float? Far = null);

    static readonly Lazy<IReadOnlyList<TitlePlace>> s_all = new(() =>
    {
        using var s = typeof(TitlePlace).Assembly.GetManifestResourceStream("places.json") ?? throw new InvalidDataException("the list of locations is missing");
        return JsonSerializer.Deserialize<List<TitlePlace>>(s, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    });
    public static IReadOnlyList<TitlePlace> All => s_all.Value;
}

/// <summary>
/// One location seen as the title screen sees it. The stage keeps its own numbers: its middle is a spot on the ground of the view, its +X runs to the
/// right of the picture and its +Z towards the eye, so lanes, duels and ragdolls work there as anywhere.
/// </summary>
public sealed class PlaceView
{
    public required TitlePlace Place;
    public required Arena Ground;
    /// <summary>The stage's middle in the world, and how far the stage is turned there.</summary>
    public Vector3 Origin;
    public float Turn;
    /// <summary>In the stage's own numbers.</summary>
    public Vector3 Eye, Forward, Sun;
    public RgbaImage? Photo;
    /// <summary>Shown while there is no photograph: says so, large.</summary>
    public RgbaImage? Plate;
    /// <summary>How far the picture is enlarged around the scene; 1 is the whole view, as the title screen shows it.</summary>
    public float Zoom = 1;
    public const float Closest = 12;
    public bool Grid;
    PointF _screen;
    /// <summary>The scene's middle is on a building's floor.</summary>
    public bool Raised { get; private set; }

    /// <summary>The ray through a point of a 16:9 title screen, in the stage's numbers.</summary>
    public Vector3 TitleRay(Vector2 screen)
    {
        var right = Vector3.Normalize(Vector3.Cross(Forward, Vector3.UnitY));
        var up = Vector3.Cross(right, Forward);
        float h = MathF.Tan(KenshiCamera.FieldOfView / 2);
        return Vector3.Normalize(Forward + right * ((screen.X * 2 - 1) * h * 16 / 9) + up * ((1 - screen.Y * 2) * h));
    }

    /// <summary>The point of the picture the title screen's wanderer has his feet on (Scene Scouter's overlay shows the same).</summary>
    static readonly Vector2 s_feet = new(0.337f, 0.93f);

    /// <summary>Where the title puts him on its own rock: 4.4 m ahead.</summary>
    public Vector3 OnLedge { get { var ray = TitleRay(s_feet); return Eye + ray * (44 / MathF.Max(new Vector2(ray.X, ray.Z).Length(), 1e-3f)); } }

    /// <summary>The floor of a building under his feet, if there is one close by: then he needs no rock.</summary>
    public Vector3? OnFloor =>
        Floors.Now(Place) is { } floors && floors.Stand(ToWorld(Eye), WayToWorld(TitleRay(s_feet)), 160, _ => float.MinValue, false) is { Floor: true } on ? ToStage(on.At) : null;

    /// <summary>Which way he looks: his back to the eye, a little to the left.</summary>
    public Vector3 WandererWay
    {
        get
        {
            var (sin, cos) = MathF.SinCos(-10 * MathF.PI / 180);
            return Vector3.Normalize(Forward with { Y = 0 }) * cos + Vector3.Normalize(Vector3.Cross(Forward, Vector3.UnitY)) * sin;
        }
    }

    public Vector3 WayToWorld(Vector3 way) => Vector3.TransformNormal(way, Matrix4x4.CreateRotationY(Turn));
    public Vector3 ToWorld(Vector3 p) => Origin + WayToWorld(p);
    public Vector3 ToStage(Vector3 world) => Unturn(world - Origin, Turn);
    Matrix4x4 _view;

    public ScenePlace Write() => new()
    {
        Name = Place.Name, Camera = Place.Code, Hour = Place.Hour, Weather = Place.Weather, At = [MathF.Round(Origin.X, 2), MathF.Round(Origin.Z, 2)], Turn = MathF.Round(Turn, 5),
        Height = MathF.Round(Origin.Y, 2), Raised = Raised ? true : null,
        Wanderer = OnFloor is { } feet && ToWorld(feet) is var w ? [MathF.Round(w.X, 2), MathF.Round(w.Y, 2), MathF.Round(w.Z, 2)] : null,
        Screen = [MathF.Round(_screen.X, 4), MathF.Round(_screen.Y, 4)],
    };

    /// <summary>The same view with its scene elsewhere in the picture.</summary>
    public PlaceView At(GameData data, float x, float y, bool floors = true)
    {
        var next = Open(data, Place, null, x, y, floors ? Floors.Now(Place) : null);
        (next.Photo, next.Plate, next.Grid, next.Zoom) = (Photo, Plate, Grid, Zoom);
        return next;
    }

    public float PhotoAspect => Photo is { } p ? (float)p.Width / p.Height : 16f / 9;

    /// <summary>The half height of the picture at distance 1: a wider window than the photograph shows less of its top and bottom.</summary>
    float Half(float aspect) => MathF.Tan(KenshiCamera.FieldOfView / 2) * MathF.Min(1, PhotoAspect / aspect);

    Matrix4x4 Whole(float aspect) => _view * Matrix4x4.CreatePerspectiveFieldOfView(2 * MathF.Atan(Half(aspect)), aspect, 5, 20000) * Camera.ToGl;

    /// <summary>The middle of the enlarged part, -1..1 with y up: the people's, but never past the picture's edge.</summary>
    public Vector2 Middle(float aspect)
    {
        var at = Vector4.Transform(new Vector4(0, 9, 0, 1), Whole(aspect));
        float free = 1 - 1 / Zoom;
        return new(Math.Clamp(at.X / at.W, -free, free), Math.Clamp(at.Y / at.W, -free, free));
    }

    public Matrix4x4 ViewProjection(float aspect)
    {
        var c = Middle(aspect);
        return Whole(aspect) * new Matrix4x4(Zoom, 0, 0, 0, 0, Zoom, 0, 0, 0, 0, 1, 0, -c.X * Zoom, -c.Y * Zoom, 0, 1);
    }

    /// <summary>The zoom that makes a person a good third of the picture's height.</summary>
    public float Near(float aspect)
    {
        Vector4 foot = Vector4.Transform(new Vector4(0, 0, 0, 1), Whole(aspect)), head = Vector4.Transform(new Vector4(0, 18, 0, 1), Whole(aspect));
        return Math.Clamp(0.8f / MathF.Max(0.001f, head.Y / head.W - foot.Y / foot.W), 1, Closest);
    }

    public Vector3 Ray(float x, float y, float aspect)
    {
        var right = Vector3.Normalize(Vector3.Cross(Forward, Vector3.UnitY));
        var up = Vector3.Cross(right, Forward);
        float h = Half(aspect);
        var c = Zoom > 1 ? Middle(aspect) : default;
        return Vector3.Normalize(Forward + right * (((x * 2 - 1) / Zoom + c.X) * h * aspect) + up * (((1 - y * 2) / Zoom + c.Y) * h));
    }

    /// <summary><paramref name="x"/>, <paramref name="y"/>: where in the picture the stage's middle is, 0..1 from its top left.</summary>
    public static PlaceView Open(GameData data, TitlePlace place, string? photo, float x, float y, Floors? floors = null)
    {
        if (WorldCameraCode.Decode(place.Code) is not { } pose) throw new InvalidDataException(place.Name + ": its camera does not read");
        var camera = new WorldCamera { Target = pose.Target, Yaw = pose.Yaw, Pitch = pose.Pitch, Distance = pose.Distance };
        using var land = TerrainHeightmap.Open(data.Install);
        float Height(Vector3 p) => land.HeightAt(p.X, p.Z);

        var ahead = camera.Forward;
        var right = Vector3.Normalize(Vector3.Cross(ahead, Vector3.UnitY));
        float turn = MathF.Atan2(-right.Z, right.X);
        var view = new PlaceView { Place = place, Ground = null!, Turn = turn, Forward = Unturn(ahead, turn), Photo = photo is null ? null : Read(photo), _screen = new(x, y) };

        // The spot of the ground under that place in the picture.
        var ray = Vector3.TransformNormal(view.Ray(x, y, view.PhotoAspect), Matrix4x4.CreateRotationY(turn));
        var at = camera.Eye;
        float far = 20;
        while (far < 4000 && (at = camera.Eye + ray * far).Y > Height(at)) far += 2;
        if (floors?.Stand(camera.Eye, ray, MathF.Min(far, 4000), Height) is { } on) (at, view.Raised) = (on.At, on.Floor);
        else if (far >= 4000) throw new InvalidDataException(place.Name + " has no ground at that place in the picture");
        else at.Y = Height(at);
        view.Origin = at;
        view.Eye = Unturn(camera.Eye - at, turn);
        view._view = Matrix4x4.CreateTranslation(-view.Eye) * Matrix4x4.CreateLookAt(Vector3.Zero, view.Forward, Vector3.UnitY);

        // The title screen has its sun ahead, a little to the right of the view.
        var flat = Vector3.Normalize(view.Forward with { Y = 0 });
        view.Sun = Vector3.Normalize(Vector3.Transform(flat, Matrix4x4.CreateRotationY(-26 * MathF.PI / 180)) + new Vector3(0, 0.75f, 0));

        const int Side = 161;
        float Step = view.Raised ? 20 : 10;    // from a tower one sees far
        float Off(int k) => MathF.Sign(k) * Step * (MathF.Min(MathF.Abs(k), 40) + 1.06f * (MathF.Pow(1.06f, MathF.Max(0, MathF.Abs(k) - 40)) - 1) / 0.06f);    // wider steps farther out: in the wilds one sees 150 m
        var points = new Vector3[Side * Side];
        var corners = new List<int>();
        for (int j = 0; j < Side; j++)
            for (int i = 0; i < Side; i++)
            {
                var p = new Vector3(Off(i - Side / 2), 0, Off(j - Side / 2));
                points[j * Side + i] = p with { Y = Height(at + Vector3.TransformNormal(p, Matrix4x4.CreateRotationY(turn))) - at.Y };
                if (i == 0 || j == 0) continue;
                int d = j * Side + i, c = d - 1, b = d - Side, a = b - 1;
                corners.AddRange([a, c, b, b, c, d]);   // counter-clockwise from above
            }
        var all = points;
        if (view.Raised)
        {
            all = [.. points, .. floors!.Round(at, 150, 60, 8).Select(view.ToStage)];
            corners.AddRange(Enumerable.Range(points.Length, all.Length - points.Length));
        }
        view.Ground = new Arena { Name = place.Name, Note = place.Name + ", as the title screen shows it", MeshVerts = all, MeshTris = [.. corners] };
        return view;
    }

    /// <summary>Whether the stage's middle is under the game's water there.</summary>
    public bool Wet => Origin.Y < WorldWater.Height;

    /// <summary>The spot of the picture nearest to the wanted one with dry, fairly level ground around it at a distance where people can be made out; the wanted one when there is none.</summary>
    public static PointF Dry(GameData data, TitlePlace place, PointF wanted)
    {
        if (WorldCameraCode.Decode(place.Code) is not { } pose) return wanted;
        var camera = new WorldCamera { Target = pose.Target, Yaw = pose.Yaw, Pitch = pose.Pitch, Distance = pose.Distance };
        using var land = TerrainHeightmap.Open(data.Install);
        var ahead = camera.Forward;
        var right = Vector3.Normalize(Vector3.Cross(ahead, Vector3.UnitY));
        var up = Vector3.Cross(right, ahead);
        float half = MathF.Tan(KenshiCamera.FieldOfView / 2), best = float.MaxValue;
        var found = wanted;
        for (float y = 0.5f; y < 0.93f; y += 0.03f)
            for (float x = 0.1f; x < 0.91f; x += 0.04f)
            {
                float off = Vector2.Distance(new(x, y), new(wanted.X, wanted.Y));
                if (off >= best) continue;
                var ray = Vector3.Normalize(ahead + right * ((x * 2 - 1) * half * 16 / 9) + up * ((1 - y * 2) * half));
                var at = camera.Eye;
                float far = 20;
                while (far < 900 && (at = camera.Eye + ray * far).Y > land.HeightAt(at.X, at.Z)) far += 3;
                if (far is < 90 or >= 900) continue;
                float ground = land.HeightAt(at.X, at.Z);
                bool good = ground > WorldWater.Height + 1;
                for (int k = 0; good && k < 8; k++)
                {
                    var (s, c) = MathF.SinCos(k * MathF.Tau / 8);
                    float h = land.HeightAt(at.X + c * 45, at.Z + s * 45);
                    good = h > WorldWater.Height && MathF.Abs(h - ground) < 30;
                }
                off += MathF.Max(0, far - 250) / 400;   // people can be made out at 25 m
                if (good && off < best) (best, found) = (off, new(x, y));
            }
        if (best < float.MaxValue) return found;
        // Nothing near and level (a view over fog or the sea): then wherever the picture has ground at all, dry rather than wet.
        for (float y = 0.5f; y < 0.97f; y += 0.03f)
            for (float x = 0.06f; x < 0.95f; x += 0.04f)
            {
                var ray = Vector3.Normalize(ahead + right * ((x * 2 - 1) * half * 16 / 9) + up * ((1 - y * 2) * half));
                var at = camera.Eye;
                float far = 20;
                while (far < 3900 && (at = camera.Eye + ray * far).Y > land.HeightAt(at.X, at.Z)) far += 4;
                if (far >= 3900) continue;
                float off = Vector2.Distance(new(x, y), new(wanted.X, wanted.Y)) + far / 2000 + (land.HeightAt(at.X, at.Z) > WorldWater.Height + 1 ? 0 : 2);
                if (off < best) (best, found) = (off, new(x, y));
            }
        return found;
    }

    static Vector3 Unturn(Vector3 world, float turn) => Vector3.TransformNormal(world, Matrix4x4.CreateRotationY(-turn));

    static RgbaImage Read(string file)
    {
        using var from = new Bitmap(file);
        return Read(from);
    }

    /// <summary>A plain picture with a large line and a smaller one under it.</summary>
    public static RgbaImage Sign(string title, string line)
    {
        using var b = new Bitmap(1920, 1080);
        using (var g = Graphics.FromImage(b))
        using (var large = new Font("Segoe UI Semibold", 44)) using (var small = new Font("Segoe UI", 26))
        using (var middle = new StringFormat { Alignment = StringAlignment.Center })
        {
            g.Clear(Color.FromArgb(60, 64, 69));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.DrawString(title, large, Brushes.White, new RectangleF(260, 380, 1400, 110), middle);
            g.DrawString(line, small, Brushes.Gainsboro, new RectangleF(360, 500, 1200, 220), middle);
        }
        return Read(b);
    }

    static RgbaImage Read(Bitmap from)
    {
        using var map = new Bitmap(from.Width, from.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(map)) g.DrawImage(from, 0, 0, from.Width, from.Height);
        var bits = map.LockBits(new Rectangle(0, 0, map.Width, map.Height), ImageLockMode.ReadOnly, map.PixelFormat);
        var pixels = new byte[map.Width * map.Height * 4];
        Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length);
        map.UnlockBits(bits);
        for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        return new RgbaImage(map.Width, map.Height, pixels);
    }
}

/// <summary>The photographs behind the fighters: taken by the Meitou on this computer from its own game, kept here, never given away.</summary>
public static class PlacePhoto
{
    static readonly string s_folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PZA Sandbox scenes", "locations");

    public static string FileOf(TitlePlace p) => Path.Combine(s_folder, string.Concat(p.Name.Split(Path.GetInvalidFileNameChars())) + ".png");
    /// <summary>Its own picture, else one of the same view at another hour; null when there is none.</summary>
    public static string? Of(TitlePlace p) => File.Exists(FileOf(p)) ? FileOf(p) : TitlePlace.All.Where(q => q.Code == p.Code).Select(FileOf).FirstOrDefault(File.Exists);

    /// <summary>The newest client the Meitou launcher has fetched.</summary>
    public static string Client()
    {
        var folder = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meitou", "versions"));
        var newest = !folder.Exists ? null : folder.GetDirectories().Where(d => File.Exists(Path.Combine(d.FullName, "MeitouClient.exe")))
            .Select(d => (d, Version.TryParse(d.Name.Split('-')[0], out var v) ? v : new Version(0, 0))).OrderByDescending(x => x.Item2).ThenByDescending(x => x.d.Name.Contains('-') ? 0 : 1).Select(x => x.d).FirstOrDefault();
        return newest is null ? throw new FileNotFoundException("the Meitou launcher has no client here yet") : Path.Combine(newest.FullName, "MeitouClient.exe");
    }

    /// <summary>Meitou's own photo mode at the title's camera: no people, no windows, one picture after the world has streamed in.</summary>
    public static IReadOnlyList<string> Arguments(TitlePlace p, string to, string noMods)
    {
        var view = new WorldCamera();
        WorldCameraCode.Apply(WorldCameraCode.Decode(p.Code)!.Value, view);
        FormattableString look = $"photo on; photo set fov 45; photo cam {view.Eye.X:0.00} {view.Eye.Y:0.00} {view.Eye.Z:0.00} {view.Yaw * 180 / MathF.PI:0.0000} {view.Pitch * 180 / MathF.PI:0.0000}; photo panel off";
        var plain = System.Globalization.CultureInfo.InvariantCulture;
        return ["--headless", "--at", FormattableString.Invariant($"{view.Eye.X:0.0},{view.Eye.Z:0.0}"), "--time", (p.Hour ?? 13).ToString(plain), "--new-game", "--size", "1920x1080",
            "--exec", look.ToString(plain), "--screenshot-after", "14", "--screenshot-out", to, "--mods-cfg", noMods];
    }

    public static string Take(TitlePlace p)
    {
        if (System.Diagnostics.Process.GetProcessesByName("MeitouClient").Length + System.Diagnostics.Process.GetProcessesByName("kenshi_x64").Length > 0)
            throw new InvalidDataException("close Kenshi and Meitou first, both need the graphics card");
        var room = Directory.CreateTempSubdirectory("pza-sandbox-photo");
        try
        {
            string noMods = Path.Combine(room.FullName, "mods.cfg"), picture = Path.Combine(room.FullName, "photo.png");
            File.WriteAllText(noMods, "");
            var start = new System.Diagnostics.ProcessStartInfo(Client(), Arguments(p, picture, noMods)) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = room.FullName };
            start.Environment["MEITOU_DATA_DIR"] = Path.Combine(room.FullName, "settings");   // the player's own settings stay as they are
            using var run = System.Diagnostics.Process.Start(start)!;
            if (!run.WaitForExit(240_000)) { run.Kill(true); run.WaitForExit(5000); throw new InvalidDataException("Meitou took too long"); }
            if (!File.Exists(picture)) throw new InvalidDataException($"Meitou made no picture (exit {run.ExitCode})");
            Directory.CreateDirectory(s_folder);
            File.Move(picture, FileOf(p), true);
            return FileOf(p);
        }
        finally { try { room.Delete(true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
