using Godot;
using SecretPlanCore.Core;
using SecretPlanGodot.Core;

namespace FriendShaped.Modules.ConfigEditor;

/// <summary>
///     Facts about how the game is running that the editor needs. Module-local because TOOLS is only defined when
///     compiling the game itself, not a shared package.
/// </summary>
public static class ConfigEditorEnvironment
{
    public static readonly bool IsEditor =
#if TOOLS
        true;
#else
        false;
#endif

    /// <summary>
    ///     The project's folder on disk, where the editor writes base-game configs. Only meaningful in the Godot editor.
    /// </summary>
    public static RealFileSystem EditorProjectRoot
    {
        get
        {
#if !TOOLS
            LocalClient.Error("EditorProjectRoot was requested outside of editor context, this won't work.");
#endif

            return new RealFileSystem(ProjectSettings.GlobalizePath("res://"));
        }
    }
}
