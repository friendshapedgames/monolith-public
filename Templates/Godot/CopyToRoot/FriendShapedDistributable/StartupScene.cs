using Godot;
using SecretPlanGodot.Core;

namespace FriendShapedDistributable;

[Relay<ICoreStateProvider>]
public partial class StartupScene : Node
{
    private readonly CachedPackedScene<Node> _world = new("res://YOUR_FIRST_SCENE.tscn");

    public override void _Ready()
    {
        CoreState.LoadScene(_world, node => { });
    }
}