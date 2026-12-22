using System;

namespace FriendShaped.Modules.ConfigEditor;

/// <summary>
///     Adds a static method to the Config Editor's command palette (Ctrl+P), so a game can add its own commands without
///     editing the module. The method must be static and return <c>void</c>, and take either no parameters or one
///     <see cref="ConfigEditor" /> (to call <see cref="ConfigEditor.CloseAllPanes" />,
///     <see cref="ConfigEditor.MarkDirty" /> and the like). A method with any other signature is skipped with an error.
///     For a batch of commands generated from data, use <see cref="ConfigEditorCommandSourceAttribute" />.
/// </summary>
/// <example>
///     <code>
/// [ConfigEditorCommand("Reload Configs")]
/// public static void ReloadConfigsFromEditor(ConfigEditor editor)
/// {
///     ReloadAllContent();
///     editor.CloseAllPanes();
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Method)]
public class ConfigEditorCommandAttribute : Attribute
{
    /// <summary>
    ///     Creates the attribute.
    /// </summary>
    /// <param name="text">The command's name, as listed and searched in the palette.</param>
    public ConfigEditorCommandAttribute(string text)
    {
        Text = text;
    }

    /// <summary>
    ///     The command's name, as listed and searched in the palette.
    /// </summary>
    public string Text { get; }
}
