namespace ControlRoomLib.Programs;

// ReSharper disable once InconsistentNaming
public class ProgramGodot_4_5_0_Mono : ProgramGodot
{
    public static readonly GodotEditorVersion EditorVersion = new("4.5.0", "4.5-stable");

    public ProgramGodot_4_5_0_Mono(string? workingDirectory = null) : base(EditorVersion.ShortcutName, workingDirectory)
    {
    }
}