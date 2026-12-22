namespace ControlRoomLib.Programs;

// ReSharper disable once InconsistentNaming
public class ProgramGodot_4_6_2_Mono : ProgramGodot
{
    public static readonly GodotEditorVersion EditorVersion = new("4.6.2", "4.6.2-stable");

    public ProgramGodot_4_6_2_Mono(string? workingDirectory = null) : base(EditorVersion.ShortcutName, workingDirectory)
    {
    }
}