namespace SecretPlanCore.Configuration;

/// <summary>
///     A custom config editor (the scene named by a config type's <c>[CustomEditor]</c>) that the ConfigEditor hands the
///     config it should show.
/// </summary>
public interface ICanInitializeFromConfig
{
    /// <summary>
    ///     Set up the editor to show <paramref name="config" />.
    /// </summary>
    /// <param name="config">The config instance the editor's pane shows.</param>
    /// <returns>False if the editor can't show this config. The pane then logs an error and drops the editor.</returns>
    public bool Initialize(Config config);
}
