namespace ControlRoomLib.Core;

public enum MergeMainBehavior
{
    /// <summary>
    ///     Safe default
    /// </summary>
    AskBeforeMergingMain,

    /// <summary>
    ///     Playtests want this because they want the latest and greatest stuff
    /// </summary>
    AlwaysMergeMain,

    /// <summary>
    ///     Typically demos don't want main once the fullgame is under development
    /// </summary>
    NeverMergeMain
}

public readonly record struct SteamBuildInfo(
    long AppId,
    string AppExeName,
    string BranchToForkFrom,
    MergeMainBehavior MergeMainBehavior,
    SteamDepotInfo[] MainGameDepots,
    SteamContentDlcInfo[] ContentDlcs)
{
    public IEnumerable<SteamUploadSku> MainGameUploadSkus()
    {
        var appid = AppId;
        return MainGameDepots.Select(depot => new SteamUploadSku(appid, depot.DepotId, depot.OperatingSystem));
    }
}

/// <summary>
///     Represents a "Content" DLC that just has some files in it that we include, no build process just upload raw files.
/// </summary>
/// <param name="ContentPath">Directory to upload</param>
/// <param name="InstallPath">
///     Path that the files should end up in the installation directory, null means put it at the
///     root.
/// </param>
/// <param name="Depot">Depot to upload the content to</param>
public readonly record struct SteamContentDlcInfo(string ContentPath, string? InstallPath, SteamDepotInfo Depot);

public readonly record struct SteamDepotInfo(long DepotId, BuildTarget OperatingSystem);

/// <summary>
///     Content upload specification for a depot upload.
/// </summary>
/// <param name="DepotId">ID of the Depot</param>
/// <param name="ContentPath">Directory to upload</param>
/// <param name="InstallPath">
///     Path that the files should end up in the installation directory, null means root.
/// </param>
public readonly record struct SteamDepotUpload(
    long DepotId,
    DirectoryInfo ContentPath,
    string? InstallPath);

public readonly record struct SteamUploadSku(long AppId, long DepotId, BuildTarget OperatingSystem)
{
    public override string ToString()
    {
        return $"Depot: {DepotId} for {OperatingSystem}";
    }
}