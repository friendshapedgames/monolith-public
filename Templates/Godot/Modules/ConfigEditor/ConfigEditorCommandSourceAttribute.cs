using System;

namespace FriendShaped.Modules.ConfigEditor;

/// <summary>
///     Marks a static method that generates commands for the Config Editor's command palette, e.g. one command per config
///     of some type. The method must be static, return <c>IEnumerable&lt;ConfigEditor.CommandPaletteCommand&gt;</c>, and
///     take either no parameters or one <see cref="ConfigEditor" />. It's called each time the palette opens, so new
///     configs show up without a restart. A method with any other signature is skipped with an error. For a single fixed
///     command, use <see cref="ConfigEditorCommandAttribute" />.
/// </summary>
/// <example>
///     <code>
/// [ConfigEditorCommandSource]
/// public static IEnumerable&lt;ConfigEditor.CommandPaletteCommand&gt; OpenBirdsByBiomeCommands(ConfigEditor editor)
/// {
///     foreach (var biome in ConfigServer.Instance.GetAllInstancesOfType&lt;Biome&gt;())
///     {
///         yield return new ConfigEditor.CommandPaletteCommand($"Open All {biome.UidAsEnum()} Birds",
///             () => OpenBirdsInBiome(editor, biome));
///     }
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Method)]
public class ConfigEditorCommandSourceAttribute : Attribute
{
}
