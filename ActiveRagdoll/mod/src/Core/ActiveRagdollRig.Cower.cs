// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.12.0: self-protection. Three reflexes that shape the targets the muscles pull toward:
//  - head guard: repeated blows to the head bring the free hands up over it, the trunk hunched, until they stop;
//  - curl: a character that is down but awake pulls the knees up and covers its head;
//  - kneel: a hard blow to the belly or a leg drops it to its knees (one knee for a leg); it stands up again by itself, and a hard blow
//    meanwhile topples it. The kneel is a pose the standing rig is pulled into and out of, so nothing jumps on the way down or up.
// A character that is swinging, blocking, dodging or walking keeps the game's animation: none of this covers it.

using System.Numerics;

namespace PZA.ActiveRagdoll.Meitou.Core;

public sealed partial class ActiveRagdollRig
{
    /// <summary>Head guards raised, curls on the ground, kneels (one knee, two knees), kneels cut short by the character's own move, and
    /// kneels toppled by a blow, all rigs.</summary>
    public static long TotalHeadGuards, TotalCurls, TotalKneelsOne, TotalKneelsTwo, TotalKneelsCut, TotalKneelsToppled;

    bool _ownMove;
    /// <summary>The character plays a move of its own (a swing, block or dodge) or is walking: the reflexes here let go and none starts.</summary>
    public void SetOwnMove(bool on, string why = "its own move") { _ownMove = on; _ownMoveWhy = why; }
    string _ownMoveWhy = "";

    /// <summary>Kneels and head guards that were due but did not start because of the character's own move, all rigs.</summary>
    public static long TotalHeldBack;

    void RecallFight()
    {
        if (!_world.Recall(CharacterKey, out float wear, out float head, out float cooldown, out float knock, out float ago)) return;
        _wear = MathF.Max(0f, wear - ago * WearFade);
        _headPressure = MathF.Max(0f, head - ago * GuardMemory);
        _kneelCooldown = MathF.Max(0f, cooldown - ago);
        _knockCooldown = MathF.Max(0f, knock - ago);
    }

    // ---- head guard -------------------------------------------------------------------------------------------------------------------

    const float GuardOn = 1.30f, GuardOff = 0.45f, GuardMemory = 0.12f, GuardDecay = 0.42f, GuardRise = 0.18f, GuardFall = 0.35f, GuardMaxSeconds = 3f;
    float _headPressure, _guardT, _guardHeld;
    bool _guardUp;
    /// <summary>How far the hands are up over the head, 0..1.</summary>
    public float HeadGuardWeight => SmoothStep(_guardT);

    void NoteHeadPressure(WoundKind kind, float damage)
    {
        float share = kind switch { WoundKind.Head => 1f, WoundKind.Chest => 0.2f, _ => 0.1f };
        _headPressure = MathF.Min(2.2f, _headPressure + share * Math.Clamp(damage / 22f, 0.35f, 1.2f));
        if (_headPressure >= GuardOn && !_guardUp && _ownMove) TotalHeldBack++;
        _wear = MathF.Min(1.5f, _wear + Math.Clamp(damage, 0f, 150f) / 100f / MathF.Max(0.5f, RaceProfile.BalanceThresholdScale));
    }

    void UpdateHeadGuard(float dt)
    {
        _headPressure = MathF.Max(0f, _headPressure - dt * (_guardUp ? GuardDecay : GuardMemory));   // two solid blows some seconds apart are enough
        // Going over: the hands are for the ground now, not for the head.
        bool goingOver = _excursion > 0.45f * MathF.Max(1f, Tuning.BalanceThreshold * RaceProfile.BalanceThresholdScale);
        bool letGo = _ownMove || goingOver;
        if (!_guardUp && _headPressure >= GuardOn && !letGo && Tuning.SelfProtection)
        {
            _guardUp = true; _guardHeld = 0f;
            TotalHeadGuards++;
            Ev($"{Id} covers its head (pressure {_headPressure:0.00}, {WeaponStance})");
        }
        if (_guardUp)
        {
            _guardHeld += dt;
            if (_headPressure <= GuardOff || letGo || _guardHeld > GuardMaxSeconds) { _guardUp = false; _headPressure = MathF.Min(_headPressure, GuardOff); }
        }
        _guardT = _guardUp ? MathF.Min(1f, _guardT + dt / GuardRise) : MathF.Max(0f, _guardT - dt / (letGo ? 0.12f : GuardFall));
        if (_guardT > 0f) _reactionRemaining = MathF.Max(_reactionRemaining, 0.10f);
    }

    void ApplyHeadGuard()
    {
        float w = HeadGuardWeight;
        if (w <= 0.02f) return;
        FindArms();
        Turn("Bip01 Spine1", 0.13f * w, 0.8f * w);
        Turn("Bip01 Spine2", 0.13f * w, 0.8f * w);
        Turn("Bip01 Neck", 0.14f * w, 0.85f * w);
        Turn("Bip01 Head", 0.14f * w, 0.85f * w);
        CoverHead(w, WeaponStance == WeaponStanceKind.Unarmed ? 2 : WeaponStance == WeaponStanceKind.OneHanded ? 1 : 0);
    }

    /// <summary>The hands (0, the left one, or both) over the brow, elbows forward, wherever the head's target is.</summary>
    void CoverHead(float w, int hands)
    {
        if (hands == 0 || !_byName.TryGetValue("Bip01 Head", out int h)) return;
        var head = _segments[h];
        Vector3 up = head.TargetModelPosition - head.TargetJointPosition;
        up = up.LengthSquared() > 1e-4f ? Vector3.Normalize(up) : Vector3.UnitY;
        Vector3 side = Vector3.UnitX, front = Vector3.Cross(side, up);
        front = front.LengthSquared() > 1e-4f ? Vector3.Normalize(front) : Vector3.UnitZ;
        for (int a = 0; a < hands; a++)
        {
            float s = a == 0 ? 1f : -1f;
            Vector3 point = head.TargetModelPosition + up * 0.7f + front * 1.5f + side * (s * (hands == 2 ? 0.8f : 0.2f));
            Reach(_arms[a], point, w, front * 2.2f + side * (s * 1.4f) - up * 1.2f);
        }
    }

    // ---- curl on the ground ----------------------------------------------------------------------------------------------------------

    const float CurlRise = 0.28f, CurlAfterSeconds = 0.40f, CurlExtraSeconds = 0.4f;
    bool _curlWanted, _curlCounted;
    float _curlT;
    /// <summary>How far a downed, conscious body is curled up, 0..1.</summary>
    public float CurlWeight => Mode == ActiveRagdollMode.BalanceLoss ? SmoothStep(_curlT) : 0f;

    /// <summary>At the start of a fall: a blow to the head, chest or belly just before it makes the body curl once it is down.</summary>
    void PlanCurl()
    {
        _curlT = 0f; _curlCounted = false;
        _gameFall = false;
        _fellAt = _rootWorldPos; _carriedOff = false; _knockCooldown = KnockCooldownSeconds;
        _curlWanted = SecondsSinceHit < 1.5f && LastHitStrength >= 0.25f && ClassifyWound(LastHitBone) is WoundKind.Head or WoundKind.Chest or WoundKind.Stomach;
    }

    /// <summary>How long this fall lasts before the get-up; a curled-up body stays down a little longer.</summary>
    float GroundSeconds => _carriedOff ? 0f : _rolling ? float.MaxValue : MathF.Max(_rollEnd > 0f ? _rollEnd + RollRestSeconds : 0f, _gameFall ? _gameGround : MathF.Max(0.4f, Tuning.FallSeconds * _fallShare) + (_curlCounted ? CurlExtraSeconds : 0f));

    void UpdateCurl(float dt)
    {
        // The arms brace the fall first; the curl waits for the ground.
        bool landed = _timeInState > CurlAfterSeconds && (!Bracing || _timeInState > CurlAfterSeconds + 0.25f);
        float left = GroundSeconds - _timeInState;
        bool on = _curlWanted && landed && left > 0.12f && Tuning.SelfProtection;
        _curlT = on ? MathF.Min(1f, _curlT + dt / CurlRise) : MathF.Max(0f, _curlT - dt / 0.2f);
        float w = SmoothStep(_curlT);
        if (w <= 0.02f) return;
        if (!_curlCounted) { _curlCounted = true; TotalCurls++; Ev($"{Id} curls up on the ground ({ClassifyWound(LastHitBone)})"); }
        FindArms(); FindLegs();

        // The whole pose is built in model space on the animation's targets; the muscles only take the angles between the bodies from it, so it
        // comes out the same whichever way the body lies. No pins: the ground carries it.
        const float tone = 0.6f;
        Turn("Bip01 Spine", 0.24f * w, tone * w);
        Turn("Bip01 Spine1", 0.24f * w, tone * w);
        Turn("Bip01 Spine2", 0.22f * w, tone * w);
        Turn("Bip01 Neck", 0.24f * w, tone * w);
        Turn("Bip01 Head", 0.24f * w, tone * w);
        for (int s = 0; s < 2; s++)
        {
            if (!LegOk(s)) continue;
            Vector3 hip = _segments[_legs[s].Thigh].TargetJointPosition;
            float x = s == 0 ? 0.3f : -0.3f, more = s == 0 ? 0f : 0.5f;   // one knee a little higher than the other
            Reach(_legs[s], hip + new Vector3(x, -0.9f + more, 2.0f + more), w, new Vector3(x, 2.6f, 2.4f));
            Tone(_legs[s].Thigh, 0.95f * w, 0f); Tone(_legs[s].Calf, 0.95f * w, 0f);
        }
        CoverHead(w, 2);
        for (int a = 0; a < 2; a++) if (_arms[a].Thigh >= 0) { Tone(_arms[a].Thigh, tone * w, 0f); Tone(_arms[a].Calf, tone * w, 0f); }
    }

    // ---- knocked over (0.13.0) --------------------------------------------------------------------------------------------------------

    // Measured fights: hits of 22-27 (light) and 40-53 (heavy); the balance itself never came near a fall in either. So a heavy hit on a
    // worn-down character knocks it over outright. Rare on purpose: the game has the character on its feet all along.
    public const float KnockWear = 0.9f, KnockDamageFresh = 45f, KnockDamageWorn = 32f, KnockCooldownSeconds = 15f;
    public const float WearKeptByFall = 0.4f;
    const float KnockPush = 9f, CarriedTooFar = 6f, CarriedTooFarUnknown = 20f, ShortestFallSeconds = 0.8f;
    float _knockCooldown;
    Vector3 _fellAt;
    bool _carriedOff;
    /// <summary>Falls from one heavy hit, and falls cut short because the character had moved on, all rigs.</summary>
    public static long TotalKnockedOver, TotalFallsCut;

    /// <summary>The hit it takes at this wear: less the more worn down.</summary>
    public static float KnockDamage(float wear) => KnockDamageFresh + (KnockDamageWorn - KnockDamageFresh) * Math.Clamp((wear - KnockWear) / 0.6f, 0f, 1f);

    bool TryKnockOver(string bone, float damage, Vector3 worldDirection, float stagger)
    {
        if (Tuning.GameFalls || !Tuning.HeavyHitFalls || Landing || _knockCooldown > 0f || _wear < KnockWear || damage < KnockDamage(_wear)) return false;
        // 0.21.0: where the game tells how long it holds the character, a fall only when there is time for it, whatever the character was doing.
        if (stagger >= FallNeedsHold) { TotalKnockedOver++; HeldFall(bone, damage, worldDirection, stagger, byRule: false); return true; }
        if (stagger >= 0f) { TotalNotHeld++; return false; }
        if (_ownMove) { TotalHeldBack++; return false; }
        TotalKnockedOver++;
        Log?.Invoke($"ActiveRagdoll: {Id} KNOCKED OVER by a hit on '{bone}' (damage {damage:0.0}, wear {_wear:0.00})");   // rare: never thinned out
        _wear *= WearKeptByFall;
        EnterBalanceLoss();
        ThrowDown(worldDirection);
        return true;
    }

    /// <summary>A push over the way the blow went, at the start of a fall.</summary>
    void ThrowDown(Vector3 worldDirection)
    {
        // Over the way the blow went: the upper body is thrown, the legs are left behind.
        Vector3 push = worldDirection with { Y = 0f };
        if (push.LengthSquared() < 1e-4f || !RigBuild.Finite(push)) return;
        push = Vector3.Normalize(push) * KnockPush;
        var sim = _world.Simulation;
        foreach (var seg in _segments)
        {
            var body = sim.Bodies.GetBodyReference(seg.Body);
            body.Velocity.Linear += push * (seg.Spec.UpperBody ? 1f : 0.25f);
        }
    }

    // ---- held by the game (0.21.0) ----------------------------------------------------------------------------------------------------

    /// <summary>How long the game must hold its character for a fall and a get-up to fit in.</summary>
    public const float FallNeedsHold = 2f;
    const float LongestGround = 6f;
    bool _gameFall, _gameHeld, _holdKnown;
    float _gameGround;
    /// <summary>The game holds this character in a stagger, until <see cref="ReleaseHold"/>: it moves only by the stagger's own push.</summary>
    public bool GameHeld => _gameHeld;
    /// <summary>Falls timed by the game's hold, those the game let go of early, and knock-overs not shown because the game would have walked off.</summary>
    public static long TotalGameFalls, TotalGameFallsLetGo, TotalNotHeld;

    /// <summary>The game holds this character for this long: down now, and back up as the hold ends.</summary>
    void HeldFall(string bone, float damage, Vector3 worldDirection, float holdSeconds, bool byRule)
    {
        TotalGameFalls++;
        Log?.Invoke($"ActiveRagdoll: {Id} {(byRule ? "KNOCKED DOWN IN THE GAME" : "KNOCKED OVER")} by a hit on '{bone}' (damage {damage:0.0}, wear {_wear:0.00}, in {Mode}, the game holds it {holdSeconds:0.00} s)");
        _wear *= WearKeptByFall;
        bool lying = Mode == ActiveRagdollMode.BalanceLoss;
        if (!lying) EnterBalanceLoss(knockedBack: Mode == ActiveRagdollMode.GettingUp);
        _gameFall = _gameHeld = _holdKnown = true;
        _gameGround = (lying ? _timeInState : 0f) + Math.Clamp(holdSeconds - MathF.Max(0.35f, Tuning.GetUpSeconds) * 1.18f, 0.5f, LongestGround);
        if (!lying) ThrowDown(worldDirection);
    }

    /// <summary>The game let go of its character: a body still down gets up now, and from here on the character may walk off again.</summary>
    public void ReleaseHold()
    {
        if (!_gameHeld) return;
        _gameHeld = false;
        _fellAt = _kneelAt = _rootWorldPos;
        if (Mode != ActiveRagdollMode.BalanceLoss || !_gameFall || _timeInState >= _gameGround) return;
        _gameGround = MathF.Max(0.4f, _timeInState);
        TotalGameFallsLetGo++;
        Ev($"{Id} let go by the game {_timeInState:0.00} s after falling: gets up");
    }

    /// <summary>A fallen character that the game has walked away from under its body gets up now instead of being dragged along.</summary>
    void UpdateCarriedOff()
    {
        if (_carriedOff || _gameHeld || _timeInState < ShortestFallSeconds || !Tuning.HeavyHitFalls) return;
        Vector3 off = (_rootWorldPos - _fellAt) with { Y = 0f };
        // Not told of the staggers (a joined game): their push alone goes up to 1.8 m.
        float far = _holdKnown ? CarriedTooFar : CarriedTooFarUnknown;
        if (off.LengthSquared() < far * far) return;
        _carriedOff = true;
        TotalFallsCut++;
        Ev($"{Id} gets up early, {_timeInState:0.00} s after falling: the character has moved on {off.Length() / 10f:0.0} m");
    }

    // ---- kneel -----------------------------------------------------------------------------------------------------------------------

    /// <summary>A blow of this damage to the belly or a leg brings a character to its knees once this much wear is on it.</summary>
    public const float KneelDamage = 16f, KneelWear = 0.6f, KneelToppleDamage = 20f;
    // The load behind the balance fades in half a second; measured fights (22-25 a hit, one every 4 s or so) never built any. Wear is the slow
    // memory of the same punishment: about the fourth solid hit of a fight can bring somebody down.
    public const float WearFade = 0.03f;
    const float WearKeptByKneel = 0.35f;
    float _wear;
    /// <summary>Punishment taken lately, slow to fade (sum of damage / 100).</summary>
    public float Wear => _wear;
    const float KneelDown = 0.34f, KneelUp = 0.50f, KneelCooldownSeconds = 6f, KneelCarry = 5f;
    // 0.21.1: a stagger pushes its victim up to 1.8 m, most of it in the first second. The knees go down as that push runs out: a kneel begun at
    // once was cut half a metre on, or would slide.
    const float KneelCarryHeld = 10f, KneelAfterPush = 8f, KneelWaitLeast = 0.35f, KneelWaitMost = 1.6f;
    float _kneelWait = -1f, _rootSpeed;
    WoundKind _kneelDue;
    Vector3 _rootWas;
    /// <summary>A kneel is due and waits for the push of the blow to run out.</summary>
    public bool KneelDue => _kneelWait >= 0f;
    /// <summary>Kneels that waited out a push, and those given up because the character went on with its own move or fell first, all rigs.</summary>
    public static long TotalKneelsWaited, TotalKneelsGivenUp;
    float _kneelT = -1f, _kneelHold, _kneelW, _kneelCooldown, _kneelTwist;
    int _kneelLeg = -1;          // the knee that goes down; -1 both
    int _kneelCount;
    Vector3 _kneelAt;            // where the character stood when it began
    Vector3 _kneelShift, _kneelFrom, _drawnRootShift;   // the hips: where the kneel wants them, where they were drawn when it began, where they are drawn now
    /// <summary>How much of the legs and the hips is drawn from the physics in a kneel: none at its very start and end, where the drawing goes
    /// over from and to the animation.</summary>
    float KneelDrawn => Kneeling ? SmoothStep(_kneelW / 0.35f) : 1f;

    /// <summary>On its knees, or on the way down to them or up from them.</summary>
    public bool Kneeling => _kneelT >= 0f;
    /// <summary>How far down, 0 standing .. 1 on the knees.</summary>
    public float KneelWeight => _kneelW;
    public int KneelLeg => _kneelLeg;

    void TryKneel(WoundKind kind, float damage, float stagger)
    {
        if (!Tuning.SelfProtection || Kneeling || KneelDue || Landing || _slopeStumble.Active || _kneelCooldown > 0f) return;
        if (damage < KneelDamage || _wear < KneelWear) return;
        if (kind is not (WoundKind.Stomach or WoundKind.LeftLeg or WoundKind.RightLeg)) return;
        FindLegs();
        if (!LegOk(0) || !LegOk(1)) return;
        if (_ownMove && !_gameHeld) { TotalHeldBack++; return; }
        if (stagger != 0f) { _kneelDue = kind; _kneelWait = 0f; return; }   // a stagger, or not known: see where the push takes it first
        StartKneel(kind, damage);
    }

    void StartKneel(WoundKind kind, float damage)
    {
        float worn = _wear;
        _kneelLeg = kind switch { WoundKind.LeftLeg => 0, WoundKind.RightLeg => 1, _ => -1 };
        ulong h = unchecked((ulong)CharacterKey * 0x9E3779B97F4A7C15UL + (ulong)++_kneelCount * 0xBF58476D1CE4E5B9UL);
        h ^= h >> 30;
        _kneelHold = 0.45f + 0.45f * (h % 1000UL) / 1000f;
        _kneelTwist = 0.12f * ((h >> 12) % 1000UL / 500f - 1f);
        _kneelT = 0f; _kneelAt = _rootWorldPos;
        _wear *= WearKeptByKneel;
        _legBuckleSide = -1;      // the kneel takes the buckle's place
        _stepLeg = -1; _stepW = 0f; _struckLeg = -1;
        _kneelShift = default; _kneelFrom = _drawnRootShift;
        _woundDuration = MathF.Max(_woundDuration, KneelDown + _kneelHold + 0.2f);   // the hand stays on the wound while it is down
        if (_kneelLeg < 0) TotalKneelsTwo++; else TotalKneelsOne++;
        Ev($"{Id} drops to {(_kneelLeg < 0 ? "its knees" : _kneelLeg == 0 ? "its left knee" : "its right knee")} (damage {damage:0.0}, wear {worn:0.00}, for {_kneelHold:0.00} s)");
    }

    void EndKneel() { _kneelT = -1f; _kneelW = 0f; _kneelCooldown = KneelCooldownSeconds; }

    /// <summary>
    /// Puts the leg bodies back in the animation's pose under the pelvis body. They drag on the ground behind it after a kneel and would start the
    /// next step from there. Only called when the legs are drawn from the animation again, so nothing is seen of it.
    /// </summary>
    void PlaceLegsUnderPelvis()
    {
        if (_pelvisSegment < 0) return;
        var sim = _world.Simulation;
        var hips = _segments[_pelvisSegment];
        var hipsBody = sim.Bodies.GetBodyReference(hips.Body);
        Vector3 off = hipsBody.Pose.Position - (_rootWorldPos + Vector3.Transform(hips.TargetModelPosition, _rootWorldRot));
        if (!RigBuild.Finite(off)) return;
        for (int s = 0; s < 2; s++)
            foreach (int i in stackalloc[] { _legs[s].Thigh, _legs[s].Calf, _legs[s].Foot })
            {
                var seg = _segments[i];
                Vector3 at = _rootWorldPos + Vector3.Transform(seg.TargetModelPosition, _rootWorldRot) + off;
                Quaternion turn = Quaternion.Normalize(_rootWorldRot * seg.TargetModelRotation);
                if (!RigBuild.Finite(at) || !RigBuild.Finite(turn)) return;
                var body = sim.Bodies.GetBodyReference(seg.Body);
                body.Pose.Position = at; body.Pose.Orientation = turn;
                body.Velocity = hipsBody.Velocity;
                body.UpdateBounds();
            }
    }

    void UpdateKneel(float dt)
    {
        _kneelCooldown = MathF.Max(0f, _kneelCooldown - dt);
        _wear = MathF.Max(0f, _wear - dt * WearFade);
        if (dt > 0f)
        {
            float speed = ((_rootWorldPos - _rootWas) with { Y = 0f }).Length() / dt;
            _rootWas = _rootWorldPos;
            _rootSpeed += (MathF.Min(speed, 60f) - _rootSpeed) * MathF.Min(1f, dt * 12f);
        }
        if (KneelDue)
        {
            _kneelWait += dt;
            if (Mode != ActiveRagdollMode.StandingHitReaction || Landing || _slopeStumble.Active || (_ownMove && !_gameHeld) || _kneelWait > KneelWaitMost || !LegOk(0) || !LegOk(1))
            {
                _kneelWait = -1f;
                TotalKneelsGivenUp++;
                Ev($"{Id} does not kneel after all: {(Mode != ActiveRagdollMode.StandingHitReaction ? "it fell" : _ownMove && !_gameHeld ? _ownMoveWhy : "still pushed")}");
            }
            else if (_kneelWait >= KneelWaitLeast && _rootSpeed < KneelAfterPush) { _kneelWait = -1f; TotalKneelsWaited++; StartKneel(_kneelDue, 0f); }
            else { _reactionRemaining = MathF.Max(_reactionRemaining, 0.25f); return; }
        }
        if (!Kneeling) return;
        _kneelT += dt;
        float up = KneelDown + _kneelHold;
        // Pushed back by the blow or shuffling, it stays down; carried further than half a metre it would be sliding on its knees.
        Vector3 carried = (_rootWorldPos - _kneelAt) with { Y = 0f };
        // The end of a stagger's push is ridden out; let go by the game, the half metre counts from there (ReleaseHold).
        float far = _holdKnown && !_gameHeld ? KneelCarry : KneelCarryHeld;
        bool tooFar = carried.LengthSquared() > far * far, own = _ownMove && !_gameHeld;
        if ((own || tooFar) && _kneelT < up)
        {
            // From wherever the way down has got to (the two curves meet at the same height).
            float held = _kneelT;
            _kneelT = up + KneelUp * (1f - Math.Clamp(_kneelT / KneelDown, 0f, 1f));
            TotalKneelsCut++;
            Ev($"{Id} gets off its knees {held:0.00} s after going down (planned {up:0.00}): {(own ? _ownMoveWhy : $"carried {far / 10f:0.0} m")}");
        }
        _kneelW = _kneelT < KneelDown ? SmoothStep(_kneelT / KneelDown)
            : _kneelT < up ? 1f
            : SmoothStep(1f - (_kneelT - up) / KneelUp);
        if (_kneelT >= up + KneelUp) { EndKneel(); PlaceLegsUnderPelvis(); return; }
        _reactionRemaining = MathF.Max(_reactionRemaining, 0.25f);
        _supportScale = MathF.Max(_supportScale, 0.8f * _kneelW);
    }

    /// <summary>
    /// Lowers the whole target pose and folds the legs under it: the thighs near upright, the knee(s) on the ground, the shin(s) behind on tucked
    /// toes. With one knee down the other foot stays where the animation has it.
    /// </summary>
    void ApplyKneel()
    {
        float w = _kneelW;
        if (w <= 0.001f || _pelvisSegment < 0) return;
        float ground = GroundModel(0f, 0f, out float g) && MathF.Abs(g) < 4f ? g : 0f;
        const float kneeRadius = 0.65f, toeHeight = 1.7f;

        Span<Vector3> ankle = stackalloc Vector3[2];
        float dip = 0f;
        for (int s = 0; s < 2; s++)
        {
            var l = _legs[s];
            Vector3 hip = _segments[l.Thigh].TargetJointPosition, knee = _segments[l.Calf].TargetJointPosition;
            ankle[s] = _segments[l.Foot].TargetJointPosition;
            if (_kneelLeg >= 0 && s != _kneelLeg) continue;
            dip = MathF.Max(dip, hip.Y - (ground + kneeRadius + 0.95f * Vector3.Distance(hip, knee)));
        }
        dip = Math.Clamp(dip, 0f, 8f);

        bool rising = _kneelT >= KneelDown + _kneelHold;
        float back = _kneelLeg < 0 ? 0f : 0.6f;   // over one knee the hips shift back a little, between the two feet
        Vector3 shift = new Vector3(0f, -dip, -back) * w;
        _kneelShift = shift;
        for (int i = 0; i < _segments.Count; i++)
        {
            _segments[i].TargetModelPosition += shift;
            _segments[i].TargetJointPosition += shift;
        }
        for (int s = 0; s < 2; s++)
        {
            var l = _legs[s];
            Vector3 hip = _segments[l.Thigh].TargetJointPosition, knee = _segments[l.Calf].TargetJointPosition, foot = _segments[l.Foot].TargetJointPosition;
            Vector3 goal = ankle[s];
            if (_kneelLeg < 0 || s == _kneelLeg)
            {
                float l1 = Vector3.Distance(hip, knee), l2 = Vector3.Distance(knee, foot);
                Vector3 hipDown = hip + new Vector3(0f, -dip, -back) * (1f - w);
                float drop = Math.Clamp(hipDown.Y - (ground + kneeRadius), 0f, l1);
                Vector3 kneeDown = new(hipDown.X + (s == 0 ? 0.35f : -0.35f), ground + kneeRadius, hipDown.Z + MathF.Sqrt(MathF.Max(0f, l1 * l1 - drop * drop)));
                float rise = toeHeight - kneeRadius;
                Vector3 ankleDown = kneeDown + new Vector3(0f, rise, -MathF.Sqrt(MathF.Max(0.1f, l2 * l2 - rise * rise)));
                goal = Vector3.Lerp(goal, ankleDown, w);
                if (rising) goal.Y += 5f * w * (1f - w);   // the foot is lifted back under the body, not dragged
            }
            Reach(l, goal, 1f, new Vector3(s == 0 ? 0.4f : -0.4f, 0f, 3f));
            foreach (int i in stackalloc[] { l.Thigh, l.Calf, l.Foot }) Tone(i, 0.9f * w, 0.85f * w);
        }

        // Folded over the wound for the belly, over the raised knee for a leg.
        float fold = (_kneelLeg < 0 ? 0.17f : 0.10f) * w;
        foreach (string n in s_kneelSpine) Turn(n, fold, 0.6f * w);
        Turn("Bip01 Neck", 0.10f * w, 0.5f * w);
        Turn("Bip01 Head", 0.12f * w, 0.5f * w);
        if (_byName.TryGetValue("Bip01 Spine1", out int t)) TurnBranch(t, Quaternion.CreateFromAxisAngle(Vector3.UnitY, _kneelTwist * w));
        Tone(_pelvisSegment, 0.9f * w, 0.8f * w);
    }

    static readonly string[] s_kneelSpine = ["Bip01 Spine", "Bip01 Spine1", "Bip01 Spine2"];

    /// <summary>Bends a segment and all it carries forward about its joint, with at least this much muscle.</summary>
    void Turn(string bone, float forward, float muscle)
    {
        if (!_byName.TryGetValue(bone, out int i)) return;
        TurnBranch(i, Quaternion.CreateFromAxisAngle(Vector3.UnitX, forward));
        Tone(i, muscle, 0f);
    }

    /// <summary>
    /// Two-bone reach of a limb's end joint (hand or ankle) toward a model-space point, by weight; the middle joint bends toward
    /// <paramref name="bend"/> (blended in from its own side, so it never flips across).
    /// </summary>
    void Reach(Leg limb, Vector3 point, float w, Vector3 bend)
    {
        if (limb.Thigh < 0 || limb.Calf < 0 || limb.Foot < 0 || !RigBuild.Finite(point)) return;
        Vector3 root = _segments[limb.Thigh].TargetJointPosition, mid0 = _segments[limb.Calf].TargetJointPosition, end0 = _segments[limb.Foot].TargetJointPosition;
        float l1 = Vector3.Distance(root, mid0), l2 = Vector3.Distance(mid0, end0);
        Vector3 to = Vector3.Lerp(end0, point, Math.Clamp(w, 0f, 1f)) - root;
        float d = to.Length();
        if (l1 < 0.1f || l2 < 0.1f || d < 1e-3f) return;
        Vector3 ax = to / d;
        d = Math.Clamp(d, MathF.Abs(l1 - l2) + 0.05f, l1 + l2 - 0.02f);
        float a = (l1 * l1 - l2 * l2 + d * d) / (2f * d), h = MathF.Sqrt(MathF.Max(0f, l1 * l1 - a * a));
        Vector3 hint = Vector3.Lerp(mid0 - root, bend, w);
        Vector3 pole = hint - ax * Vector3.Dot(hint, ax);
        pole = pole.LengthSquared() > 1e-6f ? Vector3.Normalize(pole) : Vector3.UnitY;
        Vector3 mid = root + ax * a + pole * h, end = root + ax * d;
        if (!RigBuild.Finite(mid) || !RigBuild.Finite(end)) return;

        TurnBranch(limb.Thigh, FromTo(Vector3.Normalize(mid0 - root), Vector3.Normalize(mid - root)));
        Vector3 m1 = _segments[limb.Calf].TargetJointPosition, e1 = _segments[limb.Foot].TargetJointPosition;
        TurnBranch(limb.Calf, FromTo(Vector3.Normalize(e1 - m1), Vector3.Normalize(end - m1)));
        Tone(limb.Thigh, 0.9f * w, 0f);
        Tone(limb.Calf, 0.9f * w, 0f);
    }
}
