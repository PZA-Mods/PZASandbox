// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// What a fighter can do with its weapon: its attacks and guards, how far they reach, and the weapon's own line.

using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Combat;

namespace PZA.Sandbox;

public sealed partial class Fighter
{
    readonly ConcurrentDictionary<(string Name, string? File), LayerDef?> _known = new();
    readonly ConcurrentDictionary<(LayerDef, float?), (Vector3 Point, float Time)?> _reach = new();
    readonly ConcurrentDictionary<LayerDef, Vector3[]> _roots = new(ReferenceEqualityComparer.Instance);
    List<CombatTechnique>? _moves;
    List<ClipRef>? _guards;
    GameDatabase? _db;

    /// <summary>A clip by name, read once; null when this fighter has none.</summary>
    public LayerDef? Known(GameData data, ClipRef clip) => _known.GetOrAdd((clip.Name, clip.File), _ => { try { return Clip(data, clip); } catch (Exception e) when (GameData.BadFile(e)) { return null; } });

    /// <summary>A file was written again: its clips are read anew.</summary>
    public void Forget(string file) { foreach (var k in _known.Keys) if (string.Equals(k.File, file, StringComparison.OrdinalIgnoreCase)) _known.TryRemove(k, out _); }

    public WeaponKinds Kind => Weapon is { } w ? WeaponCategories.AnimationKind(w.GetInt("skill category")) & ~WeaponKinds.OneHanded : WeaponKinds.Unarmed;

    /// <summary>The weapon is in the hand; the stage says so.</summary>
    public bool WeaponOut = true;
    LayerDef? _ready, _steps, _guard;
    bool Ready(LayerDef? d) => d?.Clip.Name is Stand or Walk;
    // The game's own footwork in a fight: these have the legs, the weapon's guard has the rest (Meitou's AnimationSystem, AnimationArea.Lower).
    const string Stand = "stepback short", Walk = "stepback";
    static bool Still(LayerDef? d) => d?.Clip.Name == Stand;

    public LayerDef? Stance(GameData data)
    {
        if (_ready is not null) return _ready;
        _guard = GuardFor(data, Weapon) is { } g ? Known(data, Named(g)) : null;
        return _ready = Known(data, Named(Stand)) ?? Known(data, Named("idle_stand_relax"));
    }
    public LayerDef? Steps(GameData data) => _steps ??= Known(data, Named(Walk));

    /// <summary>The guard the game itself picks for a weapon.</summary>
    static string? GuardFor(GameData data, GameRecord? weapon)
    {
        var lib = data.Library;
        int i = lib.CombatGuard(new AnimationStance { Combat = true, Right = weapon is null ? HandHold.Empty : HandHold.OfCategory(weapon.GetInt("skill category")) }, 0);
        return i < 0 ? null : lib.Definitions[i].Clip;
    }
    static ClipRef Named(string name) => new(name, name);

    public List<CombatTechnique> Moves(GameData data) => _moves ??= [.. data.Techniques.Where(t => t is { IsBlock: false, IsDodge: false, IsStumbleDodge: false, IsProne: false, Chance: > 0 } && (t.Kinds & Kind) != 0 && Known(data, Named(t.AnimName)) is not null)];
    /// <summary>What the game's data says about a clip as a swing or a dodge: the entry for the weapon in the hand, else for any.</summary>
    public static CombatTechnique? RecordOf(GameData data, LayerDef d, WeaponKinds kind) => data.Techniques.Where(t => t.AnimName.Equals(d.Clip.Name, StringComparison.OrdinalIgnoreCase)).OrderBy(t => (t.Kinds & kind) != 0 ? 0 : 1).FirstOrDefault();
    /// <summary>How fast the game plays it.</summary>
    public static float RateOf(CombatTechnique? t) => t is null || !float.IsFinite(t.AnimSpeedMult) ? 1 : Math.Clamp(t.AnimSpeedMult, 0.6f, 2);
    public List<ClipRef> Guards(GameData data) => _guards ??= [.. data.Techniques.Where(t => t is { IsBlock: true, IsDodge: false, IsStumbleDodge: false, Chance: > 0.1f } && !t.AnimName.Contains("dodge", StringComparison.OrdinalIgnoreCase) && (t.Kinds & Kind) != 0).Select(t => Named(t.AnimName)).Distinct().Where(c => Known(data, c) is not null)];

    /// <summary>
    /// How far an attack, dodge or stumble moves the fighter itself by a moment, in its own space. The game leaves this out of the pose and walks the
    /// character by it (Meitou's LayerDef.RootMotionBone); zero for a clip that keeps its movement in the pose.
    /// </summary>
    public Vector3 Shift(LayerDef? def, float time)
    {
        if (def is not { RootMotionBone: >= 0 } || def.Clip.Tracks[def.RootMotionBone] is not { } track || track.Times.Length == 0) return default;
        int k = 0;
        while (k < track.Times.Length - 1 && track.Times[k + 1] < time) k++;
        var at = track.Translation[k];
        if (k < track.Times.Length - 1 && track.Times[k + 1] > track.Times[k]) at = Vector3.Lerp(at, track.Translation[k + 1], Math.Clamp((time - track.Times[k]) / (track.Times[k + 1] - track.Times[k]), 0, 1));
        return (at - track.Translation[0]) with { Y = 0 } * (Setup.Shape?.MovementScale ?? 1);
    }

    /// <summary>How far a clip has carried the body along the ground, in the fighter's own space.</summary>
    public Vector3 Root(LayerDef def, float time) => RootInPose(def, time) + Shift(def, time);

    /// <summary>The same with a clip that goes round again and again.</summary>
    public Vector3 Walked(LayerDef def, float time) => def.Clip.Length <= HeldPose ? default : MathF.Floor(time / def.Clip.Length * 0.9999f) * Shift(def, def.Clip.Length) + Shift(def, time * 0.9999f % def.Clip.Length);
    /// <summary>How far a clip has taken the fighter once it has run for some time.</summary>
    public Vector3 Travel(LayerDef def, float time) => def.Clip.Length <= HeldPose ? default : RootInPose(def, Math.Min(time, def.Clip.Length)) - RootInPose(def, 0) + Walked(def, time);

    public Vector3 RootInPose(LayerDef def, float time)
    {
        const int Steps = 24;
        var all = _roots.GetOrAdd(def, d =>
        {
            var s = Rig.Rent();
            var at = new Vector3[Steps + 1];
            for (int k = 0; k <= Steps; k++)
            {
                s.PoseDerived(Setup.Shape, [new ActiveLayer(d, d.Clip.Length * k / Steps * 0.9999f, 1) { Loops = false }], overrides: null, pitch: (0f, 0f));
                at[k] = s.DerivedPosition[0] with { Y = 0 };
            }
            Rig.Return(s);
            return at;
        });
        if (def.Clip.Length <= HeldPose) return all[0];
        float x = Math.Clamp(time / def.Clip.Length, 0, 1) * Steps;
        int i = Math.Min((int)x, Steps - 1);
        return Vector3.Lerp(all[i], all[i + 1], x - i);
    }

    // ---- The weapon's line ----------------------------------------------------------------------------------------------------------------

    /// <summary>The part of the weapon in the hand, and how far its blade runs along its own y.</summary>
    (int Part, float Low, float Tip)? Held => _held ??= FindHeld();
    (int, float, float)? _held;

    (int, float, float)? FindHeld()
    {
        (int, float, float)? best = null;
        for (int i = 0; i < Parts.Count; i++)
        {
            var p = Parts[i];
            if (p.WeaponRecord is null || !Visible(p, true) || p.Shown is not (WeaponShown.Drawn or WeaponShown.BackDrawn) || p.Point != "hands") continue;
            float tip = p.Vertices.Max(v => v.Position.Y);
            if (best is null || tip > best.Value.Item3) best = (i, Math.Min(1.5f, tip * 0.2f), tip);
        }
        return best;
    }

    /// <summary>The blade from the handle to the tip, by a bone's place; without a weapon the fist or foot that is farthest out.</summary>
    public (Vector3 Low, Vector3 Tip)? BladeOf(Func<int, Matrix4x4, Matrix4x4> tag, bool drawn, Func<int, Vector3> bone)
    {
        if (drawn && Held is { } h)
        {
            var m = tag(Parts[h.Part].Bone, Parts[h.Part].Offset);
            return (Vector3.Transform(new Vector3(0, h.Low, 0), m), Vector3.Transform(new Vector3(0, h.Tip, 0), m));
        }
        (Vector3, Vector3)? far = null;
        float most = -1;
        foreach (var (end, before) in new[] { ("Bip01 R Hand", "Bip01 R Forearm"), ("Bip01 L Hand", "Bip01 L Forearm"), ("Bip01 R Toe0", "Bip01 R Foot"), ("Bip01 L Toe0", "Bip01 L Foot") })
        {
            if (!BoneMap.TryGetValue(end, out int e) || !BoneMap.TryGetValue(before, out int b)) continue;
            Vector3 p = bone(e), q = bone(b);
            float along = Vector3.Dot(p - bone(0), Ahead) + (end.Contains("Toe") ? p.Y * 0.4f - 3 : 0);
            if (along > most) (most, far) = (along, (Vector3.Lerp(q, p, 0.7f), p + Vector3.Normalize(p - q) * 0.8f));
        }
        return far;
    }

    /// <summary>Where a swing's blade is when it goes fastest in front of the fighter, turned to a yaw, and when that is.</summary>
    /// <param name="blow">The second when the game itself has the blow arrive, if its record says so.</param>
    public (Vector3 Point, float Time)? Reach(LayerDef def, float yaw, float? blow = null)
    {
        var found = _reach.GetOrAdd((def, blow), key =>
        {
            const int Steps = 40;
            var d = key.Item1;
            var s = Rig.Rent();
            (Vector3, float)? best = null;
            float top = key.Item2 is null ? 25 : 0;
            Vector3? last = null;
            // What a clip does in its first moments is only the way out of the last one.
            for (int k = key.Item2 is null ? 4 : Steps + 1; k <= Steps; k++)
            {
                float t = d.Clip.Length * k / Steps * 0.9999f;
                s.PoseDerived(Setup.Shape, Layers(d, t, false, 0), overrides: null, pitch: (0f, 0f));
                if (BladeOf(s.TagTransform, true, i => s.DerivedPosition[i]) is not { } b) break;
                if (last is { } l && Vector3.Distance(l, b.Tip) / (d.Clip.Length / Steps) is var speed && Vector3.Dot(b.Tip - s.DerivedPosition[0], Ahead) > 5 && speed > top)
                    (top, best) = (speed, (Vector3.Lerp(b.Low, b.Tip, 0.7f) + Shift(d, t) - Root(d, 0), t));
                last = b.Tip;
            }
            if (key.Item2 is { } hits)
            {
                float t = Math.Clamp(hits, 0, d.Clip.Length * 0.9999f);
                s.PoseDerived(Setup.Shape, Layers(d, t, false, 0), overrides: null, pitch: (0f, 0f));
                if (BladeOf(s.TagTransform, true, i => s.DerivedPosition[i]) is { } b) best = (Vector3.Lerp(b.Low, b.Tip, 0.7f) + Shift(d, t) - Root(d, 0), t);
            }
            Rig.Return(s);
            return best;
        });
        return found is { } f ? (Vector3.Transform(f.Point, CharacterRigs.Placement(Setup, Vector3.Zero, yaw, 1)), f.Time) : null;
    }

    // ---- The hold -------------------------------------------------------------------------------------------------------------------------

    /// <summary>Puts the weapon into the game's own hold in clips that leave it at the skeleton's rest place by the wrist.</summary>
    public static bool CorrectHold = true;
    static readonly Vector3 s_hold = new(1.007f, 0.197f, -0.292f);
    static readonly Quaternion s_turn = Quaternion.Normalize(new(0.0715f, 0.5473f, -0.0107f, 0.8338f));

    readonly ConcurrentDictionary<LayerDef, LayerDef> _corrected = new(ReferenceEqualityComparer.Instance);
    /// <summary>Whether a clip left the weapon at the wrist and was put right here.</summary>
    public bool HoldCorrected(LayerDef d) => _corrected.ContainsKey(d);
    /// <summary>With the weapon away the file's own hand shows.</summary>
    LayerDef? AsHeld(LayerDef? d) => d is null ? null : WeaponOut ? _guard is { } g && Ready(d) ? _legs.GetOrAdd((d, g), x => Without(x.Item1, x.Item2)) : d : _corrected.TryGetValue(d, out var own) ? own : d;
    readonly ConcurrentDictionary<(LayerDef, LayerDef), LayerDef> _legs = new();
    bool Moves(LayerDef d, string bone) => Rig.Handle(bone) is not { } h || d.Clip.Tracks[h] is not null && !(d.Excluded is { } e && e[h]);

    /// <summary>A clip without the bones another one moves: the guard has the arms and the body to itself, as in the game.</summary>
    static LayerDef Without(LayerDef d, LayerDef other)
    {
        var no = new bool[d.Clip.Tracks.Length];
        for (int h = 0; h < no.Length; h++) no[h] = d.Excluded is { } e && e[h] || other.Clip.Tracks[h] is not null && !(other.Excluded is { } o && o[h]);
        return new LayerDef(d.Clip, no, d.Override, d.Label, d.RootMotionBone);
    }

    LayerDef WithHold(LayerDef d)
    {
        if (!CorrectHold || Weapon is null || Rig.Handle("Bip01 Prop2") is not { } prop || Rig.Handle("Bip01 R Hand") is not { } hand || Rig.Parent[prop] != hand) return d;
        var tracks = d.Clip.Tracks;
        if (prop >= tracks.Length || tracks[hand] is null || d.Excluded is { } no && no[hand]) return d;
        if (tracks[prop] is { } t && t.Translation.Any(x => x.Length() > 0.2f)) return d;
        var bone = Rig.ByHandle[prop]!;
        var all = (BoneTrack?[])tracks.Clone();
        all[prop] = new BoneTrack([0], [s_hold - bone.Position], [Quaternion.Normalize(Quaternion.Inverse(bone.Orientation) * s_turn)], [Vector3.One]);
        // And the fingers close on the handle as they do in the game's guard.
        if (Rig.Layer(_db!, "sword ready")?.Clip.Tracks is { } fist)
            foreach (var b in Rig.Skeleton.Bones)
                if (b.Name.StartsWith("Bip01 R Finger", StringComparison.Ordinal) && Rig.Handle(b.Name) is { } h && fist[h] is { } f)
                    all[h] = new BoneTrack([0], [f.Translation[0]], [f.Rotation[0]], [f.Scale[0]]);
        var right = new LayerDef(new AnimationClip(d.Clip.Name, d.Clip.Length, all), d.Excluded, d.Override, d.Label, d.RootMotionBone);
        _corrected[right] = d;
        return right;
    }
}
