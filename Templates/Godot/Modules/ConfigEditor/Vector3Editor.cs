using Godot;
using SecretPlanGodot.ConfigEditor;
using SecretPlanGodot.Configuration;
using SecretPlanGodot.Core;

namespace FriendShaped.Modules.ConfigEditor;

public partial class Vector3Editor : FieldEditor
{
    private readonly CachedNode<NumberEditor> _x = new("X");
    private readonly CachedNode<NumberEditor> _y = new("Y");
    private readonly CachedNode<NumberEditor> _z = new("Z");
    private readonly CachedNode<DragSlider> _dragSlider = new("Slider");
    private ConfigField? _configField;

    private NumberEditor X => _x.Get(this);
    private NumberEditor Y => _y.Get(this);
    private NumberEditor Z => _z.Get(this);
    private DragSlider DragSlider => _dragSlider.Get(this);

    public override void Initialize(ConfigField configField)
    {
        _configField = configField;
        X.Visible = false;
        Y.Visible = false;
        Z.Visible = false;

        Refresh();

        DragSlider.Visible = _configField.AssociatedType == typeof(SerializedVector2);
    }

    public override void _EnterTree()
    {
        DragSlider.Dragged += HandleDragged;
    }

    public override void _ExitTree()
    {
        DragSlider.Dragged -= HandleDragged;
    }

    /// <summary>
    ///     Shows and initializes one number editor per subfield the vector has, so a Vector2 hides Z.
    /// </summary>
    private void Refresh()
    {
        if (_configField == null)
        {
            return;
        }

        foreach (var subField in _configField.GetSubfields())
        {
            if (subField.RealMemberName == nameof(SerializedVector3.X))
            {
                X.Visible = true;
                X.Initialize(subField);
            }

            if (subField.RealMemberName == nameof(SerializedVector3.Y))
            {
                Y.Visible = true;
                Y.Initialize(subField);
            }

            if (subField.RealMemberName == nameof(SerializedVector3.Z))
            {
                Z.Visible = true;
                Z.Initialize(subField);
            }
        }
    }

    private void HandleDragged(Vector2 offset)
    {
        if (_configField?.GetValue() is SerializedVector2 vector2)
        {
            _configField.SetValue(SerializedVector2.FromVector2(vector2.ToVector2() + offset));
            Refresh();
        }
    }
}
