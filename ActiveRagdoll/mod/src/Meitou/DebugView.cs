// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// The debug view (setting "Debug view", off by default; Shift+9 or the F10 row): draws, over the world, what the simulation does.
// Display only, host thread, reads the driver's immutable debug pictures (never the Simulation).
//   - each physics body as a capsule outline, coloured by muscle strength (green full, yellow weakened, red limp)
//   - the joints as lines between the bodies (same colours)
//   - the animated target pose as faint ghost lines next to the physics pose
//   - the last hit as an arrow (direction and strength, fading over 1 s)
//   - a label over the head: state (tracking / hit reaction / collapse / handed to Meitou's ragdoll) and the blend weight
// Cost cap: at most MaxRigs rigs (the nearest to the camera), about 10 lines a body.

using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Game.Rendering.Frame;
using Meitou.Game.Rendering.Overlays;
using PZA.ActiveRagdoll.Meitou.Core;

namespace PZA.ActiveRagdoll.Meitou;

public static class DebugView
{
    public const int MaxRigs = 8;
    const float HitFadeSeconds = 1f;

    static ActiveRagdollDriver? s_driver;
    static ActiveRagdollSettings? s_settings;
    static Action<string>? s_log;
    static FieldInfo? s_loopOverlay, s_loopHost, s_hostCamera;
    static long s_drawnFrames, s_errors;

    public static long DrawnFrames => Interlocked.Read(ref s_drawnFrames);

    /// <summary>Finds Meitou's interface draw (the nameplates' route) and draws after it. Returns the report lines.</summary>
    public static List<string> Apply(Harmony harmony, ActiveRagdollDriver driver, ActiveRagdollSettings settings, Action<string> log)
    {
        s_driver = driver; s_settings = settings; s_log = log;
        var report = new List<string>();
        var game = typeof(WorldCamera).Assembly;
        var loop = game.GetType("Meitou.Game.Host.GameLoop");
        var host = game.GetType("Meitou.Game.GameHost");
        if (loop is null || host is null) { report.Add("debug view: MISSING GameLoop / GameHost (the view stays off)"); return report; }

        var draw = AccessTools.Method(loop, "DrawInterface");
        s_loopOverlay = AccessTools.Field(loop, "_overlay");
        s_loopHost = AccessTools.GetDeclaredFields(loop).FirstOrDefault(f => f.FieldType == host);
        s_hostCamera = AccessTools.Field(host, "Camera");
        if (draw is null || s_loopOverlay is null || s_loopHost is null || s_hostCamera is null)
        {
            report.Add($"debug view: MISSING {(draw is null ? "GameLoop.DrawInterface " : "")}{(s_loopOverlay is null ? "GameLoop._overlay " : "")}" +
                       $"{(s_loopHost is null ? "GameLoop->GameHost " : "")}{(s_hostCamera is null ? "GameHost.Camera" : "")} (the view stays off)");
            return report;
        }
        harmony.Patch(draw, postfix: new HarmonyMethod(AccessTools.Method(typeof(DebugView), nameof(DrawInterfacePostfix))));
        report.Add("patched GameLoop.DrawInterface postfix (debug view)");
        return report;
    }

    /// <summary>The members the view needs exist in this Meitou (offline check).</summary>
    public static bool Probe(out string missing)
    {
        var game = typeof(WorldCamera).Assembly;
        var loop = game.GetType("Meitou.Game.Host.GameLoop");
        var host = game.GetType("Meitou.Game.GameHost");
        var list = new List<string>();
        if (loop is null) list.Add("GameLoop");
        if (host is null) list.Add("GameHost");
        if (loop is not null && AccessTools.Method(loop, "DrawInterface") is null) list.Add("GameLoop.DrawInterface");
        if (loop is not null && AccessTools.Field(loop, "_overlay") is null) list.Add("GameLoop._overlay");
        if (loop is not null && host is not null && AccessTools.GetDeclaredFields(loop).All(f => f.FieldType != host)) list.Add("GameLoop->GameHost");
        if (host is not null && AccessTools.Field(host, "Camera") is null) list.Add("GameHost.Camera");
        if (typeof(DebugOverlay).GetMethod("Line") is null) list.Add("DebugOverlay.Line");
        if (typeof(DebugOverlay).GetMethod("TextScaled", [typeof(string), typeof(float), typeof(float), typeof(Vector4), typeof(float)]) is null) list.Add("DebugOverlay.TextScaled");
        missing = string.Join(", ", list);
        return list.Count == 0;
    }

    static FieldInfo? s_sizeX, s_sizeY;
    static Type? s_sizeType;

    static void DrawInterfacePostfix(object __instance, object[] __args)
    {
        var driver = s_driver;
        if (driver is null || s_settings is null || !s_settings.DebugView) return;
        try
        {
            var frame = driver.DebugFrame;
            if (frame is null || frame.Length == 0) return;
            if (s_loopOverlay?.GetValue(__instance) is not DebugOverlay overlay || __args.Length == 0 || __args[0] is not { } size) return;
            var st = size.GetType();
            if (st != s_sizeType) { s_sizeType = st; s_sizeX = st.GetField("X"); s_sizeY = st.GetField("Y"); }
            if (s_sizeX?.GetValue(size) is not int w || s_sizeY?.GetValue(size) is not int h || w <= 0 || h <= 0) return;
            if (s_loopHost?.GetValue(__instance) is not { } host) return;
            if (s_hostCamera?.GetValue(host) is not WorldCamera cam) return;

            Matrix4x4 view = cam.View;
            Matrix4x4 viewProj = view * cam.Projection((float)w / h, cam.Near, cam.ViewDistance);
            Vector3 eye = cam.Eye;
            var right = new Vector3(view.M11, view.M21, view.M31);

            var rigs = frame.Length <= MaxRigs ? frame : frame.OrderBy(r => Vector3.DistanceSquared(r.Root, eye)).Take(MaxRigs).ToArray();
            foreach (var rig in rigs) DrawRig(overlay, rig, viewProj, right, w, h);
            Interlocked.Increment(ref s_drawnFrames);
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref s_errors) <= 3)
                s_log?.Invoke("ActiveRagdoll debug view exception: " + ex.Message);
        }
    }

    // Colours: muscle strength.
    static readonly Vector4 Green = new(0.20f, 0.95f, 0.30f, 0.95f);
    static readonly Vector4 Yellow = new(1.00f, 0.88f, 0.15f, 0.95f);
    static readonly Vector4 Red = new(1.00f, 0.22f, 0.18f, 0.95f);
    static readonly Vector4 Ghost = new(0.55f, 0.85f, 1.00f, 0.38f);
    static readonly Vector4 Arrow = new(1.00f, 0.55f, 0.10f, 1.00f);
    static readonly Vector4 LabelColour = new(1f, 1f, 1f, 1f);

    public static Vector4 MuscleColour(float muscle) => muscle >= 0.7f ? Green : muscle >= 0.3f ? Yellow : Red;

    static void DrawRig(DebugOverlay o, RigDebugSnapshot rig, Matrix4x4 viewProj, Vector3 right, int w, int h)
    {
        var bodies = rig.Bodies;
        var centre = new Vector2[bodies.Length];
        var onScreen = new bool[bodies.Length];
        for (int i = 0; i < bodies.Length; i++)
            onScreen[i] = Project(bodies[i].Position, viewProj, w, h, out centre[i]);

        for (int i = 0; i < bodies.Length; i++)
        {
            var b = bodies[i];
            var col = MuscleColour(b.Muscle);

            // The animated target ("ghost"): a faint line from the parent's target to this one's.
            if (b.Parent >= 0 && Project(b.TargetPosition, viewProj, w, h, out var g1) &&
                Project(bodies[b.Parent].TargetPosition, viewProj, w, h, out var g0))
                o.Line(g0.X, g0.Y, g1.X, g1.Y, 1.5f, Ghost);

            if (!onScreen[i]) continue;

            // The pin: a tether from the body to where the animation has it, orange, stronger the more pinned (none for the pelvis).
            if (b.Pin > 0.02f && Project(b.TargetCentre, viewProj, w, h, out var pinTo))
                o.Line(centre[i].X, centre[i].Y, pinTo.X, pinTo.Y, 1.5f, new Vector4(1f, 0.55f, 0.1f, 0.25f + 0.65f * b.Pin));

            // The joint: parent body centre to this one.
            if (b.Parent >= 0 && onScreen[b.Parent])
                o.Line(centre[b.Parent].X, centre[b.Parent].Y, centre[i].X, centre[i].Y, 2f, col);

            // The capsule outline: two end centres along the body's Y, two side lines, two end caps.
            var axis = Vector3.Transform(Vector3.UnitY, b.Orientation);
            Vector3 half = axis * (b.Length * 0.5f);
            if (!Project(b.Position + half, viewProj, w, h, out var top) || !Project(b.Position - half, viewProj, w, h, out var bottom)) continue;
            float rPx = ProjectedRadius(b.Position, b.Radius, right, viewProj, w, h, centre[i]);
            DrawCapsule(o, top, bottom, rPx, col);
        }

        // The last hit: an arrow from the struck body along the blow, fading over a second.
        if (rig.HitAge < HitFadeSeconds && rig.HitBody >= 0 && rig.HitBody < bodies.Length && onScreen[rig.HitBody])
        {
            float fade = 1f - rig.HitAge / HitFadeSeconds;
            Vector3 from = bodies[rig.HitBody].Position;
            Vector3 to = from + rig.HitDirection * (10f + 18f * rig.HitStrength);   // world units: 10 = 1 m
            if (Project(to, viewProj, w, h, out var tip))
            {
                var col = Arrow with { W = Arrow.W * fade };
                var a = centre[rig.HitBody];
                o.Line(a.X, a.Y, tip.X, tip.Y, 3f + 3f * rig.HitStrength, col);
                var back = Vector2.Normalize(a - tip);
                if (float.IsFinite(back.X + back.Y))
                {
                    var side = new Vector2(-back.Y, back.X);
                    o.Line(tip.X, tip.Y, tip.X + (back.X + side.X * 0.6f) * 16f, tip.Y + (back.Y + side.Y * 0.6f) * 16f, 3f, col);
                    o.Line(tip.X, tip.Y, tip.X + (back.X - side.X * 0.6f) * 16f, tip.Y + (back.Y - side.Y * 0.6f) * 16f, 3f, col);
                }
            }
        }

        // The label over the head.
        int head = Array.FindIndex(bodies, b => b.Bone.EndsWith("Head", StringComparison.OrdinalIgnoreCase));
        int anchor = head >= 0 ? head : 0;
        if (anchor < bodies.Length && Project(bodies[anchor].Position + new Vector3(0f, 6f, 0f), viewProj, w, h, out var label))
        {
            float pinAvg = 0f; int pinN = 0; float muscleAvg = 0f;
            foreach (var b in bodies) { muscleAvg += b.Muscle; if (b.Pin >= 0f) { pinAvg += b.Pin; pinN++; } }
            string text = $"{rig.State}  blend {rig.Blend:0.00}  muscle {muscleAvg / Math.Max(1, bodies.Length):0.00}  pin {(pinN > 0 ? pinAvg / pinN : 0f):0.00}";
            float tw = o.MeasureText(text, 1f);
            o.Rect(label.X - tw * 0.5f - 3f, label.Y - 2f, label.X + tw * 0.5f + 3f, label.Y + 14f, new Vector4(0f, 0f, 0f, 0.55f));
            o.TextScaled(text, label.X - tw * 0.5f, label.Y, LabelColour, 1f);
        }
    }

    static void DrawCapsule(DebugOverlay o, Vector2 top, Vector2 bottom, float radiusPx, Vector4 col)
    {
        var d = top - bottom;
        float len = d.Length();
        Vector2 dir = len > 0.5f ? d / len : new Vector2(0f, -1f);
        var n = new Vector2(-dir.Y, dir.X) * radiusPx;
        o.Line(top.X + n.X, top.Y + n.Y, bottom.X + n.X, bottom.Y + n.Y, 1.5f, col);
        o.Line(top.X - n.X, top.Y - n.Y, bottom.X - n.X, bottom.Y - n.Y, 1.5f, col);
        Cap(o, top, dir, n, col);
        Cap(o, bottom, -dir, n, col);
    }

    /// <summary>A half circle of four short lines.</summary>
    static void Cap(DebugOverlay o, Vector2 end, Vector2 outward, Vector2 side, Vector4 col)
    {
        float r = side.Length();
        Vector2 p0 = end + side;
        for (int i = 1; i <= 4; i++)
        {
            float a = MathF.PI * i / 4f;
            Vector2 p1 = end + side * MathF.Cos(a) + outward * (r * MathF.Sin(a));
            o.Line(p0.X, p0.Y, p1.X, p1.Y, 1.5f, col);
            p0 = p1;
        }
    }

    static float ProjectedRadius(Vector3 centreWorld, float radius, Vector3 right, Matrix4x4 viewProj, int w, int h, Vector2 centrePx)
    {
        if (!Project(centreWorld + right * radius, viewProj, w, h, out var edge)) return 2f;
        return MathF.Max(1.5f, Vector2.Distance(centrePx, edge));
    }

    /// <summary>Row-vector System.Numerics view-projection to pixels (the nameplates' projection).</summary>
    public static bool Project(Vector3 world, Matrix4x4 viewProj, int screenW, int screenH, out Vector2 screen)
    {
        screen = Vector2.Zero;
        if (screenW <= 0 || screenH <= 0 || !float.IsFinite(world.X + world.Y + world.Z)) return false;
        var clip = Vector4.Transform(new Vector4(world, 1f), viewProj);
        if (!float.IsFinite(clip.W) || clip.W <= 0.05f) return false;
        float invW = 1f / clip.W;
        float ndcX = clip.X * invW, ndcY = clip.Y * invW;
        if (!float.IsFinite(ndcX + ndcY) || ndcX < -1.5f || ndcX > 1.5f || ndcY < -1.5f || ndcY > 1.5f) return false;
        screen = new Vector2((ndcX * 0.5f + 0.5f) * screenW, (0.5f - ndcY * 0.5f) * screenH);
        return true;
    }
}
