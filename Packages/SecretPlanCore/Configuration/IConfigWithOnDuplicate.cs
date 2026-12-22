namespace SecretPlanCore.Configuration;

/// <summary>
///     A config that needs to fix up its copy when it's duplicated, e.g. to clear an id that must stay unique.
/// </summary>
public interface IConfigWithOnDuplicate
{
    /// <summary>
    ///     Called on the copy right after <see cref="ConfigServer.Duplicate{T}" /> makes it, once it has its new name and
    ///     instance id.
    /// </summary>
    public void OnDuplicate();
}
