using System.Text;
using ControlRoomLib.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ControlRoomLib.Workshop;

/// <summary>
///     The few Steamworks publisher Web API calls the workshop scanner needs. Needs a publisher key, so only ever run
///     this on a trusted machine. The key is never written to logs.
/// </summary>
public class SteamPublisherApi
{
    private const string Host = "https://partner.steam-api.com";

    /// <summary>
    ///     Largest value of the uint32 `expiration_time` (2106-02-07). Steam has no "forever" value.
    /// </summary>
    public const uint PermanentBanExpiration = uint.MaxValue;

    /// <summary>
    ///     2100-01-01, used if Steam rejects <see cref="PermanentBanExpiration" />.
    /// </summary>
    public const uint FallbackBanExpiration = 4102444800;

    private static readonly HttpClient Client = new();

    private readonly uint _appId;
    private readonly string _key;

    public SteamPublisherApi(string key, uint appId)
    {
        _key = key;
        _appId = appId;
    }

    private const int DetailsPerRequest = 100;

    /// <summary>
    ///     Lists every item with QueryFiles, then fetches each item's details with GetDetails (QueryFiles only returns
    ///     bare ids). Items GetDetails can't describe (e.g. deleted since they were listed) are left out.
    /// </summary>
    public async Task<List<PublishedFileDetails>> QueryAllItems()
    {
        var ids = await QueryAllItemIds();
        var results = new List<PublishedFileDetails>();
        foreach (var chunk in ids.Chunk(DetailsPerRequest))
        {
            results.AddRange(await GetDetails(chunk));
        }

        return results;
    }

    /// <summary>
    ///     Pages through IPublishedFileService/QueryFiles until it runs out of results.
    /// </summary>
    private async Task<List<ulong>> QueryAllItemIds()
    {
        var results = new List<ulong>();
        var seen = new HashSet<ulong>();
        var cursor = "*";

        while (true)
        {
            var url = $"{Host}/IPublishedFileService/QueryFiles/v1/" +
                      $"?key={Uri.EscapeDataString(_key)}" +
                      $"&appid={_appId}" +
                      $"&creator_appid={_appId}" +
                      // k_PublishedFileQueryType_RankedByPublicationDate
                      "&query_type=1" +
                      "&numperpage=100" +
                      "&cache_max_age_seconds=0" +
                      $"&cursor={Uri.EscapeDataString(cursor)}";

            var response = (await GetJson(url, "QueryFiles"))["response"];
            var page = response?["publishedfiledetails"] as JArray;
            if (page == null || page.Count == 0)
            {
                break;
            }

            var newOnThisPage = 0;
            foreach (var entry in page)
            {
                var id = entry["publishedfileid"]?.Value<ulong>() ?? 0;
                if (id != 0 && seen.Add(id))
                {
                    results.Add(id);
                    newOnThisPage++;
                }
            }

            var nextCursor = response?["next_cursor"]?.Value<string>();
            if (string.IsNullOrEmpty(nextCursor) || nextCursor == cursor || newOnThisPage == 0)
            {
                break;
            }

            cursor = nextCursor;
        }

        return results;
    }

    public async Task<PublishedFileDetails?> GetDetails(ulong publishedFileId)
    {
        return (await GetDetails([publishedFileId])).FirstOrDefault();
    }

    /// <summary>
    ///     IPublishedFileService/GetDetails for up to <see cref="DetailsPerRequest" /> items. Only returns entries
    ///     Steam reports as found (result 1).
    /// </summary>
    private async Task<List<PublishedFileDetails>> GetDetails(IReadOnlyList<ulong> publishedFileIds)
    {
        var url = new StringBuilder($"{Host}/IPublishedFileService/GetDetails/v1/");
        url.Append($"?key={Uri.EscapeDataString(_key)}");
        url.Append($"&appid={_appId}");
        for (var i = 0; i < publishedFileIds.Count; i++)
        {
            url.Append($"&publishedfileids%5B{i}%5D={publishedFileIds[i]}");
        }

        var response = (await GetJson(url.ToString(), "GetDetails"))["response"];
        var page = response?["publishedfiledetails"] as JArray ?? [];
        return page.Select(entry => entry.ToObject<PublishedFileDetails>())
            .OfType<PublishedFileDetails>()
            .Where(details => details.Result == 1 && publishedFileIds.Contains(details.PublishedFileId))
            .ToList();
    }

    /// <summary>
    ///     IPublishedFileService/UpdateBanStatus. The reason is only visible to admins.
    /// </summary>
    public async Task<ApiResult> SetItemBanned(ulong publishedFileId, bool banned, string reason)
    {
        return await Post("UpdateBanStatus", new Dictionary<string, string>
        {
            { "publishedfileid", publishedFileId.ToString() },
            { "appid", _appId.ToString() },
            { "banned", banned ? "true" : "false" },
            { "reason", reason }
        });
    }

    /// <summary>
    ///     IPublishedFileService/UpdateAppUGCBan. An expiration of 0 lifts the ban. The reason is shown to the user.
    /// </summary>
    public async Task<ApiResult> SetUserUgcBan(ulong steamId, uint expirationTime, string? reason)
    {
        var parameters = new Dictionary<string, string>
        {
            { "steamid", steamId.ToString() },
            { "appid", _appId.ToString() },
            { "expiration_time", expirationTime.ToString() }
        };

        if (!string.IsNullOrEmpty(reason))
        {
            parameters["reason"] = reason;
        }

        return await Post("UpdateAppUGCBan", parameters);
    }

    private async Task<ApiResult> Post(string method, Dictionary<string, string> parameters)
    {
        var form = new Dictionary<string, string>(parameters) { { "key", _key } };
        using var content = new FormUrlEncodedContent(form);
        using var response = await Client.PostAsync($"{Host}/IPublishedFileService/{method}/v1/", content);
        var body = await response.Content.ReadAsStringAsync();
        return new ApiResult(response.IsSuccessStatusCode, (int)response.StatusCode, body);
    }

    private static async Task<JObject> GetJson(string url, string methodName)
    {
        using var response = await Client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            // Deliberately doesn't include the url: it contains the key
            throw new MissionFailedException(
                $"{methodName} failed with HTTP {(int)response.StatusCode}. " +
                $"Check the {WorkshopStorage.PublisherKeyShortcut} shortcut is a publisher key for this app.\n{body}");
        }

        try
        {
            return JObject.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new MissionFailedException($"{methodName} returned something that isn't JSON", exception);
        }
    }
}

public readonly record struct ApiResult(bool Success, int StatusCode, string Body)
{
    public override string ToString()
    {
        return $"HTTP {StatusCode}: {Body}";
    }
}

/// <summary>
///     The fields of a QueryFiles/GetDetails result that the scanner uses.
/// </summary>
public class PublishedFileDetails
{
    [JsonProperty("publishedfileid")]
    public ulong PublishedFileId { get; set; }

    /// <summary>
    ///     Steam EResult for this entry; 1 means the item was found.
    /// </summary>
    [JsonProperty("result")]
    public int Result { get; set; }

    [JsonProperty("creator")]
    public ulong Creator { get; set; }

    [JsonProperty("title")]
    public string? Title { get; set; }

    /// <summary>
    ///     Content manifest id; changes whenever new content is uploaded.
    /// </summary>
    [JsonProperty("hcontent_file")]
    public string? ContentManifestId { get; set; }

    [JsonProperty("time_updated")]
    public long TimeUpdated { get; set; }

    [JsonProperty("visibility")]
    public int Visibility { get; set; }

    [JsonProperty("banned")]
    public bool Banned { get; set; }

    /// <summary>
    ///     The version key: the content manifest id if Steam returns one, otherwise the last update time.
    /// </summary>
    public string Version()
    {
        if (!string.IsNullOrEmpty(ContentManifestId) && ContentManifestId != "0")
        {
            return ContentManifestId;
        }

        return $"updated:{TimeUpdated}";
    }

    /// <summary>
    ///     What's missing for this entry to be usable (no creator, or no way to tell versions apart), or null if it's
    ///     complete. A missing title isn't a problem: titles are only used in the report.
    /// </summary>
    public string? MissingDetails()
    {
        var missing = new List<string>();
        if (Creator == 0)
        {
            missing.Add("creator");
        }

        if ((string.IsNullOrEmpty(ContentManifestId) || ContentManifestId == "0") && TimeUpdated == 0)
        {
            missing.Add("hcontent_file and time_updated");
        }

        return missing.Count == 0 ? null : string.Join(", ", missing);
    }

    public WorkshopItemMetadata ToMetadata()
    {
        return new WorkshopItemMetadata
        {
            PublishedFileId = PublishedFileId,
            Title = Title ?? "",
            CreatorSteamId = Creator,
            Version = Version(),
            TimeUpdated = TimeUpdated,
            Visibility = Visibility
        };
    }
}
