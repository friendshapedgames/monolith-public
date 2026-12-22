using Godot;
using Newtonsoft.Json;
using SecretPlanGodot.Configuration;

namespace SecretPlanGodot.Core;

// The old (pre-modules) path, for games that haven't pulled the ConfigEditor module. The module looks this type up
// itself, at res://modules/ConfigEditor/, so this attribute goes once no game uses the old layout.
[CustomEditor("res://FriendShapedPlugin/ConfigEditor/Scenes/Vector3Editor.tscn")]
public record struct SerializedVector2(
    [property: JsonProperty("x")] float X,
    [property: JsonProperty("y")] float Y)
{
    public Vector2 ToVector2()
    {
        return new Vector2(X, Y);
    }

    public static SerializedVector2 FromVector2(Vector2 vector)
    {
        return new SerializedVector2(vector.X, vector.Y);
    }
}