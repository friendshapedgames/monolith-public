using Godot;
using Newtonsoft.Json;
using SecretPlanGodot.Configuration;

namespace SecretPlanGodot.Core;

// The old (pre-modules) path, for games that haven't pulled the ConfigEditor module. The module looks this type up
// itself, at res://modules/ConfigEditor/, so this attribute goes once no game uses the old layout.
[CustomEditor("res://FriendShapedPlugin/ConfigEditor/Scenes/Vector3Editor.tscn")]
public record struct SerializedVector3(
    [property: JsonProperty("x")] float X,
    [property: JsonProperty("y")] float Y,
    [property: JsonProperty("z")] float Z)
{
    public Vector3 ToVector3()
    {
        return new Vector3(X, Y, Z);
    }

    public static SerializedVector3 FromVector3(Vector3 vector)
    {
        return new SerializedVector3(vector.X, vector.Y, vector.Z);
    }
}