using ControlRoomLib.Core;
using ControlRoomLib.Workshop;
using JetBrains.Annotations;

namespace ControlRoomLib.Missions;

/// <summary>
///     Deletes a workshop item from disk, then bans it on Steam. With --ban-user, also bans its uploader from
///     uploading workshop content for the game (undo with unbanworkshopuser).
///     Usage: banworkshopitem &lt;publishedfileid&gt; [--ban-user] --gameDirectory=BirdGame
/// </summary>
[UsedImplicitly]
public class BanWorkshopItem : Mission
{
    private const string BanUserFlag = "--ban-user";

    /// <summary>
    ///     Only visible to admins.
    /// </summary>
    private const string ItemBanReason = "Flagged by the workshop scanner";

    /// <summary>
    ///     Shown to the banned user.
    /// </summary>
    private const string UserBanReason = "Uploaded content that violates the workshop rules.";

    public BanWorkshopItem(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    public override async Task Run()
    {
        var publishedFileId = PositionalArgs.Get(0, "Published File Id").ParseAsULong();
        var banUser = MissionArgs.Any(arg => arg.Equals(BanUserFlag, StringComparison.OrdinalIgnoreCase));
        var appId = WorkshopStorage.GetAppId(MissionVariables);

        // Delete first, before anything that can fail, so a network or API error never leaves the files behind
        var downloads = WorkshopStorage.LoadDownloads();
        downloads.TryGetValue(publishedFileId, out var record);
        await DeleteLocalCopies(publishedFileId, appId, record);

        record ??= new DownloadRecord();
        record.Banned = true;
        downloads[publishedFileId] = record;
        WorkshopStorage.SaveDownloads(downloads);

        var api = new SteamPublisherApi(WorkshopStorage.GetPublisherKey(), appId);

        var creator = WorkshopStorage.LoadItemMetadata(publishedFileId)?.CreatorSteamId ?? 0;
        if (creator == 0)
        {
            var details = await api.GetDetails(publishedFileId);
            if (details != null)
            {
                creator = details.Creator;
                WorkshopStorage.SaveItemMetadata(details.ToMetadata());
            }
        }

        var itemResult = await api.SetItemBanned(publishedFileId, true, ItemBanReason);
        if (!itemResult.Success)
        {
            throw new MissionFailedException(
                $"Steam refused the item ban ({itemResult}). The local files are already deleted; run this again to retry the ban.");
        }

        await OutPipe.LogMessage($"Banned item {publishedFileId}");

        if (creator == 0)
        {
            await OutPipe.LogWarning("Couldn't find the uploader's SteamID, so no user ban or profile link");
            return;
        }

        await OutPipe.LogMessage($"Uploader: {WorkshopStorage.ProfileLink(creator)}");

        if (!banUser)
        {
            await OutPipe.LogMessage($"To also ban the uploader, run this again with {BanUserFlag}");
            return;
        }

        var userResult = await api.SetUserUgcBan(creator, SteamPublisherApi.PermanentBanExpiration, UserBanReason);
        var expiration = SteamPublisherApi.PermanentBanExpiration;
        if (!userResult.Success)
        {
            await OutPipe.LogWarning(
                $"Steam refused an expiry of {SteamPublisherApi.PermanentBanExpiration} ({userResult}), retrying with {SteamPublisherApi.FallbackBanExpiration} (2100-01-01)");
            userResult = await api.SetUserUgcBan(creator, SteamPublisherApi.FallbackBanExpiration, UserBanReason);
            expiration = SteamPublisherApi.FallbackBanExpiration;
        }

        if (!userResult.Success)
        {
            throw new MissionFailedException($"Steam refused the user ban ({userResult})");
        }

        await OutPipe.LogMessage(
            $"Banned user {creator} from uploading until {DateTimeOffset.FromUnixTimeSeconds(expiration):yyyy-MM-dd}. " +
            $"Undo with: {ControlRoomConstants.GenerateMissionCommand<UnbanWorkshopUser>(creator.ToString())}");
    }

    private static async Task DeleteLocalCopies(ulong publishedFileId, uint appId, DownloadRecord? record)
    {
        var contentPath = WorkshopStorage.ItemContentPath(publishedFileId);
        if (Directory.Exists(contentPath))
        {
            Directory.Delete(contentPath, true);
            await OutPipe.LogMessage($"Deleted {contentPath}");
        }

        // Only delete steamcmd's copy if the recorded path really is this item's workshop folder
        var steamCmdPath = record?.SteamCmdPath;
        var expectedSuffix = Path.Join("workshop", "content", appId.ToString(), publishedFileId.ToString());
        if (steamCmdPath != null &&
            Path.GetFullPath(steamCmdPath).TrimEnd(Path.DirectorySeparatorChar)
                .EndsWith(Path.DirectorySeparatorChar + expectedSuffix, StringComparison.Ordinal) &&
            Directory.Exists(steamCmdPath))
        {
            Directory.Delete(steamCmdPath, true);
            await OutPipe.LogMessage($"Deleted {steamCmdPath}");
        }
    }
}
