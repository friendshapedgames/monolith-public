namespace SecretPlanCore.Configuration;

/// <summary>
///     An editor inside a ConfigEditor pane that wants to know when its config is saved. The pane tells every child
///     editor that implements this, including the game's own custom editors.
/// </summary>
public interface ICanNotifyOfCleaned
{
    /// <summary>
    ///     The config was dirtied and then cleaned
    /// </summary>
    public void OnNotifyOfClean();
}
