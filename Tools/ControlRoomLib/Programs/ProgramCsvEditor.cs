using ControlRoomLib.BaseMissions;
using ControlRoomLib.Core;

namespace ControlRoomLib.Programs;

/// <summary>
///     The user's CSV editor of choice, configured via the `csv-editor` shortcut.
///     Must accept a file path as its only argument and keep running until the user closes the window.
/// </summary>
public class ProgramCsvEditor : ExternalProgramFromShortcut
{
    public const string ShortcutName = "csv-editor";

    public ProgramCsvEditor(string? workingDirectory = null) : base(ShortcutName, workingDirectory,
        $"Set this to the path of the CSV editor you'd like to use (it should take a file path as its argument).\n" +
        $"hint: {ControlRoomConstants.GenerateMissionCommand<Shortcut>($"add {ShortcutName} <path-to-exe>")}")
    {
    }

    /// <summary>
    ///     Opens the file in the editor and waits for the editor to exit.
    /// </summary>
    /// <param name="path">Path to the csv file to edit.</param>
    public async Task EditAndWait(string path)
    {
        await Run($"\"{path}\"");
    }
}
