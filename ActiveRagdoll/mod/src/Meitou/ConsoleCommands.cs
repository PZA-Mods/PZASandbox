// PZA's Active Ragdoll Prototype for Meitou. Author: PZA. Licence: GPLv3 or later.
// The console command `ragdoll help | status` (multiplayer pass 0.9.1, 2026-12-13: every multiplayer mod has admin console commands with
// documentation). Active Ragdoll only moves bodies on this player's own screen (display only, nothing on the server or in the save), so both
// subcommands are read-only, anyone may run them, nothing is sent to a server and there are no admin subcommands (on / off / reset / reload have
// nothing in the world to act on; the mod's own switch is the "Enabled" setting on Settings > Mods).
using Meitou.Modding;

namespace PZA.ActiveRagdoll.Meitou;

public static class ConsoleCommands
{
    public const string Name = "ragdoll";

    /// <summary>The command's words, kept in one table so they can be translated with the mod's other strings.</summary>
    public static readonly Dictionary<string, string> Text = new()
    {
        ["about"] = "PZA's Active Ragdoll: physical hit reactions on this player's screen (help, status)",
        ["help"] =
            "ragdoll help    - this list (anyone)\n" +
            "ragdoll status  - version, on/off, joined game or own world, the ground used, rigs, hits and reactions (anyone)\n" +
            "Active Ragdoll is display-only: it moves bodies on your own screen from the game's hits and changes nothing on the server or in the save,\n" +
            "so it has no admin subcommands. Switch it on or off on Settings > Mods. More: the mod's README, \"Admin commands\".",
    };

    /// <summary>Registers the command; returns one line for the log.</summary>
    public static string Register(ModContext context, string version)
    {
        try
        {
            context.AddConsoleCommand(Name, "ragdoll help | status", Text["about"], c => Run(c.Arguments, version));
            return "console command: ragdoll help | status";
        }
        catch (Exception e) { return "console command not added: " + e.Message; }
    }

    /// <summary>The answer to the command's words (public for the offline check).</summary>
    public static string Run(IReadOnlyList<string> arguments, string version)
    {
        string sub = arguments.Count > 0 ? arguments[0].ToLowerInvariant() : "help";
        return sub == "status" ? $"PZA's Active Ragdoll {version}\n" + ReposePatch.StatusText() : Text["help"];
    }
}
