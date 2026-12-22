using Godot;

namespace SecretPlanGodot.Core;

public static class InputUtilities
{
    /// <summary>
    ///     Gets all bound actions and events
    /// </summary>
    public static IEnumerable<(string actionName, InputEvent[] inputEvent)> AllBoundActionsAndEvents()
    {
        foreach (var actionName in GetAllGameplayActions())
        {
            if (actionName.StartsWith("ui_") || actionName.StartsWith("__debug"))
            {
                // ignore built-in actions and actions that come from FreeCam
                continue;
            }

            var inputEvents = GetInputEventsForAction(actionName);

            yield return (actionName, inputEvents);
        }
    }

    public static InputEvent[] GetInputEventsForAction(string actionName)
    {
        return InputMap.ActionGetEvents(actionName)?.ToArray() ?? [];
    }

    public static IEnumerable<string> GetAllGameplayActions()
    {
        foreach (var actionName in InputMap.GetActions())
        {
            if (actionName.ToString().StartsWith("ui_") || actionName.ToString().StartsWith("__debug"))
            {
                // ignore built-in actions and actions that come from FreeCam
                continue;
            }

            yield return actionName;
        }
    }

    /// <summary>
    ///     Sends the same press and release that Godot sends for one notch of a real mouse wheel.
    /// </summary>
    /// <param name="wheelButton">Which way the wheel turned</param>
    /// <param name="source">The gesture that caused it, which decides the position and modifier keys</param>
    /// <param name="viewport">The viewport that received the gesture</param>
    public static void SendWheelNotch(MouseButton wheelButton, InputEventGesture source, Viewport viewport)
    {
        // Events reach nodes in viewport coordinates, but ParseInputEvent expects window coordinates
        var windowPosition = viewport.GetFinalTransform() * source.Position;

        foreach (var isPressed in new[] { true, false })
        {
            Input.ParseInputEvent(new InputEventMouseButton
            {
                ButtonIndex = wheelButton,
                Pressed = isPressed,
                Factor = 1f,
                Position = windowPosition,
                GlobalPosition = windowPosition,
                WindowId = source.WindowId,
                ShiftPressed = source.ShiftPressed,
                CtrlPressed = source.CtrlPressed,
                AltPressed = source.AltPressed,
                MetaPressed = source.MetaPressed
            });
        }
    }
}