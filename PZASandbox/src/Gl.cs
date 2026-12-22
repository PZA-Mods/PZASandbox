// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// A small OpenGL 3.3 layer over the driver's own opengl32: only what the viewport uses, no packages.

using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace PZA.Sandbox;

/// <summary>An OpenGL 3.3 core context on a window, and the entry points the viewport calls.</summary>
public sealed unsafe class GlContext : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Pfd
    {
        public ushort Size, Version; public uint Flags; public byte PixelType, ColorBits, R, Rs, G, Gs, B, Bs, A, As, Ac, Ar, Ag, Ab, Aa, Depth, Stencil, Aux, Layer, Reserved;
        public uint LayerMask, VisibleMask, DamageMask;
    }

    [DllImport("user32")] static extern nint GetDC(nint w);
    [DllImport("user32")] static extern int ReleaseDC(nint w, nint dc);
    [DllImport("gdi32", SetLastError = true)] static extern int ChoosePixelFormat(nint dc, ref Pfd p);
    [DllImport("gdi32", SetLastError = true)] static extern bool SetPixelFormat(nint dc, int f, ref Pfd p);
    [DllImport("gdi32", EntryPoint = "SwapBuffers")] static extern bool GdiSwap(nint dc);
    [DllImport("opengl32")] static extern nint wglCreateContext(nint dc);
    [DllImport("opengl32")] static extern bool wglDeleteContext(nint rc);
    [DllImport("opengl32")] static extern bool wglMakeCurrent(nint dc, nint rc);
    [DllImport("opengl32", CharSet = CharSet.Ansi, BestFitMapping = false)] static extern nint wglGetProcAddress(string n);

    readonly nint _hwnd, _dc, _rc;

    public GlContext(nint hwnd)
    {
        _hwnd = hwnd;
        _dc = GetDC(hwnd);
        var p = new Pfd { Size = (ushort)sizeof(Pfd), Version = 1, Flags = 0x4 | 0x20 | 0x1, ColorBits = 32, Depth = 24, Stencil = 8 };
        int f = ChoosePixelFormat(_dc, ref p);
        if (f == 0 || !SetPixelFormat(_dc, f, ref p)) throw new InvalidOperationException("no OpenGL pixel format for the viewport");
        nint old = wglCreateContext(_dc);
        if (old == 0 || !wglMakeCurrent(_dc, old)) throw new InvalidOperationException("OpenGL did not start");
        var create = (delegate* unmanaged<nint, nint, int*, nint>)wglGetProcAddress("wglCreateContextAttribsARB");
        if (create == null) throw new InvalidOperationException("the graphics driver has no OpenGL 3.3");
        int* attr = stackalloc int[] { 0x2091, 3, 0x2092, 3, 0x9126, 1, 0 };
        _rc = create(_dc, 0, attr);
        if (_rc == 0) throw new InvalidOperationException("the graphics driver refused an OpenGL 3.3 context");
        wglMakeCurrent(_dc, _rc);
        wglDeleteContext(old);
        var swap = (delegate* unmanaged<int, int>)wglGetProcAddress("wglSwapIntervalEXT");
        if (swap != null) swap(1);
        GL.Load(Proc);
    }

    static readonly nint s_lib = NativeLibrary.Load("opengl32");

    static nint Proc(string name)
    {
        nint p = wglGetProcAddress(name);
        if (p is 0 or 1 or 2 or 3 or -1) NativeLibrary.TryGetExport(s_lib, name, out p);
        return p != 0 ? p : throw new InvalidOperationException("OpenGL entry point missing: " + name);
    }

    public void MakeCurrent() => wglMakeCurrent(_dc, _rc);
    public void Swap() => GdiSwap(_dc);

    public void Dispose()
    {
        wglMakeCurrent(0, 0);
        wglDeleteContext(_rc);
        _ = ReleaseDC(_hwnd, _dc);
    }
}

/// <summary>The OpenGL calls used, bound once per process.</summary>
public static unsafe class GL
{
    public const uint Triangles = 4, Lines = 1, ArrayBuffer = 0x8892, IndexBuffer = 0x8893, UniformBuffer = 0x8A11, StaticDraw = 0x88E4, StreamDraw = 0x88E0,
        Float = 0x1406, UByte = 0x1401, UInt = 0x1405, Tex2D = 0xDE1, DepthTest = 0xB71, CullFace = 0xB44, Blend = 0xBE2, PolygonOffsetFill = 0x8037,
        Framebuffer = 0x8D40, ReadFbo = 0x8CA8, DrawFbo = 0x8CA9, Renderbuffer = 0x8D41, Rgba8 = 0x8058, Rgba = 0x1908, Bgra = 0x80E1, Depth24 = 0x81A6,
        DepthComponent = 0x1902, ColorAtt = 0x8CE0, DepthAtt = 0x8D00, FramebufferComplete = 0x8CD5, Multisample = 0x809D;

    public static delegate* unmanaged<uint, void> Enable, Disable, Clear, DepthFunc, ActiveTexture, BindVertexArray, UseProgram, EnableVertexAttribArray, CompileShader, LinkProgram, DeleteShader, GenerateMipmap, DrawBuffer, ReadBuffer;
    public static delegate* unmanaged<byte, void> DepthMask;
    public static delegate* unmanaged<uint, uint, void> BindBuffer, BindTexture, BindFramebuffer, BindRenderbuffer, BlendFunc, AttachShader;
    public static delegate* unmanaged<int, uint*, void> GenBuffers, GenTextures, GenVertexArrays, GenFramebuffers, GenRenderbuffers, DeleteBuffers, DeleteTextures, DeleteVertexArrays, DeleteFramebuffers, DeleteRenderbuffers;
    public static delegate* unmanaged<uint, nint, void*, uint, void> BufferData;
    public static delegate* unmanaged<uint, uint, uint, void> BindBufferBase, UniformBlockBinding;
    public static delegate* unmanaged<uint, int, uint, byte, int, void*, void> VertexAttribPointer;
    public static delegate* unmanaged<uint, int, uint, void*, void> DrawElements;
    public static delegate* unmanaged<uint, int, int, void> DrawArrays;
    public static delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> TexImage2D;
    public static delegate* unmanaged<uint, uint, int, void> TexParameteri;
    public static delegate* unmanaged<uint, uint, float*, void> TexParameterfv;
    public static delegate* unmanaged<int, int, int, int, void> Viewport;
    public static delegate* unmanaged<float, float, float, float, void> ClearColor;
    public static delegate* unmanaged<float, float, void> PolygonOffset;
    public static delegate* unmanaged<uint, uint> CreateShader;
    public static delegate* unmanaged<uint> CreateProgram, GetError;
    public static delegate* unmanaged<uint, int, byte**, int*, void> ShaderSource;
    public static delegate* unmanaged<uint, uint, int*, void> GetShaderiv, GetProgramiv;
    public static delegate* unmanaged<uint, int, int*, byte*, void> GetShaderInfoLog, GetProgramInfoLog;
    public static delegate* unmanaged<uint, byte*, int> GetUniformLocation;
    public static delegate* unmanaged<uint, byte*, uint> GetUniformBlockIndex;
    public static delegate* unmanaged<int, int, void> Uniform1i;
    public static delegate* unmanaged<int, float, float, float, float, void> Uniform4f;
    public static delegate* unmanaged<int, int, byte, float*, void> UniformMatrix4fv;
    public static delegate* unmanaged<uint, uint, uint, uint, int, void> FramebufferTexture2D;
    public static delegate* unmanaged<uint, uint, uint, uint, void> FramebufferRenderbuffer;
    public static delegate* unmanaged<uint, int, uint, int, int, void> RenderbufferStorageMultisample;
    public static delegate* unmanaged<uint, uint> CheckFramebufferStatus;
    public static delegate* unmanaged<int, int, int, int, int, int, int, int, uint, uint, void> BlitFramebuffer;
    public static delegate* unmanaged<int, int, int, int, uint, uint, void*, void> ReadPixels;

    public static void Load(Func<string, nint> proc)
    {
        foreach (var f in typeof(GL).GetFields().Where(f => !f.IsLiteral))
            f.SetValue(null, proc("gl" + f.Name));
    }

    public static uint Gen(delegate* unmanaged<int, uint*, void> gen) { uint id; gen(1, &id); return id; }
    public static void Del(delegate* unmanaged<int, uint*, void> del, uint id) { if (id != 0) del(1, &id); }

    public static void Check(string where)
    {
        uint e = GetError();
        if (e != 0) throw new InvalidOperationException($"OpenGL error 0x{e:X} in {where}");
    }

    public static void Data<T>(uint target, ReadOnlySpan<T> data, uint usage) where T : unmanaged
    {
        fixed (T* p = data) BufferData(target, (nint)data.Length * sizeof(T), p, usage);
    }
}

/// <summary>A linked program with its uniforms by name.</summary>
public sealed unsafe class GlProgram
{
    readonly uint _id;
    readonly Dictionary<string, int> _loc = [];

    public GlProgram(string vs, string fs)
    {
        _id = GL.CreateProgram();
        foreach (var (kind, src) in new[] { (0x8B31u, vs), (0x8B30u, fs) })
        {
            uint s = GL.CreateShader(kind);
            var bytes = Encoding.ASCII.GetBytes("#version 330 core\n" + src);
            int len = bytes.Length, ok;
            fixed (byte* p = bytes) { byte* q = p; GL.ShaderSource(s, 1, &q, &len); }
            GL.CompileShader(s);
            GL.GetShaderiv(s, 0x8B81, &ok);
            if (ok == 0) throw new InvalidOperationException("shader: " + Info(GL.GetShaderInfoLog, s));
            GL.AttachShader(_id, s);
            GL.DeleteShader(s);
        }
        GL.LinkProgram(_id);
        int linked;
        GL.GetProgramiv(_id, 0x8B82, &linked);
        if (linked == 0) throw new InvalidOperationException("shader link: " + Info(GL.GetProgramInfoLog, _id));
    }

    static string Info(delegate* unmanaged<uint, int, int*, byte*, void> get, uint id)
    {
        byte* b = stackalloc byte[2048]; int n;
        get(id, 2048, &n, b);
        return Encoding.ASCII.GetString(b, n);
    }

    int Loc(string n)
    {
        if (_loc.TryGetValue(n, out int l)) return l;
        fixed (byte* p = Encoding.ASCII.GetBytes(n + "\0")) l = GL.GetUniformLocation(_id, p);
        return _loc[n] = l;
    }

    public void Block(string n, uint binding)
    {
        fixed (byte* p = Encoding.ASCII.GetBytes(n + "\0")) GL.UniformBlockBinding(_id, GL.GetUniformBlockIndex(_id, p), binding);
    }

    public void Use() => GL.UseProgram(_id);
    public void Set(string n, int v) => GL.Uniform1i(Loc(n), v);
    public void Set(string n, Vector4 v) => GL.Uniform4f(Loc(n), v.X, v.Y, v.Z, v.W);
    public void Set(string n, Vector3 v, float w = 0) => GL.Uniform4f(Loc(n), v.X, v.Y, v.Z, w);
    /// <summary>System.Numerics' row-vector matrices, read as columns, are what the shaders' M * v wants.</summary>
    public void Set(string n, Matrix4x4 m) => GL.UniformMatrix4fv(Loc(n), 1, 0, (float*)&m);
}
