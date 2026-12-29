// PZA's Active Ragdoll for Meitou: Meitou 0.33.0+ public IPoseModifier bridge (PR #2695).
// Author: PZA. Licence: GPLv3 or later.
// Isolated behind [MethodImpl(MethodImplOptions.NoInlining)] so the same DLL still loads and falls back to the
// Harmony ChooseReposes/Repose path on Meitou 0.27.0-0.32.0 where ModContext.AddPoseModifier does not exist.
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Characters;
using Meitou.Modding;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

public static class PoseModifierBridge
{
    /// <summary>True when running on Meitou 0.33.0+ where ModContext.AddPoseModifier(IPoseModifier) is available.</summary>
    public static bool IsAvailable => typeof(ModContext).GetMethod("AddPoseModifier") is not null;

    // Auto-yield FootIkDriver / AnimalSlopeDriver when Meitou's native Full-body IK (PR #2851: CharacterIk.Enabled) is active.
    static Action<string>? s_log;
    static readonly Lazy<Func<bool>?> s_nativeIk = new(ProbeNativeIk);

    static Func<bool>? ProbeNativeIk()
    {
        try
        {
            var t = HarmonyLib.AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterIk");
            if (t is null) return null;
            var prop = t.GetProperty("Enabled", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (prop?.PropertyType == typeof(bool) && prop.GetMethod is { } getM)
                return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getM);
            var fld = t.GetField("Enabled", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (fld?.FieldType == typeof(bool))
                return () => (bool)fld.GetValue(null)!;
        }
        catch (Exception ex)
        {
            s_log?.Invoke("ActiveRagdoll: CharacterIk.Enabled probe failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        return null;
    }

    /// <summary>
    /// True when Meitou's built-in Full-body IK (<c>Meitou.Game.Rendering.Characters.CharacterIk.Enabled</c>, PR #2851) is present and switched on.
    /// Thread-safe, zero allocations after first probe; returns false on Meitou versions without native CharacterIk.
    /// </summary>
    public static bool IsNativeFullBodyIkEnabled => s_nativeIk.Value is { } fn && fn();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Register(ModContext context, ActiveRagdollDriver driver, ActiveRagdollSettings settings)
    {
        s_log = context.Log;
        var mod = new ActiveRagdollPoseModifier(driver, settings);
        context.AddPoseModifier(mod);
        return $"registered IPoseModifier (Priority={mod.Priority}, Meitou 0.33.0+ public API; ChooseReposes Harmony patch skipped)";
    }
}

/// <summary>
/// Public Meitou 0.33.0+ pose modifier for ActiveRagdoll physics rigs and TurnHipDriver.
/// NeedsRepose runs on the host thread during ChooseReposes; ResolveBonePose runs on Meitou's parallel pose workers.
/// </summary>
public sealed class ActiveRagdollPoseModifier(ActiveRagdollDriver driver, ActiveRagdollSettings settings) : IPoseModifier
{
    public int Priority => 0;

    public bool NeedsRepose(long characterKey)
    {
        if (!settings.Enabled) return false;
        long key = characterKey & HitBridge.KeyMask;
        if (ReposePatch.Claims.IsClaimed(key)) return false;   // 0.14.0: another mod poses this body
        if (ReposePatch.Falls.IsWaiting(key)) return true;     // 0.15.0: its last pose is held until the rig is there
        if (driver.IsActive(key))
        {
            driver.NoteRender(key, ActiveRagdollDriver.SeenInList | ActiveRagdollDriver.SeenForced);
            ReposePatch.NotePoseModifierForced();
            return true;
        }
        return TurnHipDriver.IsActive(key) || FootIkDriver.IsActive(key) || WallBraceDriver.IsActive(key) || IdleLeanSmokeDriver.IsActive(key) || AnimalSlopeDriver.IsActive(key);
    }

    public BonePose? ResolveBonePose(in PoseModifierContext ctx, BonePose? current)
    {
        if (!settings.Enabled || ctx.IsPortrait) return current;
        long rigKey = ctx.CharacterKey & HitBridge.KeyMask;
        if (ReposePatch.Claims.IsClaimed(rigKey))
        {
            FootHoldDriver.MarkFrame(rigKey, free: false, meitouPosed: true);
            return current;
        }
        if (current is null && ReposePatch.HeldPose(rigKey, ctx.Rig) is { } held)
        {
            FootHoldDriver.MarkFrame(rigKey, free: false, meitouPosed: true);
            return held;
        }
        if (settings.AnimalTerrainAlignment)
        {
            AnimalSlopeDriver.RegisterFootprint(rigKey, ctx.Rig, ctx.Scale);
            AnimalSlopeDriver.RegisterWorldRotation(rigKey, ctx.World);
        }
        if (settings.WallBraceIk)
            WallBraceDriver.RegisterWorldRotation(rigKey, ctx.World);
        if (settings.IdleLeanSmoke)
            IdleLeanSmokeDriver.RegisterWorldRotation(rigKey, ctx.World);

        if (current is not null)
        {
            if (driver.IsActive(rigKey))
                ReposePatch.NoteMeitouRagdollSkip(driver, rigKey);
            FootHoldDriver.MarkFrame(rigKey, free: false, meitouPosed: true);
            return current;
        }

        FootHoldDriver.MarkFrame(rigKey, free: true, meitouPosed: false);   // a reaction's pose takes this back below
        if (driver.IsActive(rigKey))
            return ReposePatch.CopyRigPoseForModifier(driver, rigKey, ctx.Rig, ctx.World);

        if (TurnHipDriver.IsActive(rigKey) || FootIkDriver.IsActive(rigKey) || WallBraceDriver.IsActive(rigKey) || IdleLeanSmokeDriver.IsActive(rigKey) || AnimalSlopeDriver.IsActive(rigKey))
            return ReposePatch.TakeTurnHipPoseForModifier(rigKey);

        return null;
    }

    public void ModifyPalette(in PoseModifierContext ctx, Span<Matrix4x4> palette)
    {
        // Read only: where the feet and hips ended up after Meitou's IK, for the next hit reaction to keep (0.13.1).
        if (!settings.Enabled || ctx.IsPortrait) return;
        long key = ctx.CharacterKey & HitBridge.KeyMask;
        FootHoldDriver.Note(key, ctx.Rig, ctx.World, palette);
        if (ReposePatch.Claims.IsClaimed(key)   // 0.15.0: where a fall starts, and where a hit landed
            || driver.IsActive(key))            // 0.17.0: where a knock-out goes on
            DrawnPose.Note(key, ctx.Rig, ctx.World, palette, driver.Frame, driver.SnapshotOf(key));
    }
}
