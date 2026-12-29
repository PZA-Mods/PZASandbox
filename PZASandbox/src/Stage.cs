// PZA Sandbox. Author: PZA. Licence: GPLv3 or later.
// The moment on stage: a fighter, the clip it plays, the ground, and Active Ragdoll's own code reacting to hits. No drawing in here.

using System.Numerics;
using Meitou.Data.Characters;
using PZA.ActiveRagdoll.Meitou;
using PZA.ActiveRagdoll.Meitou.Core;
using PZA.Motion.Meitou;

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

    /// <summary>Someone beside the fighters brings its own layers; null: the clip's.</summary>
    public ActiveLayer[]? Own;

    /// <summary>Back to playing one clip by itself.</summary>
    /// <summary>The layers of this moment, for writing them down.</summary>
    public ActiveLayer[] LayersAt(float breath) => Fighter!.Layers(Clip, ClipTime, Loops, breath, _old, _oldTime, _mix);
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
    /// <summary>How bloody the fighter looks, 0..1.</summary>
    public float Blood;
    public float Yaw, Scale = 1;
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
    public string State => _own is not null ? (_waking ? "Getting up" : "Knocked out: Meitou's own ragdoll") : RagdollRig is not { } rig ? Placed switch
    {
        (true, true) => "Feet placed, leaning " + LeanWords,
        (true, false) => "Feet placed on the ground",
        (false, true) => "Leaning " + LeanWords,
        _ => "Animation only",
    } : rig.Mode switch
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
        _soles = null;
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
        EndOwn();
        _driver.ClearRigs();
        _blows.Clear();
        (_hasPose, _hadPose, Down, _pending, _landed) = (false, false, false, 0, null);
        Ungrounded();
    }

    public void Hit(Blow blow)
    {
        if (_own is not null) return;   // Meitou's ragdoll has the body: the game's hits on someone down are not shown here
        if (blow.Direction.LengthSquared() < 1e-6f || !float.IsFinite(blow.Direction.LengthSquared()) || _blows.Count >= 16) return;
        LastBlow = blow with { Direction = Vector3.Normalize(blow.Direction) };
        _blows.Enqueue(LastBlow);
    }

    /// <summary>Knocks the fighter out as the game does: a blow, then the guided collapse.</summary>
    public void KnockOut(Vector3 direction, float damage, bool own = true)
    {
        if (own && OwnRagdolls && !Down && StartOwn(direction, damage, null)) return;
        Hit(LastBlow is { } b ? b with { Damage = damage } : new Blow("Bip01 Spine2", direction, damage, false));
        Down = true;
    }

    public void GetUp()
    {
        if (_own is { } own) { own.WakeUp(); _waking = true; return; }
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
        if (_own is not null) OwnStep(dt);
        if (_rise > 0) _rise = MathF.Max(0, _rise - dt);
        if (!_driven && !ClipFrozen && Clip is { } c && c.Clip.Length > 0)
        {
            ClipTime += dt;
            if (ClipTime > c.Clip.Length) ClipTime = Loops ? ClipTime % c.Clip.Length : c.Clip.Length;
        }

        Placement = CharacterRigs.Placement(f.Setup, Position, Yaw, Scale);
        _stance = !WeaponDrawn || f.Weapon is null ? WeaponStanceKind.Unarmed
            : f.Parts.Any(p => ReferenceEquals(p.WeaponRecord, f.Weapon) && p.Shown == WeaponShown.BackDrawn) ? WeaponStanceKind.TwoHanded : WeaponStanceKind.OneHanded;

        _breath += dt;
        f.WeaponOut = WeaponDrawn;
        var s = f.Rig.Rent();
        try
        {
            // The mod's physics moves in whole steps of 1/60 s. Each step is run here at its own moment, and the picture is blended between
            // the last two, so the body moves evenly at any frame rate and in slow motion (it shows at most 1/60 s behind).
            if (_own is null) _pending += Math.Min(dt, 0.1f);
            while (_pending >= Tick)
            {
                _pending -= Tick;
                float back = ClipFrozen ? 0 : _pending;
                s.PoseDerived(f.Setup.Shape, Own ?? f.Layers(Clip, TimeBack(back), Loops, _breath - _pending, _old, _oldTime, _mix), overrides: null, pitch: (0f, 0f));
                Matrix4x4.Decompose(Placement, out _, out var rootRot, out var rootPos);
                _driver.SubmitMasterPose(Key, f.BoneMap, f.Rig.Parent, f.RestRotation, RestWithShape ? f.ShapedRestPosition : f.RestPosition, f.Rig.BoneCount, rootPos, rootRot, s.DerivedRotation, s.DerivedPosition);
                _driver.RunFrame(Tick, world => BeforeStep(world, f));
                (_before, _pose) = (_pose, _before);
                _hadPose = _hasPose;
                _hasPose = _driver.TryCopyPose(Key, _pose!);
            }
            if (_hasPose) Between(_hadPose ? _before! : _pose!, _pose!, _pending / Tick, _shown!);

            var layers = Own ?? f.Layers(Clip, ClipTime, Loops, _breath, _old, _oldTime, _mix);
            s.PoseDerived(f.Setup.Shape, layers, overrides: null, pitch: (0f, 0f));
            Array.Copy(s.DerivedPosition, ClipBonePosition, ClipBonePosition.Length);
            s.PoseDerived(f.Setup.Shape, layers, overrides: _own is not null || _rise > 0 ? OwnShown() : _hasPose ? _shown : OnTheGround(f, layers, dt), pitch: (0f, 0f));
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

    // ---- Meitou's own ragdoll: what a knock-out is handed to in the game -----------------------------------------------------------------------

    /// <summary>Knock-outs are Meitou's own ragdoll, as in the game; off: Active Ragdoll's guided collapse alone.</summary>
    public static bool OwnRagdolls = true;
    /// <summary>What else is underfoot beside the arena (a building's floor): from a point, no farther down than that.</summary>
    public Func<Vector3, float, (float Y, Vector3 Normal)?>? Floor;
    /// <summary>What Meitou's ragdoll bumps into beside the ground: the triangles between two corners (X and Z), three points each.</summary>
    public Func<Vector3, Vector3, IEnumerable<Vector3>>? Solid;
    /// <summary>How it moves by itself, units a second: a knock-out starts with it.</summary>
    public Vector3 Motion;
    /// <summary>It got up from Meitou's ragdoll, where that came to lie.</summary>
    public Action? Stood;
    /// <summary>Meitou's ragdoll has the body now.</summary>
    public bool OwnHas => _own is not null;
    public string OwnSays => _own is null ? "" : _waking ? "getting up" : _own.Says?.Split('\n')[0] ?? "starting";

    OwnRagdoll? _own;
    int[] _ownMap = [];
    BonePose? _ownA, _ownB, _ownShown;
    (Vector3 At, float Yaw) _ownWasAt, _ownAt;
    bool _ownAny, _waking;
    float _rise, _ownAge;
    /// <summary>Getting up blends from the ragdoll to the clip over this long (Meitou's RagdollSystem.GetUpBlend).</summary>
    const float Rise = 0.75f;

    /// <summary>The ground under a point: the arena's, or a floor when one is nearer under it; NaN: none within reach.</summary>
    public float Height(Vector3 p, float up = 6)
    {
        float y = _world.TryGroundHeight(p.X, p.Z, p.Y + up, 4000f, out float g) ? g : float.NaN;
        return Floor?.Invoke(p with { Y = p.Y + up }, 80) is { } f && !(y > f.Y) ? f.Y : y;
    }

    /// <summary>Whether something solid is in the way of a step from a point.</summary>
    public bool Blocked(Vector3 at, Vector3 way, float far)
    {
        foreach (float high in (ReadOnlySpan<float>)[4.5f, 11f])
            if (_world.TryRaycast(at with { Y = at.Y + high }, way, far, out _, out var n) && MathF.Abs(n.Y) < 0.7f) return true;
        return false;
    }

    static readonly int[] s_boxSides = [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3];
    IEnumerable<Vector3> ArenaSolid(Vector3 lo, Vector3 hi)
    {
        // The blocks a studio ground is made of, with their upright sides: Meitou's ground alone is a grid of heights, 40 cm apart.
        foreach (var b in Arena.Boxes)
        {
            if (b.Size.X > 1000 && b.Size.Z > 1000) continue;
            Vector3 P(int k) => b.Centre + Vector3.Transform(new Vector3((k & 1) == 0 ? -b.Size.X : b.Size.X, (k & 2) == 0 ? -b.Size.Y : b.Size.Y, (k & 4) == 0 ? -b.Size.Z : b.Size.Z) / 2, b.Rot);
            foreach (int k in s_boxSides) yield return P(k);
        }
        if (Arena is not { MeshVerts: { } v, MeshTris: { } t, Name: "wall" or "roof" }) yield break;
        foreach (int i in t) yield return v[i];
    }

    /// <summary>Thrown off its feet, as PZA's WASD Control throws whoever walks off a ledge: Meitou's ragdoll, with its own motion and this push.</summary>
    public bool Tumble(Vector3 push) => StartOwn(default, 0, push);
    /// <summary>The ragdoll lies still.</summary>
    public bool OwnAtRest => _own is { AtRest: true };

    /// <summary>A touch-down at a velocity (a fall has Y below 0), graded by PZA's Motion as the game grades it; the tier's name.</summary>
    public string Land(Vector3 velocity)
    {
        var plan = LandingRules.Plan(velocity, Scale);
        if (!plan.Valid) return "Invalid";
        if (plan.Tier == LandingTier.Knockdown) { Motion = velocity with { Y = 0 }; if (!Tumble(default)) KnockOut(velocity, 40, false); }
        else if (plan.Tier != LandingTier.None) _landed = velocity;
        return plan.Tier.ToString();
    }
    Vector3? _landed;

    bool StartOwn(Vector3 direction, float damage, Vector3? push)
    {
        if (Fighter is not { Look: { Animal: null } look } f) return false;
        try
        {
            var ground = new StageGround((x, z, near) => Height(new(x, near, z)) is var y && float.IsFinite(y) ? y : near - 3000, (lo, hi) => Solid?.Invoke(lo, hi) ?? ArenaSolid(lo, hi));
            string record = (f.Spec.Outfit ?? _data.Outfits.Select(o => o.Record).First(r => r is not null))!.StringId;
            var own = new OwnRagdoll(_data, look, record, ground, Position, Yaw);
            if (push is { } thrown) own.Throw(Motion, thrown, null, 1e6f); else own.KnockOut(Motion, direction, damage, LastBlow?.Bone, 1e6f);
            _driver.ClearRigs();
            _blows.Clear();
            (_hasPose, _hadPose, _pending) = (false, false, 0);
            int n = f.Rig.BoneCount;
            var plain = _data.Rigs.For(look)?.Rig.Skeleton.Bones;
            _ownMap = plain is null ? [] : [.. plain.Select(b => f.BoneMap.TryGetValue(b.Name, out int h) ? h : -1)];
            (_own, _ownA, _ownB, _ownShown) = (own, new BonePose(n), new BonePose(n), new BonePose(n));
            (_ownAny, _waking, _rise, _ownAge, Down) = (false, false, 0, 0, true);
            _ownWasAt = _ownAt = (Position, Yaw);
            Ungrounded();
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or ArgumentException or NullReferenceException or IOException) { OwnFault = e.Message; return false; }
    }
    /// <summary>Why Meitou's ragdoll did not start, when it did not.</summary>
    public string? OwnFault { get; private set; }

    void EndOwn()
    {
        _own?.Dispose();
        (_own, _waking, _rise) = (null, false, 0);
    }

    void OwnStep(float dt)
    {
        var own = _own!;
        _ownAge += dt;
        own.Advance(dt, () =>
        {
            (_ownA, _ownB) = (_ownB, _ownA);
            _ownWasAt = _ownAt;
            _ownAt = (own.Position, own.Yaw);
            if (own.Pose is { } p && p.Set.Length == _ownMap.Length)
            {
                // Meitou's pose is of the body's plain skeleton; the fighter's has the bones of what it wears as well.
                void Take(BonePose to)
                {
                    Array.Clear(to.Set);
                    for (int i = 0; i < _ownMap.Length; i++)
                        if (_ownMap[i] is >= 0 and var h && p.Set[i]) (to.Set[h], to.Rotation[h], to.Position[h]) = (true, p.Rotation[i], p.Position[i]);
                    to.Weight = 1;
                }
                Take(_ownB!);
                if (!_ownAny) { _ownWasAt = _ownAt; Take(_ownA!); }
                _ownAny = true;
            }
        });
        if (_ownAny)
        {
            float t = own.Between;
            Position = Vector3.Lerp(_ownWasAt.At, _ownAt.At, t);
            Yaw = _ownWasAt.Yaw + MathF.IEEERemainder(_ownAt.Yaw - _ownWasAt.Yaw, MathF.Tau) * t;
            Between(_ownA!, _ownB!, t, _ownShown!);
        }
        // Woken: Meitou stands it where the body lies, and the pose goes back to the clip.
        if (_waking && !own.Whole || !_ownAny && _ownAge > 1.5f)
        {
            if (!_ownAny) OwnFault = $"Meitou made no ragdoll of this body (its pose has {own.Pose?.Set.Length.ToString() ?? "no"} bones, its plain skeleton {_ownMap.Length})";
            (Position, Yaw) = (own.Position, own.Yaw);
            if (Height(Position, 8) is var stands && float.IsFinite(stands)) Position = Position with { Y = stands };
            bool had = _ownAny;
            EndOwn();
            (Down, _rise) = (false, had ? Rise : 0);
            Ungrounded();
            Stood?.Invoke();
        }
    }

    /// <summary>The ragdoll's pose while it has the body, fading out after it got up.</summary>
    BonePose? OwnShown()
    {
        if (_ownShown is not { } p || !_ownAny) return null;
        if (_own is null) p.Weight = _rise / Rise * (_rise / Rise) * (3 - 2 * _rise / Rise);
        return p;
    }

    // ---- Active Ragdoll's layers for whoever is in no hit reaction: feet on the ground it stands on, hips and lean in a turn ------------------

    /// <summary>Foot placement and the lean into turns, as the mod does them in the game; off: the clip alone.</summary>
    public static bool Grounded = true;
    /// <summary>What the mod's layers changed in the last pose.</summary>
    public (bool Feet, bool Turn) Placed { get; private set; }
    /// <summary>How far the body leans into its turn and how far the hips trail, in degrees.</summary>
    public (float Lean, float Hips) Turning => (_turnNow.LeanAngleRad * 180 / MathF.PI, _turnNow.HipLagRad * 180 / MathF.PI);
    /// <summary>How far the mod moved the pelvis and each foot, in the game's units.</summary>
    public (float Pelvis, float Left, float Right) Feet => (_feetNow.PelvisOffset, _feetNow.LeftFootTargetY, _feetNow.RightFootTargetY);
    string LeanWords => $"{Turning.Lean:0} degrees into the turn";

    FootIkState _feetState;
    TurnHipState _turnState;
    TickMotion _motion;
    FootIkOutput _feetNow;
    TurnHipOutput _turnNow;
    long _tick;
    float _tickTime;
    BonePose? _placed;
    (int Left, int Right)? _soles;

    /// <summary>It was put somewhere else: nothing of that counts as movement.</summary>
    public void Settle() => Ungrounded();

    void Ungrounded() => (_feetState, _turnState, _motion, _feetNow, _turnNow, _tickTime, Placed) = (default, default, default, default, default, 0, default);

    /// <summary>The pose the mod's own drivers make of these layers here, as its game side does for a character without a rig; null: the clip stays as it is.</summary>
    BonePose? OnTheGround(Fighter f, ActiveLayer[] layers, float dt)
    {
        if (!Grounded || f.Look.Animal is not null || Down) { Ungrounded(); return null; }
        _soles ??= f.BoneMap.TryGetValue("Bip01 L Foot", out int l) && f.BoneMap.TryGetValue("Bip01 R Foot", out int r) ? (l, r) : (-1, -1);
        if (_soles is not ({ } left and >= 0, { } right)) return null;
        if (dt > 0)
        {
            // How it moves, read 30 times a second as the game's own positions step.
            for (_tickTime += dt; _tickTime >= TickMotion.TickSeconds; _tickTime -= TickMotion.TickSeconds) _motion.Update(++_tick, Position);
            _turnNow = TurnHipRules.StepWith(ref _turnState, _motion.Acceleration, Yaw, dt);

            // The ground under heel and toe of each foot, where the clip has them.
            var ahead = new Vector3(MathF.Sin(Yaw), 0, MathF.Cos(Yaw));
            (bool, float, Vector3) Under(int foot)
            {
                var at = Vector3.Transform(ClipBonePosition[foot], Placement);
                const float Heel = -0.45f, Toe = 0.95f;
                float from = Position.Y + 6.5f;
                bool h = Surface(at.X + ahead.X * Heel, at.Z + ahead.Z * Heel, from, out float hy, out var hn);
                bool t = Surface(at.X + ahead.X * Toe, at.Z + ahead.Z * Toe, from, out float ty, out var tn);
                return FootIkRules.CombineHeelToe(h, hy, hn, t, ty, tn, ahead, Toe - Heel);
            }
            var (lh, ly, ln) = Under(left);
            var (rh, ry, rn) = Under(right);
            _feetNow = FootIkRules.Step(ref _feetState, Position.Y, Yaw, lh, ly, ln, rh, ry, rn, dt);
        }
        if (_placed?.Set.Length != f.Rig.BoneCount) _placed = new BonePose(f.Rig.BoneCount);
        bool turn = _turnNow.Active && TurnHipDriver.ApplyOutput(_turnNow, f.Rig, f.Setup.Shape, layers, 0f, _placed, yieldLegIk: false);
        bool feet = _feetNow.Active && FootIkDriver.ApplyOutput(0, _feetNow, f.Rig, f.Setup.Shape, layers, 0f, _placed, composeOnExisting: turn);
        Placed = (feet, turn);
        return feet || turn ? _placed : null;
    }

    /// <summary>The surface under a foot: the arena's, or a floor's when that is the higher one.</summary>
    bool Surface(float x, float z, float from, out float y, out Vector3 normal)
    {
        bool any = _world.TryGroundSurface(x, z, from, 14f, out y, out normal);
        if (Floor?.Invoke(new(x, from, z), 14f) is { } f && !(any && y > f.Y)) (any, y, normal) = (true, f.Y, f.Normal);
        return any;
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
        ActiveRagdollRig? Rig()
        {
            if (world.TryGetRig(Key, out var rig)) return rig;
            _driver.Want(Key);
            if (_driver.TryBuild(Key) is not { } build) return null;   // the pose comes next frame
            build.RaceProfile = HumanoidRaceProfile.From(f.Look.Race.Name, f.Look.Female, 1f);
            if (world.GetOrCreateRig(Key, Position, build) is not { } made) { _blows.Clear(); _landed = null; }
            return world.TryGetRig(Key, out rig) ? rig : null;
        }
        if (_landed is { } fell)
        {
            if (Rig() is not { } lands) return;
            lands.SetWeaponStance(_stance);
            lands.Tuning = Tuning;
            lands.ApplyLanding(LandingRules.Plan(fell, Scale));
            _landed = null;
        }
        int waiting = _blows.Count;
        for (int i = 0; i < waiting; i++)
        {
            if (Rig() is not { } rig) return;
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

    public void Dispose() { _own?.Dispose(); _world.Dispose(); }
}
