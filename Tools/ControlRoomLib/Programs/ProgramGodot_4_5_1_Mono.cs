namespace ControlRoomLib.Programs;

// ReSharper disable once InconsistentNaming
public class ProgramGodot_4_5_1_Mono : ProgramGodot
{
    public static readonly GodotEditorVersion EditorVersion = new("4.5.1", "4.5.1-stable");

    public ProgramGodot_4_5_1_Mono(string? workingDirectory = null) : base(EditorVersion.ShortcutName, workingDirectory)
    {
    }
}