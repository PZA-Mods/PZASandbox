// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
namespace PZA.Sandbox;

/// <summary>Gathers clip files as they are written, so that a batch of exports counts as one event.</summary>
public sealed class Exports
{
    /// <summary>Seconds without a write before a file, and the batch, counts as finished; and the longest a running batch waits.</summary>
    public const double Quiet = 0.7, Longest = 4;

    readonly Dictionary<string, double> _written = new(StringComparer.OrdinalIgnoreCase);
    double _first = double.NaN;

    public bool Waiting => _written.Count > 0;

    public void Wrote(string path, double now)
    {
        if (double.IsNaN(_first)) _first = now;
        _written[path] = now;
    }

    /// <summary>The finished files, once the writing pauses or the batch has waited long enough; null: not yet.</summary>
    public string[]? Take(double now)
    {
        if (_written.Count == 0 || (now - _written.Values.Max() < Quiet && now - _first < Longest)) return null;
        string[] done = [.. _written.Where(w => now - w.Value >= Quiet).Select(w => w.Key)];
        foreach (var d in done) _written.Remove(d);
        _first = _written.Count > 0 ? now : double.NaN;
        return done;
    }

    /// <summary>The file to put on the fighter: the one playing already when it was written again, else a single new one if wanted.
    /// None while a fight or the lanes run.</summary>
    public static string? ToPlay(string[] files, string? playing, bool wanted, bool show) =>
        show ? null : playing ?? (wanted && files.Length == 1 ? files[0] : null);
}
