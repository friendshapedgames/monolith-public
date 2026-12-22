using Godot;
using SecretPlanCore.Configuration;
using SecretPlanGodot.Core;

namespace FriendShaped.Modules.ConfigEditor;

public partial class ConfigInstanceTitleDisplay : Control
{
    private readonly CachedNode<Label> _classInfo = new("ClassInfo");
    private readonly CachedNode<Button> _copyIdButton = new("HBoxContainer/CopyIdButton");
    private readonly CachedNode<Label> _infoLabel = new("HBoxContainer/InstanceInfo");
    private readonly CachedNode<Label> _nameLabel = new("InstanceName");
    private uint _instanceId;

    public void Initialize(Config instance)
    {
        _instanceId = instance.InstanceInfo.InstanceId;
        var instanceInfo = instance.InstanceInfo;

        Refresh(instanceInfo.InstanceId);
    }

    private void Refresh(uint uid)
    {
        if (_instanceId != uid)
        {
            return;
        }

        var instance = ConfigServer.Instance.GetInstanceUntyped(uid);

        if (instance != null)
        {
            var instanceInfo = instance.InstanceInfo;

            _nameLabel.Get(this).Text = instanceInfo.NameWithoutPathOrExtensionOrType();
            var infoText = $"{instanceInfo.TypeId} - {instanceInfo.InstanceId}";

            _classInfo.Get(this).Text = GetClassInfoText(instance) + GetReadonlyString(instance);
            _infoLabel.Get(this).Text = infoText;
        }
        else
        {
            _nameLabel.Get(this).Text = _instanceId.ToString();
            _infoLabel.Get(this).Text = "???";
        }
    }

    private string GetReadonlyString(Config instance)
    {
        if (instance.Origin.IsWritable())
        {
            return string.Empty;
        }

        return " (Readonly)";
    }

    private static string GetClassInfoText(Config instance)
    {
        switch (instance.Origin.GetOriginType())
        {
            case ConfigOriginType.BaseGame:
                return "Vanilla";
            case ConfigOriginType.LocalModsFolder:
                return "Local Mod";
            case ConfigOriginType.ExternalWorkshop:
                return "External Workshop";
        }

        return "Unknown Origin";
    }

    public override void _EnterTree()
    {
        ConfigServer.Instance.EditorConfigChanged += OnConfigChanged;
        _copyIdButton.Get(this).Pressed += OnCopyButtonPressed;
    }

    private void OnCopyButtonPressed()
    {
        DisplayServer.ClipboardSet(_instanceId.ToString());
    }

    public override void _ExitTree()
    {
        ConfigServer.Instance.EditorConfigChanged -= OnConfigChanged;
        _copyIdButton.Get(this).Pressed -= OnCopyButtonPressed;
    }

    private void OnConfigChanged(uint id)
    {
        Refresh(id);
    }
}
