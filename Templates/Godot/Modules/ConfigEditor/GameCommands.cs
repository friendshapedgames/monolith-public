using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SecretPlanGodot.Core;

namespace FriendShaped.Modules.ConfigEditor;

/// <summary>
///     The game's own command palette commands: static methods marked with <see cref="ConfigEditorCommandAttribute" /> or
///     <see cref="ConfigEditorCommandSourceAttribute" />. The module is compiled into the game, so this scans its own
///     assembly, once, the first time the palette opens.
/// </summary>
public static class GameCommands
{
    private const BindingFlags AllMethods =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance |
        BindingFlags.DeclaredOnly;

    private static readonly Lazy<List<Func<ConfigEditor, IEnumerable<ConfigEditor.CommandPaletteCommand>>>> Factories =
        new(FindFactories);

    /// <summary>
    ///     The game's commands for this editor, sorted by text.
    /// </summary>
    /// <param name="editor">The editor the commands act on.</param>
    public static IEnumerable<ConfigEditor.CommandPaletteCommand> For(ConfigEditor editor)
    {
        return Factories.Value.SelectMany(factory => factory(editor)).OrderBy(command => command.Text);
    }

    private static List<Func<ConfigEditor, IEnumerable<ConfigEditor.CommandPaletteCommand>>> FindFactories()
    {
        var result = new List<Func<ConfigEditor, IEnumerable<ConfigEditor.CommandPaletteCommand>>>();

        foreach (var type in typeof(GameCommands).Assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(AllMethods))
            {
                var command = method.GetCustomAttribute<ConfigEditorCommandAttribute>();
                if (command != null)
                {
                    var factory = CommandFactory(command, method);
                    if (factory != null)
                    {
                        result.Add(factory);
                    }
                }

                if (method.IsDefined(typeof(ConfigEditorCommandSourceAttribute)))
                {
                    var factory = SourceFactory(method);
                    if (factory != null)
                    {
                        result.Add(factory);
                    }
                }
            }
        }

        return result;
    }

    private static Func<ConfigEditor, IEnumerable<ConfigEditor.CommandPaletteCommand>>? CommandFactory(
        ConfigEditorCommandAttribute command, MethodInfo method)
    {
        if (method.IsStatic && method.ReturnType == typeof(void))
        {
            if (TakesNoParameters(method))
            {
                var action = method.CreateDelegate<Action>();
                return _ => [new ConfigEditor.CommandPaletteCommand(command.Text, action)];
            }

            if (TakesOnlyTheEditor(method))
            {
                var action = method.CreateDelegate<Action<ConfigEditor>>();
                return editor => [new ConfigEditor.CommandPaletteCommand(command.Text, () => action(editor))];
            }
        }

        LocalClient.Error(
            $"[{nameof(ConfigEditorCommandAttribute)}] on {Describe(method)} was skipped: it must be static, return void, " +
            $"and take no parameters or one {nameof(ConfigEditor)}.");
        return null;
    }

    private static Func<ConfigEditor, IEnumerable<ConfigEditor.CommandPaletteCommand>>? SourceFactory(MethodInfo method)
    {
        if (method.IsStatic && method.ReturnType == typeof(IEnumerable<ConfigEditor.CommandPaletteCommand>))
        {
            if (TakesNoParameters(method))
            {
                var source = method.CreateDelegate<Func<IEnumerable<ConfigEditor.CommandPaletteCommand>>>();
                return _ => source();
            }

            if (TakesOnlyTheEditor(method))
            {
                return method.CreateDelegate<Func<ConfigEditor, IEnumerable<ConfigEditor.CommandPaletteCommand>>>();
            }
        }

        LocalClient.Error(
            $"[{nameof(ConfigEditorCommandSourceAttribute)}] on {Describe(method)} was skipped: it must be static, " +
            $"return IEnumerable<{nameof(ConfigEditor)}.{nameof(ConfigEditor.CommandPaletteCommand)}>, " +
            $"and take no parameters or one {nameof(ConfigEditor)}.");
        return null;
    }

    private static bool TakesNoParameters(MethodInfo method)
    {
        return method.GetParameters().Length == 0;
    }

    private static bool TakesOnlyTheEditor(MethodInfo method)
    {
        var parameters = method.GetParameters();
        return parameters.Length == 1 && parameters[0].ParameterType == typeof(ConfigEditor);
    }

    private static string Describe(MethodInfo method)
    {
        return $"{method.DeclaringType?.FullName}.{method.Name}";
    }
}
