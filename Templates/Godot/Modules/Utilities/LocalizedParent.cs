using DATA_ASSEMBLY.DistributableConfig;
using Godot;
using SecretPlan.Generated;
using SecretPlanGodot.Core;

namespace FriendShaped.Modules.Utilities;

[GlobalClass]
public partial class LocalizedParent : Node
{
    [Export]
    private LocalizationTableIds _localizationId;

    private LocalizedStringReference _stringReference;

    public override void _EnterTree()
    {
        CallDeferred(nameof(Setup));
        LocalizationServer.LocaleChanged += OnLocaleChanged;
    }

    public override void _ExitTree()
    {
        LocalizationServer.LocaleChanged -= OnLocaleChanged;
    }

    /// <summary>
    ///     Show a different string, e.g. when one popup serves two purposes.
    /// </summary>
    /// <param name="localizationId">The string to show</param>
    public void SetLocalizationId(LocalizationTableIds localizationId)
    {
        _localizationId = localizationId;
        if (IsInsideTree())
        {
            Setup();
        }
    }

    private void OnLocaleChanged()
    {
        Refresh();
    }

    private void Setup()
    {
        _stringReference = LocalizationServer.Instance.GetReferenceFromId((uint)_localizationId);
        Refresh();
    }

    private void Refresh()
    {
        SetParentText(LocalizationServer.Instance.TranslateWithCurrentLocale(_stringReference));
    }

    private void SetParentText(TranslatedString translated)
    {
        var parent = GetParent();
        if (parent is Button button)
        {
            button.Text = translated;
        }

        if (parent is Label label)
        {
            label.Text = translated;
        }

        if (parent is Label3D label3D)
        {
            label3D.Text = translated;
        }

        if (parent is LineEdit lineEdit)
        {
            lineEdit.PlaceholderText = translated;
        }

        if (parent is RichTextLabel richTextLabel)
        {
            richTextLabel.Text = translated;
        }
    }
}