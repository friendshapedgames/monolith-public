namespace FriendShapedMultiplayer.Platforms;

/// <summary>
///     A lobby as the platform knows it (a Steam lobby id, ...).
/// </summary>
public readonly record struct LobbyId(ulong Value)
{
    public override string ToString()
    {
        return $"Lobby({Value})";
    }
}

public enum LobbyVisibility
{
    /// <summary>
    ///     Only people invited can join.
    /// </summary>
    Private,

    /// <summary>
    ///     Friends can join from their friends list; invites work too.
    /// </summary>
    FriendsOnly,

    /// <summary>
    ///     Shows up in lobby searches.
    /// </summary>
    Public
}

public sealed record LobbySettings
{
    /// <summary>
    ///     Counts the host.
    /// </summary>
    public int MaxMembers { get; init; } = 8;

    public LobbyVisibility Visibility { get; init; } = LobbyVisibility.FriendsOnly;

    /// <summary>
    ///     Key/value pairs set when the lobby is created, visible to anyone who can see the lobby. Keys starting with
    ///     <c>fsm_</c> are reserved.
    /// </summary>
    public IReadOnlyDictionary<string, string> Data { get; init; } = new Dictionary<string, string>();
}

public enum LobbySource
{
    /// <summary>
    ///     Public lobbies for this game.
    /// </summary>
    Public,

    /// <summary>
    ///     Lobbies that friends are in right now, including friends-only ones.
    /// </summary>
    Friends
}

public sealed record LobbyQuery
{
    public LobbySource Source { get; init; } = LobbySource.Public;

    public int MaxResults { get; init; } = 50;

    /// <summary>
    ///     Only lobbies whose data has these exact values. Ignored for <see cref="LobbySource.Friends" />.
    /// </summary>
    public IReadOnlyDictionary<string, string> Filters { get; init; } = new Dictionary<string, string>();
}

/// <param name="Id">The lobby.</param>
/// <param name="Owner">Its owner, if known.</param>
/// <param name="Name">Something to show for it: for friend lobbies, the friend's name.</param>
/// <param name="MemberCount">How many are in it, or 0 if unknown.</param>
/// <param name="MaxMembers">Its limit, or 0 if unknown.</param>
public sealed record LobbyListing(LobbyId Id, PlatformUserId? Owner, string Name, int MemberCount, int MaxMembers);

/// <param name="Lobby">The lobby on success.</param>
/// <param name="Error">Why it failed, for showing to the player. Null on success.</param>
public sealed record LobbyResult(ILobby? Lobby, string? Error)
{
    public bool Succeeded => Lobby != null;

    public static LobbyResult Success(ILobby lobby)
    {
        return new LobbyResult(lobby, null);
    }

    public static LobbyResult Failure(string error)
    {
        return new LobbyResult(null, error);
    }
}

/// <summary>
///     The lobby we're in. Lobbies are just a meeting place: the session itself runs over a transport between the
///     host and each client.
/// </summary>
public interface ILobby
{
    LobbyId Id { get; }

    PlatformUserId Owner { get; }

    IReadOnlyList<PlatformUserId> Members { get; }

    int MaxMembers { get; }

    /// <returns>The value, or null if the key isn't set.</returns>
    string? GetData(string key);

    /// <summary>
    ///     Only the owner can set data.
    /// </summary>
    /// <returns>False if we aren't the owner (or the platform refused).</returns>
    /// <param name="key">Name of the value.</param>
    /// <param name="value">The value.</param>
    bool SetData(string key, string value);

    /// <summary>
    ///     Only the owner can do this. A lobby that isn't joinable refuses newcomers but keeps its current members.
    /// </summary>
    /// <returns>False if we aren't the owner (or the platform refused).</returns>
    bool SetJoinable(bool joinable);

    /// <summary>
    ///     Members, owner or data changed.
    /// </summary>
    event Action? Changed;
}

public interface ILobbyService
{
    /// <summary>
    ///     The lobby we're in, or null.
    /// </summary>
    ILobby? Current { get; }

    /// <summary>
    ///     Creates a lobby and enters it as its owner. Leaves any current lobby first.
    /// </summary>
    Task<LobbyResult> Create(LobbySettings settings);

    /// <summary>
    ///     Enters an existing lobby. Leaves any current lobby first.
    /// </summary>
    Task<LobbyResult> Join(LobbyId id);

    Task<IReadOnlyList<LobbyListing>> Search(LobbyQuery query);

    void Leave();

    /// <summary>
    ///     Opens the platform's UI for inviting friends to <see cref="Current" />. Does nothing outside a lobby.
    /// </summary>
    void ShowInviteDialog();

    /// <summary>
    ///     If the game was launched by accepting an invite (Steam passes <c>+connect_lobby</c>), returns that lobby once.
    /// </summary>
    bool TryTakeLaunchLobby(out LobbyId lobby);

    /// <summary>
    ///     The player accepted an invite or chose "Join game" on a friend while the game was running. The game decides
    ///     what to do, usually leaving its current session and joining.
    /// </summary>
    event Action<LobbyId>? JoinRequested;
}
