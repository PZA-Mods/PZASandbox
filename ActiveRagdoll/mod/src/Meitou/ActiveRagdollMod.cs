// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.

using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

public sealed class ActiveRagdollMod : IMod
{
    public static ActiveRagdollSettings? Settings { get; private set; }
    public static ActiveRagdollWorld? World { get; private set; }
    public static ActiveRagdollDriver? Driver { get; private set; }
    public static HitBridge? Hits { get; private set; }

    /// <summary>A setting the server decides for everyone who plays on it (Meitou 0.53 or newer; by name, older games have no such thing).</summary>
    static string MakeServerWide(object? group, string key)
    {
        try
        {
            if (group?.GetType().GetMethod("MakeServerWide", [typeof(string[])]) is not { } make) return $"{key} is each game's own setting (this Meitou has no server-wide ones)";
            make.Invoke(group, [new[] { key }]);
            return $"{key} is the server's setting";
        }
        catch (Exception e) { return $"{key} could not be made the server's setting ({(e.InnerException ?? e).Message})"; }
    }

    public void Initialize(ModContext context)
    {
        var settings = new ActiveRagdollSettings();
        Settings = settings;
        var group = context.AddSettings(settings);
        context.Log("ActiveRagdoll: " + MakeServerWide(group, nameof(ActiveRagdollSettings.RealKnockdowns)));

        var world = new ActiveRagdollWorld(includeFoliage: true)
        {
            MaxActiveRigs = Math.Clamp((int)settings.MaxActiveRigs, 1, 32),
            TileMsPerFrame = 2.5,
        };
        // 0.11.0 (opt-in): load smp_policy.bin from the mod folder if present (off by default in Settings > Mods).
        string smpPath = Path.Combine(context.Folder, "smp_policy.bin");
        if (File.Exists(smpPath))
        {
            try
            {
                world.SmpPolicy = SmpPolicy.Load(smpPath);
                context.Log($"ActiveRagdoll: loaded SMP policy {smpPath} ({world.SmpPolicy.ObsDim}->{world.SmpPolicy.Hidden1}->{world.SmpPolicy.Hidden2}->{world.SmpPolicy.ActionDim}, {world.SmpPolicy.Activation})");
            }
            catch (Exception ex)
            {
                context.Log($"ActiveRagdoll: failed to load SMP policy {smpPath}: {ex.Message} (falling back to 0.10.0 controller)");
            }
        }
        // 0.12.0: load trimmed MotionLab PD-spring clip bank (vid_01 prone get-up, vid_02 roll recovery, vid_05 pivot/strafe) if present.
        string clipPath = Path.Combine(context.Folder, "data", "pd_clips.bin");
        if (!File.Exists(clipPath)) clipPath = Path.Combine(context.Folder, "pd_clips.bin");
        if (PdClipBank.TryLoad(clipPath) is { } clipBank)
        {
            world.ClipBank = clipBank;
            context.Log($"ActiveRagdoll: loaded PD clip bank {clipPath} ({clipBank.Count} clips)");
        }
        World = world;

        var hits = new HitBridge();
        Hits = hits;
        context.AddCombatHitFeed(hits.OnCombatHits);

        // Read-only system that bridges Meitou's live IRagdollEnvironment (terrain, buildings, foliage) to StaticTiles.
        context.AddSystem("active-ragdoll-env",
            ctx => new EnvironmentBridgeSystem(ctx.Standard.OfType<CombatSystem>().FirstOrDefault(), world),
            SystemAnchor.End);
        // 0.11.0: read-only too: the blows on their way, for the flinch.
        context.AddSystem("active-ragdoll-swings",
            ctx => new SwingWatch(ctx.Standard.OfType<CombatSystem>().FirstOrDefault()),
            SystemAnchor.End);

        // 0.21.0: tells the picture how long the game's staggers hold; the one system of ours that can change a fight, and only with its setting on.
        context.AddSystem("active-ragdoll-knockdowns", ctx =>
        {
            var rule = new KnockdownRule(ctx.Standard.OfType<CombatSystem>().FirstOrDefault(), () => settings.Enabled && settings.RealKnockdowns);
            context.Log("ActiveRagdoll: real knockdowns: " + (rule.Trouble.Length > 0 ? "staggers cannot be followed (" + rule.Trouble + ")" : settings.RealKnockdowns ? "on" : "ready, setting off"));
            return rule;
        }, SystemAnchor.End);

        var driver = new ActiveRagdollDriver(world);
        Driver = driver;

        // The one place the physics world changes: Meitou's per-frame hook, on the host's thread (0.1.1: the render threads only read).
        context.AddFrame(ReposePatch.FrameStep);

        context.Log("ActiveRagdoll: " + PoseModifierBridge.Register(context, driver, settings));

        context.Log("ActiveRagdoll: " + FlailBridge.Register(context));

        foreach (var line in ReposePatch.Apply(context.Harmony, driver, hits, settings, context.Log))
            context.Log("ActiveRagdoll: " + line);
        context.Log("ActiveRagdoll: " + KnockoutPose.Apply(context.Harmony, () => settings.Enabled && settings.KnockoutKeepsPose,
            id => DrawnPose.Of(HitBridge.DrawKeyOf(id), driver.Frame)?.CarriedTo(driver.SnapshotOf(HitBridge.DrawKeyOf(id))), context.Log));
        context.Log("ActiveRagdoll: " + HeldHits.Apply(context.Harmony));
        foreach (var line in DebugView.Apply(context.Harmony, driver, settings, context.Log))
            context.Log("ActiveRagdoll: " + line);

        // Debug view toggle: Shift+9 (every Shift+letter is taken by a PZA mod or is a Direct Control key); the player can rebind it in Controls.
        context.AddKeyAction("pza.activeragdoll.debug", "Active Ragdoll: debug view",
            _ => settings.DebugView = !settings.DebugView,
            global::Meitou.Game.Host.Input.Binding.Of(global::Meitou.Game.Host.Input.Key.D9).With(global::Meitou.Game.Host.Input.KeyModifiers.Shift));
        context.AddDebugCommand("Active Ragdoll: debug view", _ =>
        {
            settings.DebugView = !settings.DebugView;
            return "debug view " + (settings.DebugView ? "ON" : "off");
        });

        context.AddDebugCommand("Active Ragdoll status", _ =>
            $"ActiveRagdoll: enabled={settings.Enabled}, activeRigs={world.ActiveCount}/{world.MaxActiveRigs}, tiles={world.Tiles.Count}, hasEnv={world.Environment is not null}, hitsSeen={hits.TotalHitsReceived}");

        context.Log("ActiveRagdoll: " + ConsoleCommands.Register(context, "0.22.2"));

        context.Log("ActiveRagdoll: prototype 0.22.2 initialized (BepuPhysics 2.4.0 + StaticTiles + PoseDerived).");
    }
}
