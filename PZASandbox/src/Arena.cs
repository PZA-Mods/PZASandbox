// PZA Sandbox. Author: PZA. Licence: GPLv3 or later. (The scenes come from Active Ragdoll's own Jolt retest.)
// The grounds a fighter stands on (Kenshi units, 10 = 1 m, Y up): flat, slopes, stairs, a ledge, a thin roof
// (a zero-thickness mesh, as building floors are), a thin wall, and a patch of the game's own terrain read from fullmap.tif.

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.Sandbox;

public readonly record struct ArenaBox(Vector3 Centre, Vector3 Size, Quaternion Rot);

public sealed class Arena
{
    public required string Name;
    public List<ArenaBox> Boxes = [];
    public Vector3[]? MeshVerts;
    public int[]? MeshTris;           // A, B, C counter-clockwise seen from above (normal up)
    public Vector3 Spawn;             // where rig 0 stands (root), on the ground
    public float FailY = -1e9f;       // a body centre below this = fell through
    public string Note = "";
    public List<(float z, float y)> Profile = [];   // ground line along Z at x = Spawn.X, for the filmstrip

    public void BuildBepu(ActiveRagdollWorld world)
    {
        var sim = world.Simulation;
        foreach (var b in Boxes)
            sim.Statics.Add(new StaticDescription(b.Centre, b.Rot, sim.Shapes.Add(new BepuPhysics.Collidables.Box(b.Size.X, b.Size.Y, b.Size.Z))));
        if (MeshVerts is { } v && MeshTris is { } t)
        {
            var pool = sim.BufferPool;
            pool.Take<Triangle>(t.Length / 3, out var tris);
            for (int i = 0; i < t.Length / 3; i++)
                // Bepu culls the back face, and its front face is the clockwise one.
                tris[i] = BepuFrontUp ? new Triangle(v[t[3 * i]], v[t[3 * i + 1]], v[t[3 * i + 2]]) : new Triangle(v[t[3 * i]], v[t[3 * i + 2]], v[t[3 * i + 1]]);
            var mesh = new Mesh(tris, Vector3.One, pool);
            sim.Statics.Add(new StaticDescription(Vector3.Zero, Quaternion.Identity, sim.Shapes.Add(mesh)));
        }
    }

    public static bool BepuFrontUp = false;

    public float GroundAt(ActiveRagdollWorld w, float x, float z, float fromY) =>
        w.TryGroundHeight(x, z, fromY, 4000f, out float g) ? g : float.NaN;

    // ---- the scenes ----------------------------------------------------------------------------------------------------------------

    public static Arena Flat() => new() { Name = "flat", Boxes = [new(new(0, -5, 0), new(4000, 10, 4000), Quaternion.Identity)], Profile = [(-60, 0), (120, 0)] };

    /// <summary>A plane through the origin falling away toward +Z (the push direction) at <paramref name="deg"/> degrees.</summary>
    public static Arena Slope(float deg)
    {
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitX, deg * MathF.PI / 180f);   // +Z end goes down
        var n = Vector3.Transform(Vector3.UnitY, q);
        float t = MathF.Tan(deg * MathF.PI / 180f);
        return new Arena
        {
            Name = $"slope{deg:F0}", Boxes = [new(-n * 5f, new(4000, 10, 4000), q)],
            Profile = [(-60, 60 * t), (120, -120 * t)], Note = $"{deg:F0} degrees, pushed downhill",
        };
    }

    /// <summary>Stairs going down in +Z from a landing at y = 0: rise 2.0 u (20 cm), tread 3.0 u (30 cm), 14 steps, then a floor.</summary>
    public static Arena Stairs()
    {
        var s = new Arena { Name = "stairs", Note = "landing then 14 steps down (rise 20 cm, tread 30 cm), pushed down them" };
        s.Boxes.Add(new(new(0, -20, -30), new(60, 40, 64), Quaternion.Identity));   // landing: z -62..2, top 0
        var prof = new List<(float, float)> { (-60, 0), (2, 0) };
        for (int k = 0; k < 14; k++)
        {
            float z0 = 2 + 3 * k, top = -2f * (k + 1);
            s.Boxes.Add(new(new(0, (top - 40f) * 0.5f, z0 + 1.5f), new(60, 40 + top, 3), Quaternion.Identity));
            prof.Add((z0, top)); prof.Add((z0 + 3, top));
        }
        s.Boxes.Add(new(new(0, -33, 200), new(400, 10, 304), Quaternion.Identity));   // floor at -28, z 48..352
        prof.Add((44, -28)); prof.Add((120, -28));
        s.Profile = prof;
        return s;
    }

    /// <summary>Standing 4 u from a 4 m drop (a wall top, a cliff edge in town).</summary>
    public static Arena Ledge()
    {
        var s = new Arena { Name = "ledge", Note = "4 m drop 0.4 m in front, pushed off" };
        s.Boxes.Add(new(new(0, -20, -60), new(80, 40, 128), Quaternion.Identity));   // z -124..4, top 0
        s.Boxes.Add(new(new(0, -45, 100), new(400, 10, 400), Quaternion.Identity));  // lower ground top -40
        s.Profile = [(-60, 0), (4, 0), (4, -40), (120, -40)];
        return s;
    }

    /// <summary>A zero-thickness square mesh (a building floor / roof) at y = 0, nothing below it but a catch floor 200 m down.</summary>
    public static Arena Roof()
    {
        var s = new Arena { Name = "roof", Note = "zero-thickness mesh floor (one quad), 12 x 12 m", FailY = -30f };
        s.MeshVerts = [new(-60, 0, -60), new(60, 0, -60), new(60, 0, 60), new(-60, 0, 60)];
        s.MeshTris = [0, 2, 1, 0, 3, 2];   // ccw seen from above (normal +Y)
        s.Boxes.Add(new(new(0, -2005, 0), new(4000, 10, 4000), Quaternion.Identity));
        s.Profile = [(-60, 0), (60, 0)];
        return s;
    }

    /// <summary>Flat ground plus a thin wall (a zero-thickness mesh quad facing the rig) 6 u in front: limbs thrown into it must not pass.</summary>
    public static Arena Wall()
    {
        var s = Flat(); s.Name = "wall"; s.Note = "zero-thickness wall 0.6 m in front, blast into it";
        s.MeshVerts = [new(-40, -1, 6), new(40, -1, 6), new(40, 40, 6), new(-40, 40, 6)];
        s.MeshTris = [0, 2, 1, 0, 3, 2];   // normal -Z, facing the rig (ccw seen from -Z); 2026-12-20 first run had it facing away
        s.Profile = [(-60, 0), (6, 0), (6, 40), (6, 0), (120, 0)];
        s.FailY = -1e9f;
        return s;
    }

    /// <summary>A 48 x 48-sample patch (86 m square, the game's 18-unit = 1.8 m grid) of the game's own terrain from fullmap.tif.</summary>
    public static Arena Terrain(string tif, out string where)
    {
        var hm = new Heightmap(tif);
        var (cx, cz, info) = hm.FindRoughPatch(48);
        where = info;
        const int N = 48;
        var verts = new Vector3[N * N];
        float baseH = hm.Height(cx + N / 2, cz + N / 2);
        for (int j = 0; j < N; j++)
            for (int i = 0; i < N; i++)
                verts[j * N + i] = new Vector3((i - N / 2) * 18f, hm.Height(cx + i, cz + j) - baseH, (j - N / 2) * 18f);
        var tris = new List<int>();
        for (int j = 0; j < N - 1; j++)
            for (int i = 0; i < N - 1; i++)
            {
                int a = j * N + i, b = a + 1, c = a + N, d = c + 1;
                // +X columns, +Z rows: (a, c, b) is ccw seen from above
                tris.AddRange([a, c, b, b, c, d]);
            }
        var s = new Arena { Name = "terrain", MeshVerts = verts, MeshTris = [.. tris], Note = info, FailY = -1e9f };
        for (int j = 0; j < N; j++) s.Profile.Add(((j - N / 2) * 18f, verts[j * N + N / 2].Y));
        return s;
    }
}

/// <summary>fullmap.tif: 16385 x 16385 uint16, uncompressed, little-endian; sample (i, j) at world (18 i - 147456, 18 j - 147456),
/// height = raw * 9800 / 65535 units (MeitouClient docs/formats/terrain.md). Reads only the rows it needs.</summary>
public sealed class Heightmap
{
    readonly FileStream _f;
    readonly long[] _stripOff; readonly int _rowsPerStrip; public readonly int W, H;
    public Heightmap(string path)
    {
        _f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        var br = new BinaryReader(_f);
        if (br.ReadUInt16() != 0x4949 || br.ReadUInt16() != 42) throw new InvalidDataException("not a little-endian TIFF");
        _f.Position = br.ReadUInt32();
        int n = br.ReadUInt16();
        long stripsAt = 0; int stripCount = 0, stripType = 4; int bits = 0, comp = 1;
        for (int k = 0; k < n; k++)
        {
            int tag = br.ReadUInt16(), type = br.ReadUInt16(); int count = (int)br.ReadUInt32(); long valPos = _f.Position; uint val = type == 3 && count == 1 ? br.ReadUInt16() : br.ReadUInt32();
            _f.Position = valPos + 4;
            switch (tag)
            {
                case 256: W = (int)val; break;
                case 257: H = (int)val; break;
                case 258: bits = (int)val; break;
                case 259: comp = (int)val; break;
                case 273: stripsAt = count == 1 ? -val : val; stripCount = count; stripType = type; break;
                case 278: _rowsPerStrip = (int)val; break;
            }
        }
        if (bits != 16 || comp != 1) throw new InvalidDataException($"expected 16-bit uncompressed, got {bits} bits, compression {comp}");
        if (_rowsPerStrip == 0) _rowsPerStrip = H;
        _stripOff = new long[stripCount];
        if (stripsAt < 0) _stripOff[0] = -stripsAt;
        else
        {
            _f.Position = stripsAt;
            for (int k = 0; k < stripCount; k++) _stripOff[k] = stripType == 3 ? br.ReadUInt16() : br.ReadUInt32();
        }
    }

    readonly Dictionary<int, ushort[]> _rows = [];
    ushort[] Row(int j)
    {
        if (_rows.TryGetValue(j, out var r)) return r;
        long off = _stripOff[j / _rowsPerStrip] + (long)(j % _rowsPerStrip) * W * 2;
        _f.Position = off;
        var bytes = new byte[W * 2]; _f.ReadExactly(bytes);
        r = new ushort[W]; Buffer.BlockCopy(bytes, 0, r, 0, bytes.Length);
        if (_rows.Count > 4096) _rows.Clear();
        _rows[j] = r; return r;
    }

    public float Height(int i, int j) => Row(Math.Clamp(j, 0, H - 1))[Math.Clamp(i, 0, W - 1)] * 9800f / 65535f;

    /// <summary>Scans the map on a coarse grid for an N x N patch with real relief: mean slope 15-30 degrees, the steepest 55 degrees or
    /// less (no cliffs or needles), outside the Crater's spikes; picks the roughest (largest mean change of slope).</summary>
    public (int i, int j, string info) FindRoughPatch(int n)
    {
        (int, int, string) best = (W / 2, H / 2, "fallback: map centre"); float bestRough = -1f;
        for (int j = 1024; j < H - 1024; j += 384)
            for (int i = 1024; i < W - 1024; i += 384)
            {
                float wx = 18f * i - 147456f, wz = 18f * j - 147456f;
                if (wx > 94000 && wx < 114000 && wz > 115000 && wz < 132000) continue;   // the Crater's needles
                double slopeSum = 0, roughSum = 0; float maxSlope = 0f; int cnt = 0; bool water = false;
                for (int b = 0; b < n - 1 && !water; b += 1)
                    for (int a = 0; a < n - 1; a += 1)
                    {
                        float h = Height(i + a, j + b), hx = Height(i + a + 1, j + b), hz = Height(i + a, j + b + 1);
                        if (h < 600f) { water = true; break; }   // low shore / sea floor
                        float g = MathF.Sqrt((hx - h) * (hx - h) + (hz - h) * (hz - h)) / 18f;
                        float deg = MathF.Atan(g) * 57.2958f;
                        slopeSum += deg; maxSlope = MathF.Max(maxSlope, deg); cnt++;
                        if (a > 0 && b > 0) roughSum += MathF.Abs((hx - h) - (h - Height(i + a - 1, j + b))) + MathF.Abs((hz - h) - (h - Height(i + a, j + b - 1)));
                    }
                if (water || cnt == 0) continue;
                float mean = (float)(slopeSum / cnt), rough = (float)(roughSum / cnt);
                if (mean < 15f || mean > 30f || maxSlope > 55f) continue;
                if (rough > bestRough) { bestRough = rough; best = (i, j, $"game terrain at x {wx:F0} z {wz:F0} (sample {i},{j}): mean slope {mean:F1} deg, steepest {maxSlope:F1} deg, roughness {rough:F2} u per sample"); }
            }
        return best;
    }
}
