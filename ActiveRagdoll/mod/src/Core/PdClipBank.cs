// PZA's Active Ragdoll for Meitou: compact binary PD-spring reference clip bank (PZAPDC01).
// Author: PZA. Licence: GPLv3 or later.
// Stores trimmed real-human mocap clips (vid_01 prone get-up, vid_02 roll recovery, vid_05 pivot/strafe)
// pre-evaluated through Meitou's SkeletonRig.PoseDerived into the 18 canonical HumanoidRigSpec bones.
// Zero GC allocations during sampling; falls back gracefully when pd_clips.bin is absent.

using System.Numerics;

namespace PZA.ActiveRagdoll.Meitou.Core;

public enum PdClipKind : byte
{
    ProneGetUp = 0,
    RollRecovery = 1,
    PivotStrafe = 2,
}

public sealed class PdClip
{
    public PdClipKind Kind { get; }
    public string Name { get; }
    public float Fps { get; }
    public int FrameCount { get; }
    public int BoneCount { get; }
    /// <summary>Flat [frame * BoneCount + bone] model-space bone rotations (same convention as SkeletonScratch.DerivedRotation).</summary>
    public Quaternion[] Rotations { get; }
    /// <summary>Normalized pelvis height per frame (0 = lowest ground point in clip, 1 = standing height).</summary>
    public float[] RootYNorm { get; }

    public float DurationSeconds => FrameCount > 1 ? (FrameCount - 1) / MathF.Max(1f, Fps) : 0f;

    public PdClip(PdClipKind kind, string name, float fps, int frameCount, int boneCount, Quaternion[] rotations, float[] rootYNorm)
    {
        Kind = kind;
        Name = name;
        Fps = fps;
        FrameCount = frameCount;
        BoneCount = boneCount;
        Rotations = rotations;
        RootYNorm = rootYNorm;
    }

    /// <summary>Samples interpolated model-space bone rotations and normalized pelvis height at <paramref name="u"/> in [0, 1] (zero allocations).</summary>
    public bool Sample(float u, Span<Quaternion> outRotations, out float rootYNorm)
    {
        rootYNorm = 1f;
        if (FrameCount <= 0 || BoneCount <= 0 || outRotations.Length < BoneCount) return false;
        float t = Math.Clamp(float.IsFinite(u) ? u : 0f, 0f, 1f) * (FrameCount - 1);
        int f0 = Math.Clamp((int)MathF.Floor(t), 0, FrameCount - 1);
        int f1 = Math.Min(f0 + 1, FrameCount - 1);
        float frac = t - f0;

        int o0 = f0 * BoneCount;
        int o1 = f1 * BoneCount;
        for (int b = 0; b < BoneCount; b++)
        {
            Quaternion q0 = Rotations[o0 + b];
            Quaternion q1 = Rotations[o1 + b];
            outRotations[b] = f0 == f1 ? q0 : Quaternion.Normalize(Quaternion.Slerp(q0, q1, frac));
        }
        rootYNorm = RootYNorm[f0] + (RootYNorm[f1] - RootYNorm[f0]) * frac;
        return true;
    }
}

/// <summary>Immutable bank of PD-spring mocap target clips loaded once from <c>data/pd_clips.bin</c>.</summary>
public sealed class PdClipBank
{
    public const string Magic = "PZAPDC01";
    public const int FormatVersion = 1;

    readonly PdClip?[] _clips = new PdClip?[3];

    public int Count { get; private set; }
    public string SourcePath { get; private set; } = "";

    public PdClip? Get(PdClipKind kind)
    {
        int idx = (int)kind;
        return (uint)idx < (uint)_clips.Length ? _clips[idx] : null;
    }

    public void Set(PdClip clip)
    {
        int idx = (int)clip.Kind;
        if ((uint)idx >= (uint)_clips.Length) return;
        if (_clips[idx] is null) Count++;
        _clips[idx] = clip;
    }

    /// <summary>Saves this clip bank to a compact binary <c>PZAPDC01</c> file.</summary>
    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write(System.Text.Encoding.ASCII.GetBytes(Magic));
        bw.Write(FormatVersion);
        int n = 0;
        for (int i = 0; i < _clips.Length; i++) if (_clips[i] is not null) n++;
        bw.Write(n);
        for (int i = 0; i < _clips.Length; i++)
        {
            var c = _clips[i];
            if (c is null) continue;
            bw.Write((byte)c.Kind);
            bw.Write(c.Name);
            bw.Write(c.Fps);
            bw.Write(c.FrameCount);
            bw.Write(c.BoneCount);
            for (int f = 0; f < c.FrameCount; f++)
                bw.Write(c.RootYNorm[f]);
            for (int k = 0; k < c.Rotations.Length; k++)
            {
                var q = c.Rotations[k];
                bw.Write(q.X); bw.Write(q.Y); bw.Write(q.Z); bw.Write(q.W);
            }
        }
    }

    /// <summary>Loads a <c>PZAPDC01</c> clip bank; returns null cleanly if the file is missing or malformed.</summary>
    public static PdClipBank? TryLoad(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            var magicBytes = br.ReadBytes(8);
            if (magicBytes.Length != 8 || System.Text.Encoding.ASCII.GetString(magicBytes) != Magic) return null;
            int version = br.ReadInt32();
            if (version != FormatVersion) return null;
            int clipCount = br.ReadInt32();
            if (clipCount <= 0 || clipCount > 16) return null;

            var bank = new PdClipBank { SourcePath = path };
            for (int c = 0; c < clipCount; c++)
            {
                var kind = (PdClipKind)br.ReadByte();
                string name = br.ReadString();
                float fps = br.ReadSingle();
                int frames = br.ReadInt32();
                int bones = br.ReadInt32();
                if (frames <= 0 || frames > 2000 || bones <= 0 || bones > 64 || !float.IsFinite(fps) || fps <= 0f)
                    return null;

                var rootY = new float[frames];
                for (int f = 0; f < frames; f++)
                {
                    float y = br.ReadSingle();
                    rootY[f] = float.IsFinite(y) ? Math.Clamp(y, 0f, 1.25f) : 0f;
                }
                var rots = new Quaternion[frames * bones];
                for (int k = 0; k < rots.Length; k++)
                {
                    float x = br.ReadSingle(), y = br.ReadSingle(), z = br.ReadSingle(), w = br.ReadSingle();
                    var q = new Quaternion(x, y, z, w);
                    rots[k] = RigBuild.Finite(q) ? Quaternion.Normalize(q) : Quaternion.Identity;
                }
                bank.Set(new PdClip(kind, name, fps, frames, bones, rots, rootY));
            }
            return bank.Count > 0 ? bank : null;
        }
        catch
        {
            return null;
        }
    }
}
