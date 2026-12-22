using System;
using Godot;

namespace FriendShaped.Modules.ConfigEditor;

/// <summary>
///     A control you click and drag on. While the mouse button is held, it reports how far the mouse moved each frame.
/// </summary>
public partial class DragSlider : Control
{
    private bool _isDragging;
    private bool _isHovered;

    [Export]
    private float _sensitivity = 1f;

    public override void _Ready()
    {
        MouseEntered += OnMouseEntered;
        MouseExited += OnMouseExited;
    }

    private void OnMouseEntered()
    {
        _isHovered = true;
    }

    private void OnMouseExited()
    {
        _isHovered = false;
    }

    public event Action<Vector2>? Dragged;
    public event Action? Released;

    public override void _Input(InputEvent inputEvent)
    {
        if (inputEvent is InputEventMouseButton inputEventMouseButton)
        {
            if (_isHovered)
            {
                if (inputEventMouseButton.Pressed)
                {
                    _isDragging = true;
                }
            }

            if (!inputEventMouseButton.Pressed)
            {
                _isDragging = false;
                Released?.Invoke();
            }
        }
    }

    public override void _Process(double delta)
    {
        if (_isDragging)
        {
            Dragged?.Invoke(Input.GetLastMouseScreenVelocity() * _sensitivity);
        }
    }
}
