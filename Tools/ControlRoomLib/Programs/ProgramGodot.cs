using ControlRoomLib.Core;

namespace ControlRoomLib.Programs;

public abstract class ProgramGodot : ExternalProgramFromShortcut
{
    public ProgramGodot(string shortcut, string? workingDirectory = null) : base(shortcut, workingDirectory, null)
    {
    }

    public async Task RunPresetBuild(string projectDirectory, string exeNameWithoutExtension, BuildTarget buildTarget)
    {
        var outputDirectory = GetOutputDirectoryForProject(projectDirectory, buildTarget);

        if (outputDirectory.Exists)
        {
            await OutPipe.LogMessage($"Clearing {outputDirectory.FullName} before we start build.");

            try
            {
                outputDirectory.Delete(true);
            }
            catch (Exception e)
            {
                await OutPipe.LogWarning($"Could not fully clear {outputDirectory}: {e}");
            }
        }

        await OutPipe.LogMessage($"Creating {outputDirectory.FullName}");
        outputDirectory.Create();

        await Run(
            $"--headless --export-release \"{buildTarget.GodotBuildTemplateName}\" \"{Path.Join(outputDirectory.FullName, buildTarget.GetExeName(exeNameWithoutExtension))}\" --path \"{projectDirectory}\"");
    }

    public DirectoryInfo GetOutputDirectoryForProject(string projectDirectory, BuildTarget buildTarget)
    {
        return new DirectoryInfo(Path.Join("./", ".build", projectDirectory, buildTarget.ShortHandName));
    }

    public async Task<string> GetVersion()
    {
        return await RunAndGetOutput("--version");
    }

    /// <summary>
    ///     Opens the project in the Godot editor
    /// </summary>
    /// <param name="projectDirectory">Folder holding the project.godot</param>
    /// <param name="logFilePath">Where Godot writes its output</param>
    /// <param name="extraArgs">Appended to Godot's command line as-is</param>
    /// <param name="blocking">Wait for the editor to close (and stream its output) rather than returning at once</param>
    public async Task OpenEditor(string projectDirectory, string logFilePath, IEnumerable<string> extraArgs,
        bool blocking)
    {
        await Launch(["-e", "--path", projectDirectory, "--log-file", logFilePath, ..extraArgs], blocking);
    }

    /// <summary>
    ///     Runs the project's game, without the editor
    /// </summary>
    /// <param name="projectDirectory">Folder holding the project.godot</param>
    /// <param name="logFilePath">Where Godot writes its output</param>
    /// <param name="extraArgs">Appended to Godot's command line as-is</param>
    /// <param name="blocking">Wait for the game to exit (and stream its output) rather than returning at once</param>
    public async Task RunPlayer(string projectDirectory, string logFilePath, IEnumerable<string> extraArgs,
        bool blocking)
    {
        await Launch(["--path", projectDirectory, "--log-file", logFilePath, ..extraArgs], blocking);
    }

    /// <summary>
    ///     Scans and imports the project headlessly, then quits. This writes any missing `.uid` and `.import` files.
    ///     Always waits.
    /// </summary>
    /// <param name="projectDirectory">Folder holding the project.godot</param>
    /// <param name="logFilePath">Where Godot writes its output</param>
    /// <param name="extraArgs">Appended to Godot's command line as-is</param>
    public async Task ImportHeadless(string projectDirectory, string logFilePath, IEnumerable<string> extraArgs)
    {
        await Launch(["--headless", "--import", "--path", projectDirectory, "--log-file", logFilePath, ..extraArgs],
            true);
    }

    private async Task Launch(string[] args, bool blocking)
    {
        if (blocking)
        {
            await Run(args);
        }
        else
        {
            await StartDetached(args);
        }
    }
}