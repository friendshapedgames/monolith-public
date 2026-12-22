using ControlRoomLib.Core;
using Newtonsoft.Json;

namespace ControlRoomLib.Workshop;

/// <summary>
///     On-disk layout and persisted state of the workshop scanner. Everything lives under Local/WorkshopScan/ in the
///     repo (untracked).
/// </summary>
public static class WorkshopStorage
{
    /// <summary>
    ///     Named so that it's obvious you shouldn't browse it. The `.noindex` suffix makes Spotlight skip it, so macOS
    ///     never parses the downloaded files in the background.
    /// </summary>
    public const string ItemsFolderName = "items_DO_NOT_OPEN_IN_FINDER.noindex";

    /// <summary>
    ///     Where steamcmd is asked to put downloads. Items are moved out of here as soon as they finish downloading.
    /// </summary>
    public const string SteamCmdStagingFolderName = "steamcmd_staging.noindex";

    public const string PublisherKeyShortcut = "steam_publisher_web_api_key";

    public const string PckContentSuffix = "_content";

    private const string DownloadsFileName = "downloads.json";
    private const string ScansFileName = "scans.json";
    private const string ItemMetadataFileName = "item.json";
    private const string ContentFolderName = "content";

    public static string RootPath => Path.GetFullPath(Path.Join(Environment.CurrentDirectory, "Local", "WorkshopScan"));
    public static string ItemsPath => Path.Join(RootPath, ItemsFolderName);
    public static string ReportsPath => Path.Join(RootPath, "reports");
    public static string SteamCmdStagingPath => Path.Join(RootPath, SteamCmdStagingFolderName);

    public static string ItemPath(ulong publishedFileId)
    {
        return Path.Join(ItemsPath, publishedFileId.ToString());
    }

    public static string ItemContentPath(ulong publishedFileId)
    {
        return Path.Join(ItemPath(publishedFileId), ContentFolderName);
    }

    public static uint GetAppId(MissionVariables missionVariables)
    {
        MissionAssert.MissionVariableNotNull(missionVariables, nameof(MissionVariables.GameDirectory));
        var buildInfo = ControlRoomConstants.GetGameSteamBuildInfo(missionVariables.GameDirectory!, SteamAppType.FullGame);
        return (uint)buildInfo.AppId;
    }

    public static string GetPublisherKey()
    {
        return Platform.Shortcut(PublisherKeyShortcut,
            "Needs a Steamworks publisher Web API key (Steamworks partner site > Users & Permissions > Manage Groups).\n" +
            $"hint: {ControlRoomConstants.GenerateMissionCommand<BaseMissions.Shortcut>($"add {PublisherKeyShortcut} <key>")}");
    }

    public static Dictionary<ulong, DownloadRecord> LoadDownloads()
    {
        return Load<Dictionary<ulong, DownloadRecord>>(DownloadsFileName) ?? new Dictionary<ulong, DownloadRecord>();
    }

    public static void SaveDownloads(Dictionary<ulong, DownloadRecord> downloads)
    {
        Save(DownloadsFileName, downloads);
    }

    public static Dictionary<ulong, ScanRecord> LoadScans()
    {
        return Load<Dictionary<ulong, ScanRecord>>(ScansFileName) ?? new Dictionary<ulong, ScanRecord>();
    }

    public static void SaveScans(Dictionary<ulong, ScanRecord> scans)
    {
        Save(ScansFileName, scans);
    }

    public static WorkshopItemMetadata? LoadItemMetadata(ulong publishedFileId)
    {
        var path = Path.Join(ItemPath(publishedFileId), ItemMetadataFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        return JsonConvert.DeserializeObject<WorkshopItemMetadata>(File.ReadAllText(path));
    }

    public static void SaveItemMetadata(WorkshopItemMetadata metadata)
    {
        var directory = ItemPath(metadata.PublishedFileId);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Join(directory, ItemMetadataFileName),
            JsonConvert.SerializeObject(metadata, Formatting.Indented));
    }

    public static string ProfileLink(ulong steamId)
    {
        return steamId == 0 ? "" : $"https://steamcommunity.com/profiles/{steamId}";
    }

    public static string WorkshopLink(ulong publishedFileId)
    {
        return $"https://steamcommunity.com/sharedfiles/filedetails/?id={publishedFileId}";
    }

    private static T? Load<T>(string fileName) where T : class
    {
        var path = Path.Join(RootPath, fileName);
        if (!File.Exists(path))
        {
            return null;
        }

        return JsonConvert.DeserializeObject<T>(File.ReadAllText(path));
    }

    private static void Save<T>(string fileName, T value)
    {
        Directory.CreateDirectory(RootPath);
        var path = Path.Join(RootPath, fileName);
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(value, Formatting.Indented));
        File.Move(temporaryPath, path, true);
    }
}

public class DownloadRecord
{
    [JsonProperty("version")]
    public string Version { get; set; } = "";

    [JsonProperty("downloadedAtUtc")]
    public DateTime DownloadedAtUtc { get; set; }

    /// <summary>
    ///     Set by ban-workshop-item. A banned item is never downloaded again.
    /// </summary>
    [JsonProperty("banned")]
    public bool Banned { get; set; }

    /// <summary>
    ///     Where steamcmd said it put the item, so a ban can delete anything left behind there.
    /// </summary>
    [JsonProperty("steamCmdPath")]
    public string? SteamCmdPath { get; set; }
}

public class ScanRecord
{
    /// <summary>
    ///     Version that was fully scanned. Null while a scan of this item is in progress or never finished.
    /// </summary>
    [JsonProperty("version")]
    public string? Version { get; set; }

    [JsonProperty("scannedAtUtc")]
    public DateTime ScannedAtUtc { get; set; }

    [JsonProperty("worstVerdict")]
    public FileVerdict WorstVerdict { get; set; }

    /// <summary>
    ///     Version of the content that <see cref="ExtractedDirectories" /> were extracted from.
    /// </summary>
    [JsonProperty("extractionVersion")]
    public string? ExtractionVersion { get; set; }

    /// <summary>
    ///     PCK output folders the scanner created (relative to the item's content folder). Only these are ever deleted
    ///     on a rescan; any other `*.pck_content` folder came from the mod itself.
    /// </summary>
    [JsonProperty("extractedDirectories")]
    public List<string> ExtractedDirectories { get; set; } = new();
}

public class WorkshopItemMetadata
{
    [JsonProperty("publishedFileId")]
    public ulong PublishedFileId { get; set; }

    [JsonProperty("title")]
    public string Title { get; set; } = "";

    [JsonProperty("creatorSteamId")]
    public ulong CreatorSteamId { get; set; }

    [JsonProperty("version")]
    public string Version { get; set; } = "";

    [JsonProperty("timeUpdated")]
    public long TimeUpdated { get; set; }

    [JsonProperty("visibility")]
    public int Visibility { get; set; }
}
