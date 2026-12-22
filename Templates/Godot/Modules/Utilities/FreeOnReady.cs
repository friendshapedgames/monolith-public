using Godot;

namespace FriendShaped.Modules.Utilities;

public partial class FreeOnReady : Node
{
    public override void _Ready()
    {
        QueueFree();
    }
}