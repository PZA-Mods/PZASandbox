// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The moment on stage: a fighter, the clip it plays, the ground, and Active Ragdoll's own code reacting to hits. No drawing in here.

using System.Numerics;
using Meitou.Data.Characters;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.Sandbox;

/// <summary>A blow on a body part.</summary>
public sealed record Blow(string Bone, Vector3 Direction, float Damage, bool Projectile);

public sealed class Stage : IDisposable
{
    const long Key = 1;

    readonly GameData _data;
    ActiveRagdollWorld _world = new();
    ActiveRagdollDriver _driver;
    readonly Queue<Blow> _blows = [];
    BonePose? _pose, _before, _shown;
    bool _hasPose, _hadPose;
    float _pending, _breath;
    LeafDrive? _leaf;
    GearSwing? _gear;
    Matrix4x4[] _attach = [];
    public LeafDrive? Cloth => _leaf;
    WeaponStanceKind _stance;
    LayerDef? _old;
    float _oldTime, _mix = 1;
    bool _driven;

    /// <summary>The lanes' word on what to show in this moment: a clip at a time, and the one it comes from.</summary>
    public void Drive(LayerDef? clip, float time, LayerDef? old, float oldTime, float mix, bool loops) => (Clip, ClipTime, _old, _oldTime, _mix, Loops, _driven) = (clip, time, old, oldTime, mix, loops, true);

    /// <summary>Back to playing one clip by itself.</summary>
    public void Release() { (_old, _mix, _driven) = (null, 1, false); if (ClipRef is { } c) SetClip(c); }

    /// <summary>The weapon's line in the world, as the body holds it now.</summary>
    public (Vector3 Low, Vector3 Tip)? Blade()
    {
        if (Fighter is not { } f || BonePosition.Length == 0) return null;
        var b = f.BladeOf((h, o) => _attach[f.Parts.FindIndex(p => p.Bone == h && p.Offset == o)], WeaponDrawn, h => BonePosition[h]);
        return b is { } x ? (Vector3.Transform(x.Low, Placement), Vector3.Transform(x.Tip, Placement)) : null;
    }

    public Fighter? Fighter { get; private set; }
    public Arena Arena { get; private set; } = Arena.Flat();
    public ClipRef? ClipRef { get; private set; }
    public LayerDef? Clip { get; private set; }
    public ActiveRagdollTuning Tuning { get; init; } = new();

    public float ClipTime;
    public bool Loops = true, ClipFrozen, WeaponDrawn = true;
    public Vector3 Position;
    public float Yaw;
    /// <summary>The last blow, for hitting again.</summary>
    public Blow? LastBlow { get; private set; }
    /// <summary>Knocked out and not told to get up yet.</summary>
    public bool Down { get; private set; }

    /// <summary>By bone handle: skinning matrices and where each bone stands, in the fighter's own space, after <see cref="Update"/>.</summary>
    public Matrix4x4[] Skin { get; private set; } = [];
    public Matrix4x4[] PartWorld { get; private set; } = [];
    public Vector3[] BonePosition { get; private set; } = [];
    public Quaternion[] BoneRotation { get; private set; } = [];
    /// <summary>The same bones as the clip alone has them.</summary>
    public Vector3[] ClipBonePosition { get; private set; } = [];
    public Matrix4x4 Placement { get; private set; } = Matrix4x4.Identity;

    /// <summary>For the self-check: hands the ragdoll a rest pose with the body sliders in it. The mod (0.10.1) hands it one without.</summary>
    public bool RestWithShape;

    /// <summary>How far the ragdoll's bodies are from the same parts of the visible body, in centimetres: the mean, and the worst with its name.</summary>
    public (float Mean, float Worst, string Bone)? BodyOffsets()
    {
        if (Fighter is not { } f || Debug is not { } d) return null;
        var at = Segments(f, BonePosition).ToDictionary(x => x.Spec.BoneName, x => (x.A + x.B) / 2);
        var all = d.Bodies.Where(b => at.ContainsKey(b.Bone)).Select(b => (b.Bone, Off: Vector3.Distance(b.Position, at[b.Bone]) * 10)).ToList();
        if (all.Count == 0) return null;
        var worst = all.MaxBy(x => x.Off);
        return (all.Average(x => x.Off), worst.Off, worst.Bone);
    }

    public string? RagdollFolder { get; }
    public string ClipBankNote { get; private set; } = "";

    public Stage(GameData data, string? ragdollFolder = null)
    {
        _data = data;
        RagdollFolder = ragdollFolder;
        _driver = NewWorld();
    }

    ActiveRagdollDriver NewWorld()
    {
        _world = new ActiveRagdollWorld { MaxActiveRigs = 4 };
        // The same clip bank the installed mod loads, when it is there.
        if (RagdollFolder is { } folder)
        {
            var bank = Path.Combine(folder, "data", "pd_clips.bin");
            if (!File.Exists(bank)) bank = Path.Combine(folder, "pd_clips.bin");
            _world.ClipBank = PdClipBank.TryLoad(bank);
            var policy = Path.Combine(folder, "smp_policy.bin");
            if (File.Exists(policy)) try { _world.SmpPolicy = SmpPolicy.Load(policy); } catch (Exception e) when (e is IOException or InvalidDataException) { }
        }
        ClipBankNote = _world.ClipBank is { } b ? $"{b.Count} fall and get-up clips" : "no fall and get-up clips";
        Arena.BuildBepu(_world);
        return new ActiveRagdollDriver(_world) { DebugEnabled = true };
    }

    public bool HasPolicy => _world.SmpPolicy is not null;
    public ActiveRagdollRig? RagdollRig => _world.TryGetRig(Key, out var r) ? r : null;
    public RigDebugSnapshot? Debug => _driver.DebugFrame is { Length: > 0 } d ? d[0] : null;
    public float GroundUnder(Vector3 p) => _world.TryGroundHeight(p.X, p.Z, p.Y + 30f, 4000f, out float y) ? y : float.NaN;

    /// <summary>What the ragdoll is doing, in words.</summary>
    public string State => RagdollRig is not { } rig ? "Animation only" : rig.Mode switch
    {
        ActiveRagdollMode.GuidedCollapse => "Knocked out",
        ActiveRagdollMode.BalanceLoss => "Losing balance",
        ActiveRagdollMode.GettingUp => "Getting up",
        _ => "Reacting on its feet",
    };

    public void SetArena(Arena arena)
    {
        Arena = arena;
        _world.Dispose();
        _driver = NewWorld();
        Reset();
        var at = arena.Spawn;
        float ground = GroundUnder(at);
        Position = float.IsFinite(ground) ? at with { Y = ground } : at;
        NewCloth();
    }

    public void SetFighter(Fighter fighter)
    {
        Reset();
        Fighter = fighter;
        int n = fighter.Rig.BoneCount;
        Skin = new Matrix4x4[n];
        BonePosition = new Vector3[n]; BoneRotation = new Quaternion[n]; ClipBonePosition = new Vector3[n];
        PartWorld = new Matrix4x4[fighter.Parts.Count];
        _attach = new Matrix4x4[fighter.Parts.Count];
        (_pose, _before, _shown) = (new BonePose(n), new BonePose(n), new BonePose(n));
        NewCloth();
        (_old, _mix) = (null, 1);
        if (ClipRef is { } c && !SetClip(c, true)) Clip = null;
    }

    /// <summary>LEAF's cloth at rest again (a new fighter, a new place).</summary>
    void NewCloth()
    {
        _leaf?.Dispose();
        _leaf = Fighter is { Leaf: { } look } f ? new LeafDrive(f, look) : null;
        _gear = Fighter is { GearSwings: true } g ? new GearSwing(g) : null;
    }

    /// <summary>Garments LEAF stopped after a fault.</summary>
    public int ClothStopped => _leaf?.Stopped ?? 0;

    /// <summary>Plays a clip; false when this fighter cannot. <paramref name="keepTime"/>: a clip exported again goes on where it was.</summary>
    public bool SetClip(ClipRef clip, bool keepTime = false)
    {
        if (Fighter is null) { ClipRef = clip; return true; }
        LayerDef? def;
        try { def = Fighter.Clip(_data, clip); }
        catch (Exception e) when (GameData.BadFile(e)) { return false; }
        if (def is null) return false;
        (ClipRef, Clip) = (clip, def);
        ClipTime = keepTime ? Math.Min(ClipTime, def.Clip.Length) : 0;
        return true;
    }

    public void Reset()
    {
        _driver.ClearRigs();
        _blows.Clear();
        (_hasPose, _hadPose, Down, _pending) = (false, false, false, 0);
    }

    public void Hit(Blow blow)
    {
        if (blow.Direction.LengthSquared() < 1e-6f || !float.IsFinite(blow.Direction.LengthSquared()) || _blows.Count >= 16) return;
        LastBlow = blow with { Direction = Vector3.Normalize(blow.Direction) };
        _blows.Enqueue(LastBlow);
    }

    /// <summary>Knocks the fighter out as the game does: a blow, then the guided collapse.</summary>
    public void KnockOut(Vector3 direction, float damage)
    {
        Hit(LastBlow is { } b ? b with { Damage = damage } : new Blow("Bip01 Spine2", direction, damage, false));
        Down = true;
    }

    public void GetUp()
    {
        Down = false;
        if (RagdollRig is { Mode: ActiveRagdollMode.GuidedCollapse } rig) rig.ExitCollapse();
    }

    /// <summary>
    /// Moves time on by <paramref name="dt"/> game seconds (0: only poses). Hits go the mod's own way: the pose is handed over, the rig is built from
    /// it, the blow lands, the world steps and the pose comes back.
    /// </summary>
    public void Update(float dt)
    {
        if (Fighter is not { } f) return;
        if (!_driven && !ClipFrozen && Clip is { } c && c.Clip.Length > 0)
        {
            ClipTime += dt;
            if (ClipTime > c.Clip.Length) ClipTime = Loops ? ClipTime % c.Clip.Length : c.Clip.Length;
        }

        Placement = CharacterRigs.Placement(f.Setup, Position, Yaw, 1);
        _stance = !WeaponDrawn || f.Weapon is null ? WeaponStanceKind.Unarmed
            : f.Parts.Any(p => ReferenceEquals(p.WeaponRecord, f.Weapon) && p.Shown == WeaponShown.BackDrawn) ? WeaponStanceKind.TwoHanded : WeaponStanceKind.OneHanded;

        _breath += dt;
        f.WeaponOut = WeaponDrawn;
        var s = f.Rig.Rent();
        try
        {
            // The mod's physics moves in whole steps of 1/60 s. Each step is run here at its own moment, and the picture is blended between
            // the last two, so the body moves evenly at any frame rate and in slow motion (it shows at most 1/60 s behind).
            _pending += Math.Min(dt, 0.1f);
            while (_pending >= Tick)
            {
                _pending -= Tick;
                float back = ClipFrozen ? 0 : _pending;
                s.PoseDerived(f.Setup.Shape, f.Layers(Clip, TimeBack(back), Loops, _breath - _pending, _old, _oldTime, _mix), overrides: null, pitch: (0f, 0f));
                Matrix4x4.Decompose(Placement, out _, out var rootRot, out var rootPos);
                _driver.SubmitMasterPose(Key, f.BoneMap, f.Rig.Parent, f.RestRotation, RestWithShape ? f.ShapedRestPosition : f.RestPosition, f.Rig.BoneCount, rootPos, rootRot, s.DerivedRotation, s.DerivedPosition);
                _driver.RunFrame(Tick, world => BeforeStep(world, f));
                (_before, _pose) = (_pose, _before);
                _hadPose = _hasPose;
                _hasPose = _driver.TryCopyPose(Key, _pose!);
            }
            if (_hasPose) Between(_hadPose ? _before! : _pose!, _pose!, _pending / Tick, _shown!);

            var layers = f.Layers(Clip, ClipTime, Loops, _breath, _old, _oldTime, _mix);
            s.PoseDerived(f.Setup.Shape, layers, overrides: null, pitch: (0f, 0f));
            Array.Copy(s.DerivedPosition, ClipBonePosition, ClipBonePosition.Length);
            s.PoseDerived(f.Setup.Shape, layers, overrides: _hasPose ? _shown : null, pitch: (0f, 0f));
            s.WriteSkin(Skin);
            _gear?.Step(s, Placement, dt);
            for (int i = 0; i < f.Parts.Count; i++)
                if (f.Parts[i] is { Bone: >= 0 } p) _attach[i] = s.TagTransform(p.Bone, _gear?.Offset(i, p) ?? p.Offset);
            try { _leaf?.Step(Skin, Placement, dt, _attach, WeaponDrawn); }
            catch (Exception e) when (e is TypeLoadException or MissingMemberException) { (_leaf, LeafDoor.Missing) = (null, "this LEAF is made for another Meitou: " + e.Message); }
            Array.Copy(s.DerivedPosition, BonePosition, BonePosition.Length);
            Array.Copy(s.DerivedRotation, BoneRotation, BoneRotation.Length);
            for (int i = 0; i < f.Parts.Count; i++)
                PartWorld[i] = f.Parts[i].Bone < 0 ? Placement : _attach[i] * Placement;
        }
        finally { f.Rig.Return(s); }
    }

    /// <summary>One step of the mod's physics.</summary>
    const float Tick = ActiveRagdollWorld.FixedSubstepDt;

    /// <summary>The clip's time a moment ago.</summary>
    float TimeBack(float ago)
    {
        if (Clip is not { } c || c.Clip.Length <= 0) return ClipTime;
        float t = ClipTime - ago;
        return t >= 0 ? t : Loops ? t + c.Clip.Length : 0;
    }

    static void Between(BonePose a, BonePose b, float t, BonePose to)
    {
        to.Weight = a.Weight + (b.Weight - a.Weight) * t;
        for (int i = 0; i < b.Set.Length; i++)
        {
            to.Set[i] = b.Set[i];
            bool both = a.Set[i] && b.Set[i];
            to.Rotation[i] = both ? Quaternion.Slerp(a.Rotation[i], b.Rotation[i], t) : b.Rotation[i];
            to.Position[i] = both ? Vector3.Lerp(a.Position[i], b.Position[i], t) : b.Position[i];
        }
    }

    void BeforeStep(ActiveRagdollWorld world, Fighter f)
    {
        foreach (var r in world.Rigs) r.Tuning = Tuning;
        int waiting = _blows.Count;
        for (int i = 0; i < waiting; i++)
        {
            if (!world.TryGetRig(Key, out var rig))
            {
                _driver.Want(Key);
                if (_driver.TryBuild(Key) is not { } build) return;   // the pose comes next frame
                build.RaceProfile = HumanoidRaceProfile.From(f.Look.Race.Name, f.Look.Female, 1f);
                if (world.GetOrCreateRig(Key, Position, build) is not { } made) { _blows.Clear(); return; }
                rig = made;
            }
            rig.SetWeaponStance(_stance);
            rig.Tuning = Tuning;
            var b = _blows.Dequeue();
            rig.ApplyHitImpulse(b.Bone, b.Direction, b.Damage, Tuning.RecoverySeconds, b.Projectile);
        }
        if (Down && RagdollRig is { } down)
        {
            down.KeepAlive(1f);
            if (down.Mode != ActiveRagdollMode.GuidedCollapse)
                down.TriggerGuidedCollapse(down.LastHitDirection, Math.Clamp(down.LastHitStrength * 80f, 20f, 100f));
        }
    }

    // ---- Picking ------------------------------------------------------------------------------------------------------------------------

    /// <summary>The body part a ray meets first, by the ragdoll's own segments, and where; null when it misses.</summary>
    public (string Bone, Vector3 Point)? Pick(Vector3 origin, Vector3 direction)
    {
        if (Fighter is not { } f) return null;
        (string, Vector3)? best = null;
        float nearest = float.MaxValue;
        foreach (var (spec, a, b) in Segments(f, BonePosition))
        {
            float t = RaySegment(origin, direction, a, b, out float distance, out var point);
            if (t <= 0 || distance > spec.Radius * 1.15f || t >= nearest) continue;
            (nearest, best) = (t, (spec.BoneName, point));
        }
        return best;
    }

    /// <summary>The ragdoll's segments laid over a set of bones, in the world.</summary>
    public IEnumerable<(RigSegmentSpec Spec, Vector3 A, Vector3 B)> Segments(Fighter f, Vector3[] bones)
    {
        foreach (var spec in HumanoidRigSpec.Humanoid)
        {
            if (!f.BoneMap.TryGetValue(spec.BoneName, out int h)) continue;
            var a = bones[h];
            Vector3 b;
            if (spec.EndBoneName is { } end && f.BoneMap.TryGetValue(end, out int e)) b = bones[e];
            else
            {
                int parent = f.Rig.Parent[h];
                var along = parent >= 0 ? a - bones[parent] : Vector3.UnitY;
                b = a + (along.LengthSquared() > 1e-6f ? Vector3.Normalize(along) : Vector3.UnitY) * spec.FixedLength;
            }
            yield return (spec, Vector3.Transform(a, Placement), Vector3.Transform(b, Placement));
        }
    }

    /// <summary>Closest approach of a ray (unit direction) and a segment: the ray's length there, with the distance and the point.</summary>
    static float RaySegment(Vector3 o, Vector3 d, Vector3 a, Vector3 b, out float distance, out Vector3 point)
    {
        var u = b - a;
        var w = o - a;
        float uu = u.LengthSquared(), du = Vector3.Dot(d, u), dw = Vector3.Dot(d, w), uw = Vector3.Dot(u, w);
        float den = uu - du * du;
        float s = uu < 1e-8f ? 0 : den < 1e-6f ? Math.Clamp(uw / uu, 0, 1) : Math.Clamp((uw - du * dw) / den, 0, 1);
        var on = a + u * s;
        float t = Vector3.Dot(on - o, d);
        point = o + d * t;
        distance = Vector3.Distance(point, on);
        return t;
    }

    public void Dispose() => _world.Dispose();
}
