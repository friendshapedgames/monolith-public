using FriendShapedDistributable;
using Godot;
using SecretPlanCore.Core;
using SecretPlanGodot.Core;

namespace FriendShaped.Modules.Popups;

[Relay<ICoreStateProvider>]
public partial class PopupTree : Control
{
    private PopupManager PopupManager => CoreState.PopupManager;

    private readonly CachedNode<AudioStreamPlayer> _closeSoundPlayer = new("CloseSound");
    private readonly CachedNode<AudioStreamPlayer> _openSoundPlayer = new("OpenSound");

    private readonly CachedPackedScene<PopupShell> _popupShell =
        new("res://modules/Popups/Scenes/PopupShell.tscn");

    private Control? _focusReturn;
    private AudioStream? _pendingCloseSound;

    public override void _EnterTree()
    {
        Visible = false;
        PopupManager.PopupRequested += OpenPopup;
    }

    public override void _ExitTree()
    {
        if (_focusReturn.IsValidAndNotQueuedForDeletion())
        {
            CallDeferred(Control.MethodName.GrabFocus, _focusReturn);
        }

        PopupManager.PopupRequested -= OpenPopup;
    }

    public override void _Process(double delta)
    {
        if (PopupManager.TryPeek(out var topPopupShell))
        {
            if (PopupController.IsPopupShellValid(topPopupShell))
            {
                Visible = true;

                // popup is not null, IsPopupShellValid should have confirmed that.
                var topPopup = topPopupShell.Popup!;

                _pendingCloseSound = topPopup.CloseSound;

                if (!topPopup.HasFinishedOpening)
                {
                    PopupManager.MarkOpened(topPopup);
                }
            }
            else
            {
                // Popup (or it's shell, or both) is invalid, pop the stack
                PopupManager.Pop();

                topPopupShell?.QueueFree();

                CoreState.MouseLock.LockMouse();

                if (_pendingCloseSound != null)
                {
                    var closeSoundPlayer = _closeSoundPlayer.Get(this);
                    closeSoundPlayer.Stream = _pendingCloseSound;
                    closeSoundPlayer.Play();
                }
            }
        }
        else
        {
            Visible = false;
        }
    }

    private void OpenPopup(PopupController popupInstance, Control? focusReturn)
    {
        var shell = _popupShell.LoadAndInstantiate();
        shell.Name = $"PopupShell_{popupInstance.Name}";
        AddChild(shell);
        PopupManager.Push(shell);
        CoreState.MouseLock.FreeMouse();
        PerfClamps.Start("add_child");
        shell.SetPopup(popupInstance);
        PerfClamps.End("add_child");

        if (popupInstance.OpenSound != null)
        {
            var openSoundPlayer = _openSoundPlayer.Get(this);
            openSoundPlayer.Stream = popupInstance.OpenSound;
            openSoundPlayer.Play();
        }

        var customScrim = popupInstance.InstantiateCustomScrim();
        if (customScrim != null)
        {
            shell.SetScrim(customScrim);
        }

        CoreState.NavigationSystem.FocusState.SetNavigationOwner(popupInstance);
        _focusReturn = focusReturn;
    }
}
