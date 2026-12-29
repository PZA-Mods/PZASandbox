// PZA's Active Ragdoll for Meitou: the door other mods use (author: PZA). Found by type name; members are only ever added, never renamed or
// removed; read Version first. Every member is safe from any thread and never throws.
//
// Version 1: IsActivePose (LEAF on Meitou).
// Version 7 (2026-12-27, for boards and anything else that moves under a character): Balance.
// Version 6 (2026-12-27, for any mod): Flail, Wobble.
// Version 5 (2026-12-27, for climbing mods): TakeHits / TakeHit, Fall.
// Version 4 (2026-12-26, for climbing mods): Claim, Release, Land with a chosen tier, State.
// Version 2 (2026-12-12, PZA's procedural animation framework step 1, for WASD & Controller Support): Land, Landings.
using System.Numerics;
using Meitou.Simulation;
using PZA.ActiveRagdoll.Meitou.Core;
using PZA.Motion.Meitou;

namespace PZA.ActiveRagdoll.Meitou;

/// <summary>
/// Questions and requests other mods may send. Thread-safe: answers come from an immutable table the physics step replaces once per frame, and
/// requests go into a queue the physics step drains, so they can be called from Meitou's parallel character posing or a tick system.
/// </summary>
public static class ActiveRagdollApi
{
    /// <summary>Contract version; grows when something is added.</summary>
    public const int Version = 7;

    static readonly object s_providersLock = new();
    static volatile Func<long, bool>[] s_uprightProviders = [];

    /// <summary>
    /// v3: register an external upright procedural pose provider (e.g. Stobe's Foundry CarbineAimPose) so LEAF keeps cloth/capes/hair
    /// running while that mod writes an upright <c>Live.Bones</c> override. Safe from any thread; never throws.
    /// </summary>
    public static void RegisterUprightPose(Func<long, bool> provider)
    {
        if (provider is null) return;
        lock (s_providersLock)
        {
            var cur = s_uprightProviders;
            if (Array.IndexOf(cur, provider) >= 0) return;
            var next = new Func<long, bool>[cur.Length + 1];
            Array.Copy(cur, next, cur.Length);
            next[cur.Length] = provider;
            s_uprightProviders = next;
        }
    }

    /// <summary>
    /// True while an upright standing reaction (a hit, a stagger, a landing, a procedural turn-hip pivot, or a registered upright pose)
    /// is writing a pose for the character. False when the mod is off, when no rig exists, when the character is falling or collapsing
    /// (Meitou's own ragdoll or the guided collapse holds it), and while the reaction has faded out.
    /// <paramref name="drawKeyMasked"/> is <c>CharState.Live.Key &amp; 0x00FFFFFFFFFFFFFF</c>.
    /// </summary>
    public static bool IsActivePose(long drawKeyMasked)
    {
        if (!ReposePatch.Claims.IsClaimed(drawKeyMasked) &&
            ((ActiveRagdollMod.Driver?.IsUprightPose(drawKeyMasked) ?? false)
            || TurnHipDriver.IsActive(drawKeyMasked)
            || FootIkDriver.IsActive(drawKeyMasked)
            || WallBraceDriver.IsActive(drawKeyMasked)
            || AnimalSlopeDriver.IsActive(drawKeyMasked)))
            return true;
        var providers = s_uprightProviders;
        for (int i = 0; i < providers.Length; i++)
        {
            try { if (providers[i](drawKeyMasked)) return true; }
            catch { }
        }
        return false;
    }

    /// <summary>
    /// v2: <paramref name="id"/> touched down at <paramref name="velocity"/> (world units/s, Y up: a fall has Y below 0) at
    /// <paramref name="position"/> (its feet), body scale <paramref name="scale"/> (1: a standard human). The landing is graded by PZA's Motion
    /// (LandingRules: None / Absorb / Stumble / Brace / Knockdown) and the rig shows it within a few frames: Absorb dips the pelvis and bends
    /// the knees, Stumble adds the run-out (capture-point steps along the travel), Brace throws the body forward onto its hands and back up.
    /// Knockdown is left to the caller (Meitou's own ragdoll: a tumble), and None needs nothing. Returns the tier's name, or "Off" (the mod or
    /// its Landing Reactions setting is off), or "Invalid" (a broken or impossible velocity). Never throws.
    /// </summary>
    public static string Land(CharacterId id, Vector3 velocity, Vector3 position, float scale = 1f)
    {
        try
        {
            var s = ActiveRagdollMod.Settings;
            var hits = ActiveRagdollMod.Hits;
            long key = HitBridge.DrawKeyOf(id);
            if (s is null || hits is null || !s.Enabled || !s.LandingReactions) { ReposePatch.Falls.End(key); return "Off"; }
            var plan = LandingRules.Plan(velocity, scale);
            if (!plan.Valid) return "Invalid";
            ReposePatch.Claims.End(key);   // v4: a landing hands the body over
            if (Shows(plan.Tier, key))
                hits.EnqueueLanding(id, velocity, position, float.IsFinite(scale) ? scale : 1f);
            ReposePatch.Falls.End(key);    // after the landing is in the queue, so the falling body goes straight into it
            return plan.Tier.ToString();
        }
        catch
        {
            return "Off";
        }
    }

    /// <summary>
    /// v4: a landing with the tier the caller chose ("Absorb", "Stumble", "Brace", "Knockdown"; a caller with its own gravity grades its
    /// falls itself). Same answers; an unknown tier name is "Invalid". There are two <c>Land</c>s from v4 on: look them up with their parameter types.
    /// </summary>
    public static string Land(CharacterId id, Vector3 velocity, Vector3 position, float scale, string tier)
    {
        try
        {
            var s = ActiveRagdollMod.Settings;
            var hits = ActiveRagdollMod.Hits;
            if (!ChosenLanding.TryTier(tier, out var chosen)) return "Invalid";
            long key = HitBridge.DrawKeyOf(id);
            if (s is null || hits is null || !s.Enabled || !s.LandingReactions) { ReposePatch.Falls.End(key); return "Off"; }
            var plan = ChosenLanding.Plan(velocity, scale, chosen);
            if (!plan.Valid) return "Invalid";
            ReposePatch.Claims.End(key);
            if (Shows(plan.Tier, key))
                hits.EnqueueLanding(id, velocity, position, float.IsFinite(scale) ? scale : 1f, chosen);
            ReposePatch.Falls.End(key);
            return plan.Tier.ToString();
        }
        catch
        {
            return "Off";
        }
    }

    /// <summary>A knockdown is only ours when the body is falling here (<see cref="Fall"/>): then it hits the floor, tumbles and gets up, unless the game knocks the character out.</summary>
    static bool Shows(LandingTier tier, long key) => tier is LandingTier.Absorb or LandingTier.Stumble or LandingTier.Brace
        || (tier == LandingTier.Knockdown && ActiveRagdollMod.Driver?.ModeOf(key) == ActiveRagdollMode.Airborne);

    /// <summary>
    /// v5: the hits on bodies <paramref name="owner"/> holds (<see cref="Claim"/>), each one once, oldest first; returns how many were written.
    /// A hit is there as soon as Meitou reports it to mods, which is after the game applied its damage: your next tick can show it. A hit not
    /// taken for a second, or past 64 waiting, is dropped. A blow the armour stopped completely is not in the list.
    /// </summary>
    public static int TakeHits(string owner, Span<BodyHit> into)
    {
        int n = 0;
        try { while (n < into.Length && ReposePatch.Inbox.TryTake(owner, ReposePatch.Claims.Now, out into[n])) n++; }
        catch { }
        return n;
    }

    /// <summary>
    /// v5: <see cref="TakeHits"/> one at a time and without our struct, for a mod that finds this class by name: call it until it answers false.
    /// The values are <see cref="BodyHit"/>'s.
    /// </summary>
    public static bool TakeHit(string owner, out CharacterId id, out Vector3 direction, out Vector3 point, out float strength, out string bone, out bool projectile)
    {
        (id, direction, point, strength, bone, projectile) = (default, default, default, 0f, "", false);
        try
        {
            if (!ReposePatch.Inbox.TryTake(owner, ReposePatch.Claims.Now, out var hit)) return false;
            (id, direction, point, strength, bone, projectile) = hit;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// v5: the character lets go and falls: from the pose on screen now (whichever mod drew it, if the body was claimed) arms and legs react to the
    /// fall. You go on moving the character; its body follows it exactly, at any speed, and passes through walls and ground meanwhile. Ends the
    /// claim. The fall ends with a <c>Land</c> (the body goes straight into that landing; "Knockdown" makes it hit the floor and tumble),
    /// <see cref="Release"/> by the mod that held the claim, or a new <see cref="Claim"/>; by itself after 6 s, or once the character has stood still in it for
    /// 0.4 s. <paramref name="velocity"/>: the character's speed now, world units/s. Calling it again during the fall changes nothing.
    /// False: the mod is off, a broken velocity, or the character is knocked out.
    /// </summary>
    public static bool Fall(CharacterId id, Vector3 velocity)
    {
        try
        {
            if (ActiveRagdollMod.Settings is not { Enabled: true } || ActiveRagdollMod.Driver is not { } driver) return false;
            return ReposePatch.AskFall(driver, id, velocity);
        }
        catch { return false; }
    }

    /// <summary>
    /// v4: <paramref name="owner"/> (your mod's id) poses this character's body itself. Until the claim ends, Active Ragdoll writes no pose for it,
    /// drops a reaction that was running and keeps hits on it for you (<see cref="TakeHits"/>; the damage is the game's and is done). Call it again every frame or
    /// tick: a claim lasts <paramref name="seconds"/> (0.05 to 2) and then ends by itself. The clock stands still while the game is paused. Ends with
    /// <see cref="Release"/>, a Land, a <see cref="Fall"/> or a new world. One holder at a time: false when another mod holds the body or
    /// the mod is not running. A character that is knocked out belongs to Meitou's own ragdoll whoever claims it: release it then.
    /// </summary>
    public static bool Claim(CharacterId id, string owner, float seconds = 0.25f)
    {
        try { return ActiveRagdollMod.Settings is { Enabled: true } && ReposePatch.ClaimBody(HitBridge.DrawKeyOf(id), owner, seconds); }
        catch { return false; }
    }

    /// <summary>v4: gives the body back, a falling one too; nothing happens when <paramref name="owner"/> does not hold it.</summary>
    public static void Release(CharacterId id, string owner)
    {
        try { ReposePatch.ReleaseBody(HitBridge.DrawKeyOf(id), owner); }
        catch { }
    }

    /// <summary>
    /// v4: what Active Ragdoll shows on this body: "None", "Claimed" (another mod holds it), "Reacting" (upright: a hit, a stagger, a landing),
    /// "Falling" (lost its balance, or a <see cref="Fall"/>; the game still counts it as standing), "Down" (the guided collapse of a real knock-out) or "GettingUp". Once
    /// Meitou's own ragdoll holds a knocked-out body this is "None": ask the game whether a character is down.
    /// </summary>
    public static string State(CharacterId id)
    {
        try
        {
            long key = HitBridge.DrawKeyOf(id);
            if (ReposePatch.Claims.IsClaimed(key)) return "Claimed";
            if (ReposePatch.Falls.IsWaiting(key)) return "Falling";
            return ActiveRagdollMod.Driver?.ModeOf(key) switch
            {
                ActiveRagdollMode.StandingHitReaction => "Reacting",
                ActiveRagdollMode.BalanceLoss or ActiveRagdollMode.Airborne => "Falling",
                ActiveRagdollMode.GuidedCollapse => "Down",
                ActiveRagdollMode.GettingUp => "GettingUp",
                _ => "None",
            };
        }
        catch { return "None"; }
    }

    /// <summary>
    /// v6: the character's arms windmill for balance, over whatever pose it has: its own animation, or one your mod gives it. Legs and hips are not
    /// touched. Call it again every tick: the arms come up in about 0.3 s and settle by themselves once you stop. <paramref name="lean"/>: the way
    /// it is tipping over, a world direction (its level part counts). <paramref name="strength"/>: 0 to 1. <paramref name="hands"/>: 1 the left, 2 the
    /// right, 3 both; leave out a hand that holds something. False: the mod or its setting "Flailing Arms and Wobble" is off, or Meitou is older
    /// than 0.49. For a whole body that falls, legs and all, use <see cref="Fall"/>, which circles the arms already.
    /// </summary>
    public static bool Flail(CharacterId id, Vector3 lean, float strength, int hands = 3)
    {
        try { return ActiveRagdollMod.Settings is { Enabled: true, FlailingArms: true } && FlailDriver.AskFor(id, lean, strength, hands, push: false); }
        catch { return false; }
    }

    /// <summary>
    /// v6: a push the character catches by itself: the back sways over toward <paramref name="push"/> (a world direction), the arms go out, and it
    /// comes upright again; the harder the push, the further and the longer. Call it once for each push; a second one adds to the first.
    /// <paramref name="strength"/>: 0 to 1; 1 is the hardest push a body catches without a step, 0.55 m/s. Nothing while <see cref="Balance"/> is called for the character. Only the look: the character does not move or fall. False as for <see cref="Flail"/>.
    /// </summary>
    public static bool Wobble(CharacterId id, Vector3 push, float strength)
    {
        try { return ActiveRagdollMod.Settings is { Enabled: true, FlailingArms: true } && FlailDriver.AskFor(id, push, strength, 3, push: true); }
        catch { return false; }
    }

    /// <summary>
    /// v7: how far the character is out of balance, for a mod that knows it: arms and back answer in proportion, with the fall, and rest while the error is
    /// small. Call it every tick, also with zero; it settles by itself once you stop. <paramref name="error"/>: a world direction (its level part
    /// counts), its length in parts of what the feet can hold: 1 is the edge of the feet, from about a third the arms help, from 1.3 they give all they have.
    /// The error is x - xb + (v - vb) / w: the centre of mass from the feet's middle and its speed, less those the ride needs, w = sqrt(g / height).
    /// <paramref name="hands"/> as for <see cref="Flail"/>. Only the look. False as for <see cref="Flail"/>.
    /// </summary>
    public static bool Balance(CharacterId id, Vector3 error, int hands = 3)
    {
        try { return ActiveRagdollMod.Settings is { Enabled: true, FlailingArms: true } && FlailDriver.Tell(id, error, hands); }
        catch { return false; }
    }

    /// <summary>v2: landings handed to the rigs since the mod loaded (Absorb, Stumble and Brace ones).</summary>
    public static long Landings => ActiveRagdollMod.Hits?.TotalLandings ?? 0;
}
