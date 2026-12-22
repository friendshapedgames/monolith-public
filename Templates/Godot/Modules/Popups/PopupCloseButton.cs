using DATA_ASSEMBLY.DistributableConfig;
using FriendShapedDistributable;
using Godot;
using SecretPlan.Generated;
using SecretPlanGodot.Core;

namespace FriendShaped.Modules.Popups;

[Relay<ICoreStateProvider>]
public partial class PopupCloseButton : Button
{
    private readonly CachedAncestor<PopupController> _popup = new();

    public override void _EnterTree()
    {
        Pressed += OnPressed;
        LocalizationServer.LocaleChanged += OnLocaleChanged;
    }

    public override void _ExitTree()
    {
        Pressed -= OnPressed;
        LocalizationServer.LocaleChanged -= OnLocaleChanged;
    }

    private void OnLocaleChanged()
    {
        if (Text != string.Empty)
        {
            Text = LocalizationServer.Instance.TranslateWithCurrentLocale(LocalizationTableIds.popup__close);
        }
    }

    public override void _Process(double delta)
    {
        Visible = CoreState.PopupManager.TopPopup == _popup.GetOrNull(this);
    }

    private void OnPressed()
    {
        if (!Visible)
        {
            // If the button is not visible, it doesn't work
            return;
        }

        _popup.GetOrNull(this)?.ClosePopup();
    }
}