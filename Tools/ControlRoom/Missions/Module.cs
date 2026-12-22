using ControlRoomLib.Core;
using JetBrains.Annotations;
using SecretPlanCore.ArgumentParsing;

namespace ControlRoom.Missions;

/// <summary>
///     Copies modules (folders of code and scenes shared between games) between their canonical copy in
///     `Templates/Godot/Modules/&lt;Module&gt;/` and a game's `modules/&lt;Module&gt;/`.
///     `module pull &lt;Module&gt; --gamedirectory=&lt;Game&gt; [--force] [--dryrun]` copies the template's version into the game.
///     `module push &lt;Module&gt; --gamedirectory=&lt;Game&gt; [--force] [--dryrun]` copies the game's version back into the template.
///     Either one refuses to overwrite files that were edited since the last copy, unless given --force.
///     --dryrun reports what either one would do without changing any files.
/// </summary>
[UsedImplicitly]
public class Module : Mission
{
    public const string TemplateModulesFolder = "Templates/Godot/Modules";
    private const string GameModulesFolder = "modules";

    public Module(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    /// <summary>
    ///     Sets up a copy of one module between the templates folder and a game, with that game's placeholders.
    /// </summary>
    /// <param name="moduleName">The module's folder name, e.g. "Popups"</param>
    /// <param name="gameDirectory">The game's folder at the repo root, e.g. "CardGame"</param>
    public static ModuleCopy CreateCopy(string moduleName, string gameDirectory)
    {
        // Forward slashes work on every OS and keep the paths in log messages consistent
        var templateRoot = $"{TemplateModulesFolder}/{moduleName}";
        var gameRoot = $"{gameDirectory}/{GameModulesFolder}/{moduleName}";
        var placeholders = new List<(string Placeholder, string Value)>
        {
            ("DATA_ASSEMBLY", $"{gameDirectory}Data")
        };

        return new ModuleCopy(moduleName, templateRoot, gameRoot, placeholders);
    }

    public override async Task Run()
    {
        var command = PositionalArgs.Get(0, "Command").ParseAsSpecificString("pull", "push");
        var moduleName = PositionalArgs.Get(1, "Module Name").ParseAsString();
        MissionAssert.MissionVariableNotNull(MissionVariables, nameof(MissionVariables.GameDirectory));
        var gameDirectory = MissionVariables.GameDirectory!;
        var arguments = ArgumentBundle.Generate<ModuleArguments>(MissionArgs);
        var force = arguments.Force;

        var moduleCopy = CreateCopy(moduleName, gameDirectory);
        var templateRoot = moduleCopy.TemplateRoot;
        var gameRoot = moduleCopy.GameRoot;

        ModuleCopyPlan plan;
        if (command == "pull")
        {
            if (!Directory.Exists(templateRoot))
            {
                throw new MissionFailedException($"No module at {templateRoot}. Available modules:\n{AvailableModules()}");
            }

            plan = moduleCopy.PlanPull(force);
        }
        else
        {
            if (!Directory.Exists(gameRoot))
            {
                throw new MissionFailedException($"{gameDirectory} has no {moduleName} module at {gameRoot}");
            }

            plan = moduleCopy.PlanPush(force);
        }

        var destination = command == "pull" ? gameRoot : templateRoot;

        foreach (var warning in plan.Warnings)
        {
            await OutPipe.LogWarning(warning);
        }

        if (plan.Conflicts.Count > 0)
        {
            var conflictLines = plan.Conflicts.Select(a => $"- {a.Path}: {a.Reason}");
            var advice = command == "pull"
                ? "Push the game's edits to the template first, or rerun with --force to discard them."
                : "Pull the template first and redo your edits on top, or rerun with --force to overwrite the template.";
            var conflictSummary =
                $"{plan.Conflicts.Count} file(s) in {destination} were changed since the last copy.\n" +
                $"{string.Join("\n", conflictLines)}\n{advice}";

            if (!arguments.DryRun)
            {
                throw new MissionFailedException($"Nothing was copied: {conflictSummary}");
            }

            // A dry run still shows the rest of the plan, so the conflicts are only a warning here
            await OutPipe.LogWarning($"A real run would refuse: {conflictSummary}");
        }
        else if (!arguments.DryRun)
        {
            moduleCopy.Apply(plan);
        }

        await LogPlan(plan, command, moduleName, destination, arguments.DryRun);
    }

    /// <summary>
    ///     Logs what a copy did, or, on a dry run, what it would do.
    /// </summary>
    /// <param name="plan">The copy's plan</param>
    /// <param name="command">"pull" or "push"</param>
    /// <param name="moduleName">The module's folder name</param>
    /// <param name="destination">The folder the copy writes into</param>
    /// <param name="dryRun">Whether the plan was only worked out, not applied</param>
    private async Task LogPlan(ModuleCopyPlan plan, string command, string moduleName, string destination,
        bool dryRun)
    {
        var forcedVerb = dryRun ? "Would force" : "Forced";
        var writeVerb = dryRun ? "Would write" : "Wrote";
        var deleteVerb = dryRun ? "Would delete" : "Deleted";

        foreach (var forced in plan.Forced)
        {
            await OutPipe.LogWarning($"{forcedVerb}: {forced.Path} ({forced.Reason})");
        }

        foreach (var write in plan.Writes)
        {
            await OutPipe.LogMessage($"{writeVerb} {write.Path}");
        }

        foreach (var delete in plan.Deletes)
        {
            await OutPipe.LogMessage($"{deleteVerb} {delete}");
        }

        if (command == "push" && plan.Substituted.Count > 0)
        {
            // Restoring placeholders is a plain text replace, so check this list for false positives
            var restoredVerb = dryRun ? "Would restore" : "Restored";
            await OutPipe.LogMessage(
                $"{restoredVerb} placeholders in:\n{string.Join("\n", plan.Substituted.Select(a => $"- {a}"))}");
        }

        var counts =
            $"{plan.Writes.Count} written, {plan.Deletes.Count} deleted, {plan.UnchangedCount} unchanged, into {destination}";
        await OutPipe.LogMessage(dryRun
            ? $"Dry run of {command} {moduleName}, nothing was changed. Would have: {counts}"
            : $"{command} {moduleName}: {counts}");
    }

    private static string AvailableModules()
    {
        if (!Directory.Exists(TemplateModulesFolder))
        {
            return "(none, there's no Templates/Godot/Modules folder yet)";
        }

        return string.Join("\n", Directory.GetDirectories(TemplateModulesFolder).Select(a => "- " + Path.GetFileName(a)));
    }

    private record ModuleArguments : IArgumentBundle
    {
        [Argument("force")]
        public bool Force { get; set; }

        /// <summary>
        ///     Report what the copy would write and delete, without changing any files.
        /// </summary>
        [Argument("dryRun")]
        public bool DryRun { get; set; }
    }
}
