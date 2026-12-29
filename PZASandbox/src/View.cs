// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// Draws the stage: ground with a one-metre grid, the fighter with a sun shadow, and the physics bodies as lines.

using System.Numerics;
using System.Runtime.InteropServices;
using Meitou.Data.Textures;
using PZA.ActiveRagdoll.Meitou.Core;
using static PZA.Sandbox.GL;

namespace PZA.Sandbox;

public sealed class Camera
{
    public float Yaw = 0.5f, Pitch = 0.12f, Distance = 48f;
    public Vector3 Target = new(0, 10, 0);

    /// <summary>A title screen location: then its own fixed view is the camera.</summary>
    public PlaceView? Place;

    public Vector3 Forward => Place is { } p ? p.Forward : -new Vector3(MathF.Sin(Yaw) * MathF.Cos(Pitch), MathF.Sin(Pitch), MathF.Cos(Yaw) * MathF.Cos(Pitch));
    public Vector3 Eye => Place is { } p ? p.Eye : Target - Forward * Distance;
    public Matrix4x4 View => Matrix4x4.CreateLookAt(Eye, Target, Vector3.UnitY);
    /// <summary>OpenGL's depth range is -1..1, System.Numerics makes 0..1; the last matrix stretches it.</summary>
    public Matrix4x4 Projection(float aspect) => Matrix4x4.CreatePerspectiveFieldOfView(0.65f, aspect, 0.5f, 3000f) * ToGl;
    public static readonly Matrix4x4 ToGl = new(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 2, 0, 0, 0, -1, 1);

    public Matrix4x4 ViewProjection(float aspect) => Place is { } p ? p.ViewProjection(aspect) : View * Projection(aspect);

    /// <summary>The ray through a point of the picture, x and y 0..1 from its top left.</summary>
    public Vector3 Ray(float x, float y, float aspect)
    {
        if (Place is { } p) return p.Ray(x, y, aspect);
        var right = Vector3.Normalize(Vector3.Cross(Forward, Vector3.UnitY));
        var up = Vector3.Cross(right, Forward);
        float h = MathF.Tan(0.65f / 2);
        return Vector3.Normalize(Forward + right * ((x * 2 - 1) * h * aspect) + up * ((1 - y * 2) * h));
    }
}

public sealed unsafe class View : IDisposable
{
    sealed class Mesh { public uint Vao, Vbo, Ibo, Tex; public int Count; }

    const int ShadowSize = 2048;
    const string Common = """
        layout(std140) uniform Bones { mat4 bones[256]; };
        uniform mat4 world, viewProj, sunProj;
        uniform int skinned;
        """;
    const string MeshVs = Common + """

        layout(location = 0) in vec3 aPos; layout(location = 1) in vec3 aNormal; layout(location = 2) in vec2 aUv; layout(location = 3) in vec4 aBones; layout(location = 4) in vec4 aWeights;
        out vec3 vPos; out vec3 vNormal; out vec2 vUv; out vec4 vSun; out vec3 vRest;
        void main()
        {
            vRest = aPos;
            vec4 p = vec4(aPos, 1.0); vec3 n = aNormal;
            if (skinned != 0)
            {
                mat4 m = bones[int(aBones.x)] * aWeights.x + bones[int(aBones.y)] * aWeights.y + bones[int(aBones.z)] * aWeights.z + bones[int(aBones.w)] * aWeights.w;
                p = m * p; n = mat3(m) * n;
            }
            p = world * p;
            vPos = p.xyz; vNormal = mat3(world) * n; vUv = aUv; vSun = sunProj * p;
            gl_Position = viewProj * p;
        }
        """;
    const string MeshFs = """
        in vec3 vPos; in vec3 vNormal; in vec2 vUv; in vec4 vSun; in vec3 vRest;
        uniform sampler2D image; uniform sampler2DShadow shadow;
        uniform int place;   // 1 in a location: no studio haze, more light from the ground
        uniform vec4 sun, eye, look, blood;   // look: x cut-off alpha, y has a picture, z is ground, w is the shadow pass
        out vec4 colour;
        float lit()
        {
            vec3 s = vSun.xyz / vSun.w * 0.5 + 0.5;
            if (s.x < 0.0 || s.y < 0.0 || s.x > 1.0 || s.y > 1.0 || s.z > 1.0) return 1.0;
            float sum = 0.0;
            for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) sum += texture(shadow, vec3(s.xy + vec2(x, y) / 2048.0, s.z - 0.0012));
            return sum / 9.0;
        }
        float hash(vec3 p) { p = fract(p * 0.3183099 + 0.1); p *= 17.0; return fract(p.x * p.y * p.z * (p.x + p.y + p.z)); }
        float noise(vec3 x)
        {
            vec3 i = floor(x), f = fract(x); f = f * f * (3.0 - 2.0 * f);
            return mix(mix(mix(hash(i), hash(i + vec3(1,0,0)), f.x), mix(hash(i + vec3(0,1,0)), hash(i + vec3(1,1,0)), f.x), f.y),
                       mix(mix(hash(i + vec3(0,0,1)), hash(i + vec3(1,0,1)), f.x), mix(hash(i + vec3(0,1,1)), hash(i + vec3(1,1,1)), f.x), f.y), f.z);
        }
        float grid(vec2 p, float size)
        {
            vec2 g = abs(fract(p / size - 0.5) - 0.5) * size / max(fwidth(p), vec2(1e-5));
            return 1.0 - clamp(min(g.x, g.y) - 0.3, 0.0, 1.0);
        }
        void main()
        {
            vec4 c = look.y > 0.5 ? texture(image, vUv) : vec4(0.55, 0.55, 0.57, 1.0);
            if (look.z < 0.5 && c.a < look.x) discard;
            if (look.w > 0.5) { colour = vec4(1.0); return; }
            if (look.z > 1.5)
            {
                float line = max(grid(vPos.xz, 10.0) * 0.5, grid(vPos.xz, 100.0)) * look.x;
                colour = mix(vec4(0.0, 0.0, 0.0, (1.0 - lit()) * 0.55), vec4(0.2, 1.0, 0.9, 0.8), line);
                return;
            }
            vec3 n = normalize(vNormal);
            if (!gl_FrontFacing) n = -n;
            vec3 base = pow(c.rgb, vec3(2.2));
            if (blood.x > 0.0)
            {
                // Splashes that stay on the body: more of it the bloodier, mostly on the chest and arms.
                float f = noise(vRest * 0.9) * 0.6 + noise(vRest * 2.7) * 0.28 + noise(vRest * 7.0) * 0.12;
                float wet = smoothstep(0.0, 0.07, f - (0.80 - blood.x * 0.36));
                base = mix(base, vec3(0.075, 0.003, 0.002), wet * 0.94);
            }
            if (look.z > 0.5)
            {
                n = normalize(cross(dFdx(vPos), dFdy(vPos)));
                if (dot(n, eye.xyz - vPos) < 0.0) n = -n;
                vec3 a = abs(n);
                vec2 p = a.y > 0.5 ? vPos.xz : a.x > a.z ? vPos.zy : vPos.xy;
                base = vec3(0.115, 0.108, 0.10);
                base = mix(base, vec3(0.2, 0.19, 0.175), max(grid(p, 10.0) * 0.55, grid(p, 100.0)));
            }
            float d = max(dot(n, sun.xyz), 0.0) * lit();
            vec3 h = normalize(sun.xyz + normalize(eye.xyz - vPos));
            float sky = n.y * 0.5 + 0.5;
            float rim = pow(1.0 - max(dot(n, normalize(eye.xyz - vPos)), 0.0), 4.0) * (look.z > 0.5 ? 0.0 : 0.05);
            vec3 light = vec3(2.2, 2.05, 1.85) * d + mix(vec3(0.26, 0.25, 0.24), vec3(0.50, 0.55, 0.63), sky) * (1.0 + 0.5 * float(place));
            vec3 outc = base * light + vec3(pow(max(dot(n, h), 0.0), 28.0)) * 0.07 * d * (1.0 - look.z) + rim;
            outc = mix(outc, vec3(0.0452, 0.0509, 0.0593), clamp((distance(eye.xyz, vPos) - 250.0) / 900.0, 0.0, 1.0) * (1.0 - float(place)));
            outc = outc / (outc * 0.35 + 1.0) * 1.15;
            colour = vec4(pow(outc, vec3(1.0 / 2.2)), 1.0);
        }
        """;
    const string LineVs = """
        layout(location = 0) in vec3 aPos; layout(location = 1) in vec4 aColour;
        uniform mat4 viewProj; out vec4 vColour;
        void main() { vColour = aColour; gl_Position = viewProj * vec4(aPos, 1.0); }
        """;
    const string LineFs = "in vec4 vColour; out vec4 colour; void main() { colour = vColour; }";

    const string BackVs = """
        uniform vec4 part; out vec2 vUv;
        void main()
        {
            vec2 p = vec2(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0);
            vUv = vec2(p.x, -p.y) * part.xy * 0.5 + 0.5 + part.zw;
            gl_Position = vec4(p, 0.0, 1.0);
        }
        """;
    const string BackFs = "uniform sampler2D image; in vec2 vUv; out vec4 colour; void main() { colour = vec4(texture(image, vUv).rgb, 1.0); }";

    [StructLayout(LayoutKind.Sequential)]
    struct LineVertex(Vector3 p, uint c) { public Vector3 P = p; public uint C = c; }

    readonly GlProgram _mesh, _line, _back;
    readonly uint _bones, _lineVao, _lineVbo, _shadowTex, _shadowFbo;
    uint _msFbo, _msColour, _msDepth, _outFbo, _outTex;
    int _w, _h;
    readonly Dictionary<Fighter, List<Mesh>> _fighters = new(ReferenceEqualityComparer.Instance);
    Mesh? _ground;
    readonly List<LineVertex> _lines = [];
    static readonly Vector3 Sun = Vector3.Normalize(new(0.45f, 0.85f, 0.55f));

    public View()
    {
        _mesh = new GlProgram(MeshVs, MeshFs);
        _mesh.Block("Bones", 0);
        _line = new GlProgram(LineVs, LineFs);
        _back = new GlProgram(BackVs, BackFs);
        _bones = Gen(GenBuffers);
        BindBuffer(UniformBuffer, _bones);
        BufferData(UniformBuffer, 256 * 64, null, StreamDraw);

        _lineVao = Gen(GenVertexArrays); _lineVbo = Gen(GenBuffers);
        BindVertexArray(_lineVao); BindBuffer(ArrayBuffer, _lineVbo);
        EnableVertexAttribArray(0); VertexAttribPointer(0, 3, GL.Float, 0, 16, null);
        EnableVertexAttribArray(1); VertexAttribPointer(1, 4, UByte, 1, 16, (void*)12);

        _shadowTex = Gen(GenTextures);
        BindTexture(Tex2D, _shadowTex);
        TexImage2D(Tex2D, 0, (int)Depth24, ShadowSize, ShadowSize, 0, DepthComponent, GL.Float, null);
        foreach (var (k, v) in new[] { (0x2801u, 0x2601), (0x2800u, 0x2601), (0x2802u, 0x812F), (0x2803u, 0x812F), (0x884Cu, 0x884E), (0x884Du, 0x203) }) TexParameteri(Tex2D, k, v);
        _shadowFbo = Gen(GenFramebuffers);
        BindFramebuffer(Framebuffer, _shadowFbo);
        FramebufferTexture2D(Framebuffer, DepthAtt, Tex2D, _shadowTex, 0);
        DrawBuffer(0); ReadBuffer(0);
        if (CheckFramebufferStatus(Framebuffer) != FramebufferComplete) throw new InvalidOperationException("the shadow buffer did not build");
        Check("start");
    }

    // ---- Loading ------------------------------------------------------------------------------------------------------------------------

    static Mesh Upload(ReadOnlySpan<Vertex> v, ReadOnlySpan<uint> ix, RgbaImage? image)
    {
        var m = new Mesh { Vao = Gen(GenVertexArrays), Vbo = Gen(GenBuffers), Ibo = Gen(GenBuffers), Count = ix.Length };
        BindVertexArray(m.Vao);
        BindBuffer(ArrayBuffer, m.Vbo); Data(ArrayBuffer, v, StaticDraw);
        BindBuffer(IndexBuffer, m.Ibo); Data(IndexBuffer, ix, StaticDraw);
        foreach (var (at, n, type, offset) in new[] { (0u, 3, GL.Float, 0), (1u, 3, GL.Float, 12), (2u, 2, GL.Float, 24), (3u, 4, UByte, 32), (4u, 4, GL.Float, 36) })
        {
            EnableVertexAttribArray(at);
            VertexAttribPointer(at, n, type, 0, sizeof(Vertex), (void*)offset);
        }
        if (image is not null)
        {
            m.Tex = Gen(GenTextures);
            BindTexture(Tex2D, m.Tex);
            fixed (byte* p = image.Pixels) TexImage2D(Tex2D, 0, (int)Rgba8, image.Width, image.Height, 0, Rgba, UByte, p);
            GenerateMipmap(Tex2D);
            TexParameteri(Tex2D, 0x2801, 0x2703); TexParameteri(Tex2D, 0x2800, 0x2601);
        }
        return m;
    }

    static void Free(Mesh m)
    {
        Del(DeleteVertexArrays, m.Vao); Del(DeleteBuffers, m.Vbo); Del(DeleteBuffers, m.Ibo); Del(DeleteTextures, m.Tex);
    }

    /// <summary>Loads a fighter, and lets go of the one it takes the place of.</summary>
    public void SetFighter(Fighter? f, Fighter? instead)
    {
        if (instead is not null && _fighters.Remove(instead, out var gone)) gone.ForEach(Free);
        if (f is not null) _fighters[f] = [.. f.Parts.Select(p => Upload(p.Vertices, p.Indices, p.Image))];
        Check("fighter upload");
    }

    public void SetArena(Arena a)
    {
        if (_ground is not null) Free(_ground);
        var v = new List<Vertex>();
        var ix = new List<uint>();
        void Tri(Vector3 p, Vector3 q, Vector3 r)
        {
            foreach (var x in new[] { p, q, r }) { ix.Add((uint)v.Count); v.Add(new Vertex { Position = x, Normal = Vector3.UnitY }); }
        }
        foreach (var b in a.Boxes)
        {
            if (b.Centre.Y < -1000) continue;   // a catch floor far below
            Vector3 C(int i) => b.Centre + Vector3.Transform(new Vector3((i & 1) * 2 - 1, (i >> 1 & 1) * 2 - 1, (i >> 2) * 2 - 1) * b.Size / 2, b.Rot);
            foreach (var q in new[] { (0, 1, 3, 2), (4, 6, 7, 5), (0, 4, 5, 1), (2, 3, 7, 6), (0, 2, 6, 4), (1, 5, 7, 3) }) { Tri(C(q.Item1), C(q.Item2), C(q.Item3)); Tri(C(q.Item1), C(q.Item3), C(q.Item4)); }
        }
        if (a.MeshVerts is { } mv && a.MeshTris is { } t) for (int i = 0; i + 2 < t.Length; i += 3) Tri(mv[t[i]], mv[t[i + 1]], mv[t[i + 2]]);
        _ground = Upload(CollectionsMarshal.AsSpan(v), CollectionsMarshal.AsSpan(ix), null);
        Check("ground upload");
    }

    // ---- Drawing ------------------------------------------------------------------------------------------------------------------------

    void Resize(int w, int h)
    {
        if (w == _w && h == _h) return;
        DropTargets();
        (_w, _h) = (w, h);
        _msFbo = Gen(GenFramebuffers); _msColour = Gen(GenRenderbuffers); _msDepth = Gen(GenRenderbuffers);
        BindRenderbuffer(Renderbuffer, _msColour); RenderbufferStorageMultisample(Renderbuffer, 4, Rgba8, w, h);
        BindRenderbuffer(Renderbuffer, _msDepth); RenderbufferStorageMultisample(Renderbuffer, 4, Depth24, w, h);
        BindFramebuffer(Framebuffer, _msFbo);
        FramebufferRenderbuffer(Framebuffer, ColorAtt, Renderbuffer, _msColour);
        FramebufferRenderbuffer(Framebuffer, DepthAtt, Renderbuffer, _msDepth);
        _outFbo = Gen(GenFramebuffers); _outTex = Gen(GenTextures);
        BindTexture(Tex2D, _outTex);
        TexImage2D(Tex2D, 0, (int)Rgba8, w, h, 0, Rgba, UByte, null);
        TexParameteri(Tex2D, 0x2801, 0x2601);
        BindFramebuffer(Framebuffer, _outFbo);
        FramebufferTexture2D(Framebuffer, ColorAtt, Tex2D, _outTex, 0);
        if (CheckFramebufferStatus(Framebuffer) != FramebufferComplete) throw new InvalidOperationException("the picture buffer did not build");
    }

    void DropTargets()
    {
        Del(DeleteFramebuffers, _msFbo); Del(DeleteFramebuffers, _outFbo); Del(DeleteRenderbuffers, _msColour); Del(DeleteRenderbuffers, _msDepth); Del(DeleteTextures, _outTex);
        (_msFbo, _outFbo, _msColour, _msDepth, _outTex) = (0, 0, 0, 0, 0);
    }

    /// <summary>Draws the stage into the picture buffer; <see cref="Present"/> shows it, <see cref="Capture"/> reads it.</summary>
    public void Draw(IReadOnlyList<Stage> stages, Camera camera, int w, int h, bool bodies, bool ghost, Vector3? aim)
    {
        Resize(w, h);
        var vp = camera.ViewProjection((float)w / h);
        var place = camera.Place;
        var sun = place?.Sun ?? Sun;
        var centre = camera.Target;
        var sunProj = Matrix4x4.CreateLookAt(centre + sun * 150, centre, Vector3.UnitZ) * Matrix4x4.CreateOrthographic(90, 90, 1, 400) * Camera.ToGl;

        Enable(DepthTest); DepthFunc(0x201); DepthMask(1); Disable(Blend); Disable(CullFace);
        _mesh.Use();
        _mesh.Set("image", 0); _mesh.Set("shadow", 1);
        _mesh.Set("sunProj", sunProj); _mesh.Set("sun", sun); _mesh.Set("eye", camera.Eye); _mesh.Set("place", place is null ? 0 : 1);

        BindFramebuffer(Framebuffer, _shadowFbo);
        GL.Viewport(0, 0, ShadowSize, ShadowSize);
        Clear(0x100);
        ActiveTexture(0x84C1); BindTexture(Tex2D, 0);
        _mesh.Set("viewProj", sunProj);
        Enable(PolygonOffsetFill); PolygonOffset(2, 4);
        foreach (var s in stages) Meshes(s, 1);
        Things(1);
        Disable(PolygonOffsetFill);

        BindFramebuffer(Framebuffer, _msFbo);
        GL.Viewport(0, 0, w, h);
        Enable(Multisample);
        ClearColor(0.235f, 0.25f, 0.27f, 1);
        Clear(0x4100);
        if (place is not null) { Walls(place, vp); Backdrop(place, (float)w / h); }
        ActiveTexture(0x84C1); BindTexture(Tex2D, _shadowTex);
        _mesh.Use();
        _mesh.Set("viewProj", vp);
        if (_ground is { } g)
        {
            _mesh.Set("blood", Vector4.Zero);
            _mesh.Set("world", Matrix4x4.Identity); _mesh.Set("skinned", 0); _mesh.Set("look", new Vector4(place is { Grid: true } ? 1 : 0, 0, place is null ? 1 : 2, 0));
            if (place is not null) { Enable(Blend); BlendFunc(0x302, 0x303); }   // on a photograph the ground is only its shadows
            BindVertexArray(g.Vao); DrawElements(Triangles, g.Count, UInt, null);
            Disable(Blend);
        }
        foreach (var s in stages) Meshes(s, 0);
        Things(0);
        foreach (var s in stages) Lines(s, vp, bodies, ghost, aim);
        Marks(vp, w, h);

        BindFramebuffer(ReadFbo, _msFbo); BindFramebuffer(DrawFbo, _outFbo);
        BlitFramebuffer(0, 0, w, h, 0, 0, w, h, 0x4000, 0x2600);
        Check("draw");
    }

    Mesh? _walls;
    Floors? _wallsOf;
    Vector3 _wallsAt;

    /// <summary>The location's buildings, only as far as they are in the way: the photograph is drawn over them, and whoever is behind them stays hidden.</summary>
    void Walls(PlaceView place, Matrix4x4 vp)
    {
        var floors = Floors.Now(place.Place);
        if (!ReferenceEquals(floors, _wallsOf))
        {
            if (_walls is not null) Free(_walls);
            _walls = null;
            _wallsOf = floors;
            if (floors is { Seen.Length: > 0 })
            {
                _wallsAt = place.Origin;     // the world is wide: counted from near by
                var v = new Vertex[floors.Seen.Length];
                var ix = new uint[v.Length];
                for (int i = 0; i < v.Length; i++) (v[i], ix[i]) = (new Vertex { Position = floors.Seen[i] - _wallsAt, Normal = Vector3.UnitY }, (uint)i);
                _walls = Upload(v, ix, null);
            }
        }
        if (_walls is null) return;
        _mesh.Use();
        _mesh.Set("viewProj", vp); _mesh.Set("skinned", 0); _mesh.Set("blood", Vector4.Zero);
        _mesh.Set("world", Matrix4x4.CreateTranslation(_wallsAt - place.Origin) * Matrix4x4.CreateRotationY(-place.Turn));
        _mesh.Set("look", new Vector4(0, 0, 2, 1));
        Enable(PolygonOffsetFill); PolygonOffset(1, 4);
        BindVertexArray(_walls.Vao); DrawElements(Triangles, _walls.Count, UInt, null);
        Disable(PolygonOffsetFill);
    }

    uint _photo;
    RgbaImage? _photoOf;

    /// <summary>The location's photograph over the whole picture, behind everything.</summary>
    void Backdrop(PlaceView place, float aspect)
    {
        if ((place.Photo ?? place.Plate) is not { } photo) return;
        if (_photoOf != photo)
        {
            Del(DeleteTextures, _photo);
            _photo = Gen(GenTextures);
            ActiveTexture(0x84C0); BindTexture(Tex2D, _photo);
            fixed (byte* p = photo.Pixels) TexImage2D(Tex2D, 0, (int)Rgba8, photo.Width, photo.Height, 0, Rgba, UByte, p);
            foreach (var (k, v) in new[] { (0x2801u, 0x2601), (0x2800u, 0x2601), (0x2802u, 0x812F), (0x2803u, 0x812F) }) TexParameteri(Tex2D, k, v);
            _photoOf = photo;
        }
        _back.Use();
        _back.Set("image", 0);
        float wide = place.PhotoAspect / aspect;
        var part = wide > 1 ? new Vector2(1 / wide, 1) : new Vector2(1, wide);
        var middle = place.Middle(aspect) * part / 2;
        _back.Set("part", new Vector4(part.X / place.Zoom, part.Y / place.Zoom, middle.X, -middle.Y));
        ActiveTexture(0x84C0); BindTexture(Tex2D, _photo);
        Disable(DepthTest); DepthMask(0);
        BindVertexArray(_lineVao); DrawArrays(Triangles, 0, 3);
        Enable(DepthTest); DepthMask(1);
        Check("backdrop");
    }

    /// <summary>Things that stand about, drawn as they are.</summary>
    public IReadOnlyList<Prop> Props = [];
    readonly Dictionary<Prop, Mesh> _props = new(ReferenceEqualityComparer.Instance);

    void Things(float shadowPass)
    {
        foreach (var gone in _props.Keys.Except(Props).ToList()) { _props.Remove(gone, out var m); Free(m!); }
        foreach (var p in Props)
        {
            ActiveTexture(0x84C0);
            if (!_props.TryGetValue(p, out var m)) _props[p] = m = Upload(p.Part.Vertices, p.Part.Indices, p.Part.Image);
            _mesh.Set("world", p.World);
            _mesh.Set("skinned", 0);
            _mesh.Set("blood", Vector4.Zero);
            _mesh.Set("look", new Vector4(p.Part.Cut, m.Tex != 0 ? 1 : 0, 0, shadowPass));
            BindTexture(Tex2D, m.Tex);
            BindVertexArray(m.Vao);
            DrawElements(Triangles, m.Count, UInt, null);
        }
    }

    void Meshes(Stage stage, float shadowPass)
    {
        if (stage.Fighter is not { } f || !_fighters.TryGetValue(f, out var _parts)) return;
        BindBuffer(UniformBuffer, _bones);
        var all = new Matrix4x4[256];
        Array.Fill(all, Matrix4x4.Identity);
        stage.Skin.AsSpan(0, Math.Min(stage.Skin.Length, 256)).CopyTo(all);
        Data<Matrix4x4>(UniformBuffer, all, StreamDraw);
        BindBufferBase(UniformBuffer, 0, _bones);
        ActiveTexture(0x84C0);
        for (int i = 0; i < _parts.Count; i++)
        {
            var p = f.Parts[i];
            if (!f.Visible(p, stage.WeaponDrawn)) continue;
            _mesh.Set("world", stage.PartWorld[i]);
            _mesh.Set("skinned", p.Bone < 0 ? 1 : 0);
            _mesh.Set("blood", new Vector4(shadowPass > 0 ? 0 : stage.Blood, 0, 0, 0));
            _mesh.Set("look", new Vector4(p.Cut, _parts[i].Tex != 0 ? 1 : 0, 0, shadowPass));
            BindTexture(Tex2D, _parts[i].Tex);
            BindVertexArray(_parts[i].Vao);
            DrawElements(Triangles, _parts[i].Count, UInt, null);
        }
    }

    static uint Rgb(float r, float g, float b, float a = 1) => (uint)(a * 255) << 24 | (uint)(b * 255) << 16 | (uint)(g * 255) << 8 | (uint)(r * 255);
    void Line(Vector3 a, Vector3 b, uint c) { _lines.Add(new(a, c)); _lines.Add(new(b, c)); }

    void Capsule(Vector3 a, Vector3 b, float r, uint c)
    {
        var axis = b - a;
        axis = axis.LengthSquared() > 1e-6f ? Vector3.Normalize(axis) : Vector3.UnitY;
        var side = Vector3.Normalize(Vector3.Cross(axis, MathF.Abs(axis.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY)) * r;
        var other = Vector3.Cross(axis, side);
        const int n = 12;
        for (int i = 0; i < n; i++)
        {
            float t0 = i * MathF.Tau / n, t1 = (i + 1) * MathF.Tau / n;
            Vector3 Ring(float t) => side * MathF.Cos(t) + other * MathF.Sin(t);
            Line(a + Ring(t0), a + Ring(t1), c); Line(b + Ring(t0), b + Ring(t1), c);
            if (i % 3 == 0) Line(a + Ring(t0), b + Ring(t0), c);
            if (i < n / 2)
                foreach (var s in new[] { side, other })
                {
                    Line(a + s * MathF.Cos(t0) - axis * r * MathF.Sin(t0), a + s * MathF.Cos(t1) - axis * r * MathF.Sin(t1), c);
                    Line(b + s * MathF.Cos(t0) + axis * r * MathF.Sin(t0), b + s * MathF.Cos(t1) + axis * r * MathF.Sin(t1), c);
                }
        }
    }

    /// <summary>Rings on the ground under those who are chosen.</summary>
    public IReadOnlyList<(Vector3 At, float Wide)> Rings = [];
    /// <summary>The box that is being drawn round some: two corners, -1..1 with y up.</summary>
    public (Vector2 A, Vector2 B)? Box;

    void Marks(Matrix4x4 vp, int w, int h)
    {
        _lines.Clear();
        foreach (var ring in Rings)
            for (int k = 0; k < 40; k++)
            {
                Vector3 On(int i) => ring.At + new Vector3(MathF.Cos(i * MathF.Tau / 40), 0.03f, MathF.Sin(i * MathF.Tau / 40)) * ring.Wide;
                Line(On(k), On(k + 1), Rgb(1, 0.55f, 0.15f));
            }
        Flush(vp);
        if (Box is not { } box) return;
        _lines.Clear();
        for (int k = 0; k < 2; k++)
        {
            var one = new Vector2(2f / w, 2f / h) * k;
            var (a, b) = (Vector2.Min(box.A, box.B) + one, Vector2.Max(box.A, box.B) - one);
            Vector3[] c = [new(a, 0), new(b.X, a.Y, 0), new(b, 0), new(a.X, b.Y, 0)];
            for (int i = 0; i < 4; i++) Line(c[i], c[(i + 1) % 4], Rgb(1, 0.55f, 0.15f));
        }
        Flush(Matrix4x4.Identity);
    }

    void Lines(Stage stage, Matrix4x4 vp, bool bodies, bool ghost, Vector3? aim)
    {
        _lines.Clear();
        if (bodies && stage.Debug is { } d)
            foreach (var b in d.Bodies)
            {
                var half = Vector3.Transform(Vector3.UnitY, b.Orientation) * b.Length / 2;
                float m = Math.Clamp(b.Muscle, 0, 1);   // green: full strength, red: limp
                Capsule(b.Position - half, b.Position + half, b.Radius, m > 0.5f ? Rgb(2 - 2 * m, 0.9f, 0.25f) : Rgb(1, 1.7f * m, 0.15f));
            }
        else if (bodies && stage.Fighter is { } f)
            foreach (var (spec, a, b) in stage.Segments(f, stage.BonePosition)) Capsule(a, b, spec.Radius, Rgb(0.55f, 0.65f, 0.75f));
        if (ghost && stage.Fighter is { } g)
            foreach (var (_, a, b) in stage.Segments(g, stage.ClipBonePosition)) Line(a, b, Rgb(0.35f, 0.75f, 1f));
        if (aim is { } at)
            foreach (var axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ }) Line(at - axis * 0.7f, at + axis * 0.7f, Rgb(1, 0.85f, 0.3f));
        Flush(vp);
    }

    void Flush(Matrix4x4 vp)
    {
        if (_lines.Count == 0) return;
        Disable(DepthTest);
        _line.Use();
        _line.Set("viewProj", vp);
        BindVertexArray(_lineVao); BindBuffer(ArrayBuffer, _lineVbo);
        Data<LineVertex>(ArrayBuffer, CollectionsMarshal.AsSpan(_lines), StreamDraw);
        DrawArrays(GL.Lines, 0, _lines.Count);
        Enable(DepthTest);
    }

    public void Present()
    {
        BindFramebuffer(ReadFbo, _outFbo); BindFramebuffer(DrawFbo, 0);
        BlitFramebuffer(0, 0, _w, _h, 0, 0, _w, _h, 0x4000, 0x2600);
    }

    /// <summary>The last picture drawn.</summary>
    public Bitmap Capture()
    {
        var bmp = new Bitmap(_w, _h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        var bits = bmp.LockBits(new Rectangle(0, 0, _w, _h), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
        BindFramebuffer(Framebuffer, _outFbo);
        ReadPixels(0, 0, _w, _h, Bgra, UByte, (void*)bits.Scan0);
        bmp.UnlockBits(bits);
        bmp.RotateFlip(RotateFlipType.RotateNoneFlipY);
        Check("capture");
        return bmp;
    }

    public void Dispose()
    {
        foreach (var l in _fighters.Values) l.ForEach(Free);
        foreach (var m in _props.Values) Free(m);
        if (_ground is not null) Free(_ground);
        DropTargets();
        Del(DeleteFramebuffers, _shadowFbo); Del(DeleteTextures, _shadowTex); Del(DeleteBuffers, _bones); Del(DeleteBuffers, _lineVbo); Del(DeleteVertexArrays, _lineVao);
    }
}
