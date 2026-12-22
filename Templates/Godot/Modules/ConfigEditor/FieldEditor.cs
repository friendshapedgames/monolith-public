using Godot;
using SecretPlanGodot.ConfigEditor;

namespace FriendShaped.Modules.ConfigEditor;

public abstract partial class FieldEditor : Control
{
    public abstract void Initialize(ConfigField configField);
}