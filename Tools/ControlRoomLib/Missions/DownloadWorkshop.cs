using ControlRoomLib.Core;
using ControlRoomLib.Programs;
using ControlRoomLib.Workshop;
using JetBrains.Annotations;

namespace ControlRoomLib.Missions;

/// <summary>
///     Lists every workshop item for the game and downloads the ones that are new or changed since the last run into
///     Local/WorkshopScan. This is the only workshop step that needs the network and Steam credentials; run
///     scan-workshop afterwards to check what was downloaded.
///     Usage: downloadworkshop --gameDirectory=BirdGame
/// </summary>
[UsedImplicitly]
public class DownloadWorkshop : Mission
{
    private const int ItemsPerSteamCmdSession = 20;

    public DownloadWorkshop(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    public override async Task Run()
    {
        var appId = WorkshopStorage.GetAppId(MissionVariables);
        var api = new SteamPublisherApi(WorkshopStorage.GetPublisherKey(), appId);
        var steamCmd = new ProgramSteamCmd();

        await OutPipe.LogMessage($"Querying workshop items for app {appId}...");
        var items = await api.QueryAllItems();
        var visibilityCounts = items.GroupBy(item => item.Visibility)
            .Select(group => $"{VisibilityName(group.Key)}: {group.Count()}");
        await OutPipe.LogMessage($"Steam lists {items.Count} items ({string.Join(", ", visibilityCounts)})");

        // Never save blank metadata again: without a creator or version the report and change detection break
        var incomplete = items.Where(item => item.MissingDetails() != null).ToList();
        if (incomplete.Count > 0)
        {
            throw new MissionFailedException(
                $"Steam returned {incomplete.Count} items without required details, nothing was saved:\n" +
                string.Join("\n", incomplete.Take(10).Select(item => $"- {item.PublishedFileId}: no {item.MissingDetails()}")));
        }

        var untitled = items.Count(item => string.IsNullOrWhiteSpace(item.Title));
        if (untitled > 0)
        {
            await OutPipe.LogWarning($"{untitled} items have no title");
        }

        var downloads = WorkshopStorage.LoadDownloads();

        // Refresh metadata for everything already on disk, so the report never shows stale or blank details
        foreach (var item in items.Where(item => downloads.ContainsKey(item.PublishedFileId)))
        {
            WorkshopStorage.SaveItemMetadata(item.ToMetadata());
        }
        var toDownload = new List<PublishedFileDetails>();
        var skippedBanned = 0;
        foreach (var item in items)
        {
            downloads.TryGetValue(item.PublishedFileId, out var record);
            if (record?.Banned == true || item.Banned)
            {
                skippedBanned++;
                continue;
            }

            // Records saved before the GetDetails fix all have version "updated:0", which never matches, so those
            // items are downloaded once more to be sure the files on disk match the version recorded
            if (record == null || record.Version != item.Version())
            {
                toDownload.Add(item);
            }
        }

        await OutPipe.LogMessage(
            $"{toDownload.Count} new or changed, {items.Count - toDownload.Count - skippedBanned} unchanged, {skippedBanned} banned (skipped)");

        Directory.CreateDirectory(WorkshopStorage.SteamCmdStagingPath);
        var downloaded = 0;
        var failed = new List<PublishedFileDetails>();

        foreach (var batch in toDownload.Chunk(ItemsPerSteamCmdSession))
        {
            var results = await steamCmd.DownloadWorkshopItems(appId, batch.Select(item => item.PublishedFileId),
                WorkshopStorage.SteamCmdStagingPath);

            foreach (var item in batch)
            {
                if (!results.TryGetValue(item.PublishedFileId, out var steamCmdPath) || !Directory.Exists(steamCmdPath))
                {
                    failed.Add(item);
                    continue;
                }

                var destination = WorkshopStorage.ItemContentPath(item.PublishedFileId);
                if (Directory.Exists(destination))
                {
                    Directory.Delete(destination, true);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                MoveDirectory(steamCmdPath, destination);
                WorkshopStorage.SaveItemMetadata(item.ToMetadata());

                downloads[item.PublishedFileId] = new DownloadRecord
                {
                    Version = item.Version(),
                    DownloadedAtUtc = DateTime.UtcNow,
                    SteamCmdPath = steamCmdPath
                };
                downloaded++;
            }

            // Save after every batch so an interrupted run doesn't redo finished downloads
            WorkshopStorage.SaveDownloads(downloads);
        }

        await OutPipe.LogMessage($"Downloaded {downloaded} items to {WorkshopStorage.ItemsPath}");
        if (failed.Count > 0)
        {
            await OutPipe.LogWarning(
                $"{failed.Count} items failed to download (the next run retries them):\n" +
                string.Join("\n", failed.Select(item => $"- {item.PublishedFileId} {item.Title}")));
        }

        await OutPipe.LogMessage($"Next: {ControlRoomConstants.GenerateMissionCommand<ScanWorkshop>()}");
    }

    /// <summary>
    ///     Moves a folder, falling back to copy-then-delete when steamcmd put it on another volume.
    /// </summary>
    /// <param name="source">Folder to move.</param>
    /// <param name="destination">Where it should end up. Must not exist.</param>
    private static void MoveDirectory(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
        }
        catch (IOException)
        {
            CopyDirectory(source, destination);
            Directory.Delete(source, true);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Join(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Join(destination, Path.GetFileName(directory)));
        }
    }

    private static string VisibilityName(int visibility)
    {
        return visibility switch
        {
            0 => "public",
            1 => "friends-only",
            2 => "private",
            3 => "unlisted",
            _ => $"visibility {visibility}"
        };
    }
}
