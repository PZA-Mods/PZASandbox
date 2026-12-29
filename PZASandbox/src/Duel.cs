// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// A duel written onto the lanes: every blow is met by a guard, dodged or lands and draws blood, all of it clips, so that it can be saved and played anywhere.

using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Combat;

namespace PZA.Sandbox;

public sealed partial class Show
{
    /// <summary>Seconds after the last clip in which the fighters walk back to where they began; the last of them they stand still.</summary>
    public float Back;
    /// <summary>A written scene: who is hit has a clip for it, so the ragdoll stays out of it.</summary>
    public bool Written;
    const float Settled = 0.5f;

    /// <summary>Gives the lanes the time to walk back that they need to start again without a jump.</summary>
    public void Settle(Stage[] stages)
    {
        float far = LastEnd <= 0 ? 0 : Enumerable.Range(0, stages.Length).Select(i => Vector3.Distance(Standing(i, stages[i]) with { Y = 0 }, _base[i] with { Y = 0 })).Max();
        Back = far is < 0.5f or > 80 ? 0 : Math.Clamp(far / 13, 0.6f, 2.4f) + Settled;
    }

    /// <summary>
    /// Writes a duel of about <paramref name="seconds"/> onto the lanes, out of the clips <paramref name="may"/> allows for a lane; the same number gives
    /// the same duel. False, with the reason in <see cref="News"/>, when the two have too few clips for one.
    /// </summary>
    public bool Duel(Stage[] stages, float seconds, int number, Func<int, string, bool> may)
    {
        Clear(stages);
        Line(stages);
        if (stages.Length < 2 || stages.Any(s => s.Fighter is null)) { News = "A duel needs two fighters"; return false; }
        var dice = new Random(number);
        var attacks = new List<LayerDef>[2];
        var guards = new List<LayerDef>[2];
        var stumbles = new List<LayerDef>[2];
        var dodges = new List<LayerDef>[2];
        for (int i = 0; i < 2; i++)
        {
            var f = stages[i].Fighter!;
            LayerDef? Clip(string name) => may(i, name) ? f.Known(data, new ClipRef(name, name)) : null;
            List<LayerDef> Swings(IEnumerable<string> names) => [.. names.Select(Clip).OfType<LayerDef>().DistinctBy(d => d.Clip.Name).Where(d => d.Clip.Length is >= 0.5f and <= 4.2f)];
            attacks[i] = Swings(f.Moves(data).Select(m => m.AnimName));
            // The game itself has two or three swings for a weapon; for a show the other weapons' do as well.
            if (attacks[i].Count is > 0 and < 5) attacks[i] = Swings(attacks[i].Select(d => d.Clip.Name).Concat(data.Techniques.Where(t => t is { IsBlock: false, IsDodge: false, IsProne: false } && t.Kinds != WeaponKinds.Unarmed).Select(t => t.AnimName)));
            dodges[i] = [.. new[] { "dodgeback", "dodgefly" }.Select(Clip).OfType<LayerDef>()];
            guards[i] = [.. f.Guards(data).Select(g => Clip(g.Name)).OfType<LayerDef>().Distinct().Where(d => f.Travel(d, d.Clip.Length).Length() < 4)];
            stumbles[i] = [.. Enumerable.Range(1, 4).SelectMany(n => new[] { $"stumble light {n}", $"stumble medium {n}", $"Stumble_Light{n}", $"Stumble_Medium{n}" }).Append("mid blow light").Select(Clip).OfType<LayerDef>().DistinctBy(d => d.Clip.Name)];
            if (attacks[i].Count > 0 && guards[i].Count + stumbles[i].Count > 0) continue;
            News = $"{Name(i)} has {attacks[i].Count} attacks, {guards[i].Count} guards and {stumbles[i].Count} stumbles to use with that weapon: too few for a duel";
            return false;
        }

        float centre = (_base[0].X + _base[1].X) / 2;
        int lead = dice.Next(2), inRow = 0;
        var used = new Queue<LayerDef>();
        while (LastEnd < seconds - 2)
        {
            // Who is pushed back answers, and nobody has it all to himself.
            float middle = (Standing(0, stages[0]).X + Standing(1, stages[1]).X) / 2 - centre;
            int next = MathF.Abs(middle) > 6 ? (middle > 0 ? 1 : 0) : dice.NextDouble() < 0.72 ? 1 - lead : lead;
            if (next == lead && ++inRow > 1) next = 1 - lead;
            if (next != lead) (lead, inRow) = (next, 0);
            int other = 1 - lead;
            var (me, foe) = (stages[lead], stages[other]);
            var there = Standing(other, foe);
            var way = new Vector3(lead == 0 ? 1 : -1, 0, 0);
            bool made = false;
            float mine = Lanes[lead].Select(b => b.End).DefaultIfEmpty(0).Max(), theirs = Lanes[other].Select(b => b.End).DefaultIfEmpty(0).Max();
            foreach (var def in attacks[lead].OrderBy(d => (used.Contains(d) ? 10 : 0) + dice.NextDouble()))
            {
                double how = dice.NextDouble();
                bool dodge = dodges[other].Count > 0 && how > 0.78, guard = !dodge && guards[other].Count > 0 && (stumbles[other].Count == 0 || how < 0.36);
                var answer = (dodge ? dodges[other] : guard ? guards[other] : stumbles[other]).OrderBy(d => (used.Contains(d) ? 10 : 0) + dice.NextDouble()).First();
                var gives = Vector3.TransformNormal(foe.Fighter!.Travel(answer, answer.Clip.Length), CharacterRigs.Placement(foe.Fighter.Setup, Vector3.Zero, foe.Yaw, 1));
                if (Spot(me, def, there, way, Math.Max(0, Vector3.Dot(gives, way))) is not { } x) continue;
                float walk = Vector3.Distance(x.Spot, Standing(lead, me));
                // A quick answer now and then, else a moment to size each other up. The other must be done with its own clip when the blow lands.
                float start = mine + (dice.NextDouble() < 0.5 ? 0.12f : 0.3f + (float)dice.NextDouble() * 0.6f) + Math.Min(walk / 26f, 1.3f);
                float ahead = dodge ? 0.28f : guard ? 0.25f : 0;
                start = Math.Max(start, theirs + 0.1f + ahead - x.Time);
                Lanes[lead].Add(new Block(Ref(def), start, x.Length) { Place = x.Spot, Rate = x.Rate });
                // A guard is up when the blade comes, who dodges is already moving, a stumble starts with it.
                float rate = dodge ? Fighter.RateOf(Fighter.RecordOf(data, answer, foe.Fighter.Kind)) : 1;
                Lanes[other].Add(new Block(Ref(answer), start + x.Time - ahead, guard ? Math.Max(0.6f, answer.Clip.Length) : answer.Clip.Length / rate) { Guards = guard, Hurt = !guard && !dodge, Rate = rate });
                used.Enqueue(def); used.Enqueue(answer);
                while (used.Count > 5) used.Dequeue();
                made = true;
                break;
            }
            if (!made) { News = $"{Name(lead)} has no attack that reaches {Name(other)}"; return false; }
        }
        Written = true;
        Settle(stages);
        News = $"A duel of {Length:0} seconds is on the lanes. Change it as you like, then Save";
        return true;
    }

    static ClipRef Ref(LayerDef d) => new(d.Clip.Name, d.Clip.Name);

    readonly record struct Swing(Vector3 Spot, float Time, float Rate, float Length);

    /// <summary>
    /// Where a fighter must stand for a swing to land on somebody, when it does and how fast the game plays it; null: it does not suit.
    /// <paramref name="room"/>: how far the other gives way.
    /// </summary>
    Swing? Spot(Stage me, LayerDef def, Vector3 there, Vector3 way, float room = 0)
    {
        var f = me.Fighter!;
        var record = Fighter.RecordOf(data, def, f.Kind);
        // Where the game itself has the blow arrive. An entry nobody filled in says "at the end": then the fastest moment of the blade.
        float? blow = record is { IsBlock: false } r && r.StrikeProgress(1) is > 0.05f and < 0.97f and var part ? part * def.Clip.Length : null;
        if (f.Reach(def, me.Yaw, blow) is not { } reach) return null;
        float far = Vector3.Dot(reach.Point, way);
        if (far is < 11 or > 40 || MathF.Abs(reach.Point.Z) > 7.5f || reach.Point.Y is < 4 or > 24) return null;
        float rate = Fighter.RateOf(record), end = record is { EndProgress: > 0.6f and < 1 } e ? e.EndProgress * def.Clip.Length : def.Clip.Length;
        // Nobody ends up inside the other: a step back if the swing carries that far, as long as the blade still gets there.
        float carried = Vector3.Dot(Vector3.TransformNormal(f.Travel(def, end), CharacterRigs.Placement(f.Setup, Vector3.Zero, me.Yaw, 1)), way);
        float gap = Math.Max(far, carried + 13 - room);
        return gap > far + 4 ? null : new Swing(there - reach.Point with { Y = 0 } - way * (gap - far), reach.Time / rate, rate, end / rate);
    }
}
