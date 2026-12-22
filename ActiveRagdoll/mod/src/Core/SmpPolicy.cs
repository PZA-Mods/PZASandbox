// PZA's Active Ragdoll Prototype for Meitou: pure-C# zero-alloc SIMD MLP evaluator for SMP (Score-Matching Motion Priors) policies.
// Author: PZA. Licence: GPLv3 or later.
// Reads flat float32 "PZASMP01" binaries exported by tools/smp/export_policy_bin.py (no PyTorch/ONNX runtime dependency).
// Evaluates obs -> hidden1 -> hidden2 -> action at 30 Hz (every 2nd 60 Hz physics step) with zero GC allocations.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PZA.ActiveRagdoll.Meitou.Core;

public enum SmpActivation : uint
{
    ReLU = 0,
    SiLU = 1,
    Tanh = 2,
}

public sealed class SmpPolicy
{
    public const float ObsClip = 5f;
    public const float ActionClip = MathF.PI;

    static ReadOnlySpan<byte> Magic => "PZASMP01"u8;

    public int ObsDim { get; }
    public int Hidden1 { get; }
    public int Hidden2 { get; }
    public int ActionDim { get; }
    public SmpActivation Activation { get; }

    /// <summary>Required scratch float length for zero-allocation <see cref="Evaluate"/>.</summary>
    public int ScratchLength => ObsDim + Hidden1 + Hidden2;

    readonly float[] _obsMean;
    readonly float[] _obsInvStd;
    readonly float[] _w1, _b1;
    readonly float[] _w2, _b2;
    readonly float[] _w3, _b3;
    readonly float[] _actOffset;
    readonly float[] _actScale;

    public SmpPolicy(
        int obsDim, int hidden1, int hidden2, int actionDim, SmpActivation activation,
        float[] obsMean, float[] obsInvStd,
        float[] w1, float[] b1, float[] w2, float[] b2, float[] w3, float[] b3,
        float[] actOffset, float[] actScale)
    {
        if (obsDim <= 0 || hidden1 <= 0 || hidden2 <= 0 || actionDim <= 0)
            throw new ArgumentOutOfRangeException(nameof(obsDim), "Policy dimensions must be positive.");
        if (obsMean.Length != obsDim || obsInvStd.Length != obsDim
            || w1.Length != hidden1 * obsDim || b1.Length != hidden1
            || w2.Length != hidden2 * hidden1 || b2.Length != hidden2
            || w3.Length != actionDim * hidden2 || b3.Length != actionDim
            || actOffset.Length != actionDim || actScale.Length != actionDim)
            throw new ArgumentException("Policy weight array sizes do not match declared dimensions.");

        ObsDim = obsDim; Hidden1 = hidden1; Hidden2 = hidden2; ActionDim = actionDim; Activation = activation;
        _obsMean = obsMean; _obsInvStd = obsInvStd;
        _w1 = w1; _b1 = b1; _w2 = w2; _b2 = b2; _w3 = w3; _b3 = b3;
        _actOffset = actOffset; _actScale = actScale;
    }

    /// <summary>Loads a flat float32 PZASMP01 policy file and validates every weight is finite.</summary>
    public static SmpPolicy Load(string path) => Load(File.ReadAllBytes(path));

    public static SmpPolicy Load(ReadOnlySpan<byte> data)
    {
        if (data.Length < 28 || !data[..8].SequenceEqual(Magic))
            throw new InvalidDataException("Not a valid PZASMP01 policy binary.");

        int obsDim = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        int h1 = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        int h2 = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
        int actDim = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(20, 4));
        var act = (SmpActivation)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(24, 4));
        if (obsDim <= 0 || obsDim > 4096 || h1 <= 0 || h1 > 4096 || h2 <= 0 || h2 > 4096 || actDim <= 0 || actDim > 512)
            throw new InvalidDataException($"Unsupported PZASMP01 dimensions: {obsDim}->{h1}->{h2}->{actDim}.");
        if (act > SmpActivation.Tanh)
            throw new InvalidDataException($"Unknown PZASMP01 activation id {(uint)act}.");

        long totalFloats = (long)obsDim * 2 + (long)h1 * obsDim + h1 + (long)h2 * h1 + h2 + (long)actDim * h2 + actDim * 3L;
        if (data.Length != 28 + totalFloats * 4)
            throw new InvalidDataException($"PZASMP01 byte length mismatch: got {data.Length}, expected {28 + totalFloats * 4}.");

        var floats = MemoryMarshal.Cast<byte, float>(data[28..]);
        for (int i = 0; i < floats.Length; i++)
            if (!float.IsFinite(floats[i]))
                throw new InvalidDataException($"Non-finite weight at float index {i}.");

        int off = 0;
        static float[] Take(ReadOnlySpan<float> src, ref int o, int n) { var arr = src.Slice(o, n).ToArray(); o += n; return arr; }

        return new SmpPolicy(
            obsDim, h1, h2, actDim, act,
            Take(floats, ref off, obsDim), Take(floats, ref off, obsDim),
            Take(floats, ref off, h1 * obsDim), Take(floats, ref off, h1),
            Take(floats, ref off, h2 * h1), Take(floats, ref off, h2),
            Take(floats, ref off, actDim * h2), Take(floats, ref off, actDim),
            Take(floats, ref off, actDim), Take(floats, ref off, actDim));
    }

    /// <summary>
    /// Zero-allocation SIMD forward pass: normalizes <paramref name="obs"/>, runs 2 hidden layers + linear head,
    /// rescales and clamps actions to [-pi, pi]. NaN/Inf inputs are safely zeroed.
    /// </summary>
    public void Evaluate(ReadOnlySpan<float> obs, Span<float> action, Span<float> scratch)
    {
        if (obs.Length < ObsDim) throw new ArgumentException("obs span too short.", nameof(obs));
        if (action.Length < ActionDim) throw new ArgumentException("action span too short.", nameof(action));
        if (scratch.Length < ScratchLength) throw new ArgumentException("scratch span too short.", nameof(scratch));

        Span<float> normObs = scratch[..ObsDim];
        Span<float> a1 = scratch.Slice(ObsDim, Hidden1);
        Span<float> a2 = scratch.Slice(ObsDim + Hidden1, Hidden2);

        // 1. Normalize & clip observations (matching MimicKit RunningMeanStd)
        for (int i = 0; i < ObsDim; i++)
        {
            float x = obs[i];
            if (!float.IsFinite(x)) { normObs[i] = 0f; continue; }
            normObs[i] = Math.Clamp((x - _obsMean[i]) * _obsInvStd[i], -ObsClip, ObsClip);
        }

        // 2. Hidden layer 1 + activation
        MatVecAddSimd(_w1, _b1, normObs, a1);
        ApplyActivation(a1, Activation);

        // 3. Hidden layer 2 + activation
        MatVecAddSimd(_w2, _b2, a1, a2);
        ApplyActivation(a2, Activation);

        // 4. Linear output head + denormalize & safety clamp
        MatVecAddSimd(_w3, _b3, a2, action[..ActionDim]);
        for (int i = 0; i < ActionDim; i++)
        {
            float y = action[i] * _actScale[i] + _actOffset[i];
            action[i] = float.IsFinite(y) ? Math.Clamp(y, -ActionClip, ActionClip) : 0f;
        }
    }

    /// <summary>Scalar double-precision reference forward pass for offline SIMD parity verification.</summary>
    public void EvaluateScalarReference(ReadOnlySpan<float> obs, Span<float> action)
    {
        var norm = new double[ObsDim];
        for (int i = 0; i < ObsDim; i++)
        {
            double x = float.IsFinite(obs[i]) ? obs[i] : 0.0;
            norm[i] = Math.Clamp((x - _obsMean[i]) * _obsInvStd[i], -ObsClip, ObsClip);
        }
        var h1 = new double[Hidden1];
        for (int r = 0; r < Hidden1; r++)
        {
            double sum = _b1[r];
            int row = r * ObsDim;
            for (int c = 0; c < ObsDim; c++) sum += _w1[row + c] * norm[c];
            h1[r] = ActDouble(sum, Activation);
        }
        var h2 = new double[Hidden2];
        for (int r = 0; r < Hidden2; r++)
        {
            double sum = _b2[r];
            int row = r * Hidden1;
            for (int c = 0; c < Hidden1; c++) sum += _w2[row + c] * h1[c];
            h2[r] = ActDouble(sum, Activation);
        }
        for (int r = 0; r < ActionDim; r++)
        {
            double sum = _b3[r];
            int row = r * Hidden2;
            for (int c = 0; c < Hidden2; c++) sum += _w3[row + c] * h2[c];
            double y = sum * _actScale[r] + _actOffset[r];
            action[r] = double.IsFinite(y) ? (float)Math.Clamp(y, -ActionClip, ActionClip) : 0f;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void MatVecAddSimd(float[] weights, float[] bias, ReadOnlySpan<float> x, Span<float> dst)
    {
        int rows = dst.Length;
        int cols = x.Length;
        int vecLen = Vector<float>.Count;
        int vecEnd = cols - (cols % vecLen);
        ReadOnlySpan<float> wSpan = weights;

        for (int r = 0; r < rows; r++)
        {
            ReadOnlySpan<float> row = wSpan.Slice(r * cols, cols);
            var acc = Vector<float>.Zero;
            int c = 0;
            for (; c < vecEnd; c += vecLen)
                acc += new Vector<float>(row.Slice(c, vecLen)) * new Vector<float>(x.Slice(c, vecLen));

            float sum = bias[r] + Vector.Sum(acc);
            for (; c < cols; c++)
                sum += row[c] * x[c];
            dst[r] = sum;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void ApplyActivation(Span<float> v, SmpActivation act)
    {
        switch (act)
        {
            case SmpActivation.ReLU:
                for (int i = 0; i < v.Length; i++)
                    if (v[i] < 0f) v[i] = 0f;
                break;
            case SmpActivation.SiLU:
                for (int i = 0; i < v.Length; i++)
                {
                    float x = v[i];
                    v[i] = x / (1f + MathF.Exp(-x));
                }
                break;
            case SmpActivation.Tanh:
                for (int i = 0; i < v.Length; i++)
                    v[i] = MathF.Tanh(v[i]);
                break;
        }
    }

    static double ActDouble(double x, SmpActivation act) => act switch
    {
        SmpActivation.ReLU => x > 0.0 ? x : 0.0,
        SmpActivation.SiLU => x / (1.0 + Math.Exp(-x)),
        _ => Math.Tanh(x),
    };
}
