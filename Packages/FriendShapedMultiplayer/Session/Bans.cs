using System.Text.Json;

namespace FriendShapedMultiplayer.Session;

/// <param name="User">Who is banned.</param>
/// <param name="DisplayName">Their name when they were banned, for showing in a ban list.</param>
/// <param name="Reason">What the host typed, possibly empty.</param>
/// <param name="BannedAt">When the ban happened.</param>
public sealed record BanEntry(PlatformUserId User, string DisplayName, string Reason, DateTimeOffset BannedAt);

/// <summary>
///     Where the host keeps its bans. Bans are checked when someone tries to join.
/// </summary>
public interface IBanStore
{
    IReadOnlyList<BanEntry> Entries { get; }

    bool IsBanned(PlatformUserId user);

    /// <summary>
    ///     Adds or replaces the ban for <see cref="BanEntry.User" />.
    /// </summary>
    void Add(BanEntry entry);

    /// <returns>False if the user wasn't banned.</returns>
    bool Remove(PlatformUserId user);
}

/// <summary>
///     Bans that last until the game closes.
/// </summary>
public class InMemoryBanStore : IBanStore
{
    private readonly Dictionary<PlatformUserId, BanEntry> _entries = new();

    public IReadOnlyList<BanEntry> Entries => _entries.Values.OrderBy(e => e.BannedAt).ToList();

    public bool IsBanned(PlatformUserId user)
    {
        return _entries.ContainsKey(user);
    }

    public virtual void Add(BanEntry entry)
    {
        _entries[entry.User] = entry;
    }

    public virtual bool Remove(PlatformUserId user)
    {
        return _entries.Remove(user);
    }

    protected void Load(IEnumerable<BanEntry> entries)
    {
        _entries.Clear();
        foreach (var entry in entries)
        {
            _entries[entry.User] = entry;
        }
    }
}

/// <summary>
///     Bans saved to a JSON file after every change. In Godot, pass a globalized path
///     (<c>ProjectSettings.GlobalizePath("user://bans.json")</c>), since this doesn't understand <c>user://</c>.
/// </summary>
public sealed class JsonFileBanStore : InMemoryBanStore
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
    private readonly string _path;

    /// <summary>
    ///     Loads the file if it exists. A missing file is an empty ban list. A file that can't be read is set aside as
    ///     <c>.corrupt</c> rather than overwritten, and the list starts empty.
    /// </summary>
    public JsonFileBanStore(string path)
    {
        _path = path;
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            Load(JsonSerializer.Deserialize<List<BanEntry>>(File.ReadAllText(path), _jsonOptions) ?? []);
        }
        catch (JsonException)
        {
            File.Move(path, path + ".corrupt", true);
        }
    }

    public override void Add(BanEntry entry)
    {
        base.Add(entry);
        Save();
    }

    public override bool Remove(PlatformUserId user)
    {
        var removed = base.Remove(user);
        if (removed)
        {
            Save();
        }

        return removed;
    }

    private void Save()
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Write-then-rename, so a crash mid-save can't leave a half-written file
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Entries, _jsonOptions));
        File.Move(temp, _path, true);
    }
}
