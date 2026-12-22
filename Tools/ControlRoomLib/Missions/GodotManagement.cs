using ControlRoomLib.Core;
using ControlRoomLib.Programs;
using JetBrains.Annotations;

namespace ControlRoomLib.Missions;

/// <summary>
///     Runs the version of Godot ControlRoom considers the latest (<see cref="ProgramGodotLatest" />) on the game
///     directory, so nobody has to know where Godot is installed on this machine.
///     Usage: godot [--player] [--blocking] [--import] [--install] [-- args for Godot]
///     - No flags: opens the editor and returns at once.
///     - `--player`: builds the game's C#, then runs the game instead of the editor.
///     - `--blocking`: waits for Godot to exit, streams its output, and fails on a nonzero exit code.
///     - `--import`: imports the project headlessly (writes missing `.uid` files) and stops there; with `--player`,
///     runs the game afterwards.
///     - `--install`: if this Godot isn't installed, downloads and installs it first.
///     - Everything after `--` goes to Godot as-is, e.g. `godot --player -- --quit-after 300 -- --myUserFlag`.
///     Godot's output always goes to a log file under .build/godot-logs, whose path is printed.
/// </summary>
[UsedImplicitly]
public class GodotManagement : Mission
{
    private const string PlayerFlag = "--player";
    private const string BlockingFlag = "--blocking";
    private const string ImportFlag = "--import";
    private const string InstallFlag = "--install";

    public GodotManagement(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    public override async Task Run()
    {
        MissionAssert.MissionVariableNotNull(MissionVariables, nameof(MissionVariables.GameDirectory));
        var projectDirectory = Path.GetFullPath(MissionVariables.GameDirectory!);
        MissionAssert.IsTrue(File.Exists(Path.Join(projectDirectory, "project.godot")),
            $"{projectDirectory} has no project.godot");

        var player = HasFlag(PlayerFlag);
        var blocking = HasFlag(BlockingFlag);
        var import = HasFlag(ImportFlag);

        await EnsureInstalled(HasFlag(InstallFlag));

        var godot = new ProgramGodotLatest(null);
        var logsDirectory = Path.GetFullPath(Path.Join(ControlRoomConstants.SandboxPath, "godot-logs"));
        Directory.CreateDirectory(logsDirectory);
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");

        if (import)
        {
            var importLogPath = Path.Join(logsDirectory, $"{timestamp}_import.log");
            await OutPipe.LogMessage($"Importing headlessly, log: {importLogPath}");

            // Pass-through args belong to whatever runs last: the game if there is one, otherwise the import
            await godot.ImportHeadless(projectDirectory, importLogPath, player ? [] : PassThroughArgs);
            if (!godot.WasSuccessful())
            {
                throw new MissionFailedException($"Godot import failed (exit code {godot.MostRecentExitCode}), see {importLogPath}");
            }

            if (!player)
            {
                return;
            }
        }

        var logPath = Path.Join(logsDirectory, $"{timestamp}_{(player ? "player" : "editor")}.log");
        await OutPipe.LogMessage($"Godot's output goes to {logPath}");

        if (player)
        {
            await BuildCSharp(projectDirectory);
            await godot.RunPlayer(projectDirectory, logPath, PassThroughArgs, blocking);
        }
        else
        {
            await godot.OpenEditor(projectDirectory, logPath, PassThroughArgs, blocking);
        }

        if (blocking && !godot.WasSuccessful())
        {
            throw new MissionFailedException($"Godot exited with code {godot.MostRecentExitCode}, see {logPath}");
        }
    }

    /// <summary>
    ///     Godot only builds C# when you press Play in the editor, so running the game from the command line would use
    ///     whatever was built last (or nothing). Build the game's project first; that also builds its Data project.
    /// </summary>
    private static async Task BuildCSharp(string projectDirectory)
    {
        var projectFiles = Directory.GetFiles(projectDirectory, "*.csproj");
        MissionAssert.IsTrue(projectFiles.Length == 1,
            $"Expected exactly one .csproj in {projectDirectory}, found {projectFiles.Length}");

        var dotnet = new ProgramDotnet(projectDirectory);
        await dotnet.Run("build", projectFiles[0]);
        if (!dotnet.WasSuccessful())
        {
            throw new MissionFailedException($"Building {projectFiles[0]} failed, see the output above");
        }
    }

    private static async Task EnsureInstalled(bool installIfMissing)
    {
        var release = ProgramGodotLatest.EditorVersion;

        if (release.IsInstalled())
        {
            if (installIfMissing)
            {
                await OutPipe.LogMessage($"Godot {release.VersionNumber} is already installed, nothing to install");
            }

            return;
        }

        if (!installIfMissing)
        {
            release.FailIfNotInstalled();
        }

        await release.Install();
    }

    private bool HasFlag(string flag)
    {
        return MissionArgs.Any(arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase));
    }
}
