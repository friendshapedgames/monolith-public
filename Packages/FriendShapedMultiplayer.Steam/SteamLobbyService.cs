using FriendShapedMultiplayer.Platforms;
using Steamworks;

namespace FriendShapedMultiplayer.Steam;

/// <summary>
///     <see cref="ILobbyService" /> over SteamMatchmaking. Every lobby it creates is tagged with the game key, and public
///     searches only return lobbies with that tag; with the shared test app id (480, Spacewar), the tag is what keeps
///     other developers' lobbies out.
/// </summary>
internal sealed class SteamLobbyService : ILobbyService, IDisposable
{
    public const string GameKeyDataKey = "fsm_game";

    // Held in fields, or they get garbage collected and stop firing
    private readonly Callback<LobbyChatUpdate_t> _chatUpdateCallback;
    private readonly CallResult<LobbyCreated_t> _createResult = new();
    private readonly Callback<LobbyDataUpdate_t> _dataUpdateCallback;
    private readonly string _gameKey;
    private readonly CallResult<LobbyEnter_t> _joinResult = new();
    private readonly Callback<GameLobbyJoinRequested_t> _lobbyJoinRequestedCallback;
    private readonly Callback<GameRichPresenceJoinRequested_t> _presenceJoinRequestedCallback;
    private readonly CallResult<LobbyMatchList_t> _searchResult = new();

    private SteamLobby? _current;
    private LobbyId? _launchLobby;

    // Steam's CallResult holds one call at a time; a newer request abandons the older one's task
    private TaskCompletionSource<LobbyResult>? _pendingCreate;
    private TaskCompletionSource<LobbyResult>? _pendingJoin;
    private TaskCompletionSource<IReadOnlyList<LobbyListing>>? _pendingSearch;

    public SteamLobbyService(string gameKey, LobbyId? launchLobby)
    {
        _gameKey = gameKey;
        _launchLobby = launchLobby;
        _chatUpdateCallback = Callback<LobbyChatUpdate_t>.Create(OnChatUpdate);
        _dataUpdateCallback = Callback<LobbyDataUpdate_t>.Create(OnDataUpdate);
        _lobbyJoinRequestedCallback = Callback<GameLobbyJoinRequested_t>.Create(OnLobbyJoinRequested);
        _presenceJoinRequestedCallback =
            Callback<GameRichPresenceJoinRequested_t>.Create(OnPresenceJoinRequested);
    }

    public ILobby? Current => _current;

    public event Action<LobbyId>? JoinRequested;

    public Task<LobbyResult> Create(LobbySettings settings)
    {
        Leave();
        Supersede(ref _pendingCreate);
        var completion = _pendingCreate = new TaskCompletionSource<LobbyResult>();

        var type = settings.Visibility switch
        {
            LobbyVisibility.Private => ELobbyType.k_ELobbyTypePrivate,
            LobbyVisibility.Public => ELobbyType.k_ELobbyTypePublic,
            _ => ELobbyType.k_ELobbyTypeFriendsOnly
        };

        _createResult.Set(SteamMatchmaking.CreateLobby(type, Math.Clamp(settings.MaxMembers, 1, 250)),
            (created, ioFailure) =>
            {
                if (_pendingCreate != completion)
                {
                    return;
                }

                _pendingCreate = null;
                if (ioFailure || created.m_eResult != EResult.k_EResultOK)
                {
                    completion.SetResult(LobbyResult.Failure(ioFailure
                        ? "Couldn't reach Steam"
                        : $"Steam couldn't create a lobby ({created.m_eResult})"));
                    return;
                }

                var id = new CSteamID(created.m_ulSteamIDLobby);
                SteamMatchmaking.SetLobbyData(id, GameKeyDataKey, _gameKey);
                foreach (var (key, value) in settings.Data)
                {
                    SteamMatchmaking.SetLobbyData(id, key, value);
                }

                _current = new SteamLobby(id);
                completion.SetResult(LobbyResult.Success(_current));
            });
        return completion.Task;
    }

    public Task<LobbyResult> Join(LobbyId id)
    {
        Leave();
        Supersede(ref _pendingJoin);
        var completion = _pendingJoin = new TaskCompletionSource<LobbyResult>();

        _joinResult.Set(SteamMatchmaking.JoinLobby(new CSteamID(id.Value)), (entered, ioFailure) =>
        {
            if (_pendingJoin != completion)
            {
                // Entered after giving up on it; don't stay
                if (!ioFailure && entered.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                {
                    SteamMatchmaking.LeaveLobby(new CSteamID(entered.m_ulSteamIDLobby));
                }

                return;
            }

            _pendingJoin = null;
            if (ioFailure)
            {
                completion.SetResult(LobbyResult.Failure("Couldn't reach Steam"));
                return;
            }

            var response = (EChatRoomEnterResponse)entered.m_EChatRoomEnterResponse;
            if (response != EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                completion.SetResult(LobbyResult.Failure(Describe(response)));
                return;
            }

            _current = new SteamLobby(new CSteamID(entered.m_ulSteamIDLobby));
            completion.SetResult(LobbyResult.Success(_current));
        });
        return completion.Task;
    }

    public Task<IReadOnlyList<LobbyListing>> Search(LobbyQuery query)
    {
        if (query.Source == LobbySource.Friends)
        {
            return Task.FromResult(FindFriendLobbies(query.MaxResults));
        }

        Supersede(ref _pendingSearch);
        var completion = _pendingSearch = new TaskCompletionSource<IReadOnlyList<LobbyListing>>();

        SteamMatchmaking.AddRequestLobbyListStringFilter(GameKeyDataKey, _gameKey,
            ELobbyComparison.k_ELobbyComparisonEqual);
        foreach (var (key, value) in query.Filters)
        {
            SteamMatchmaking.AddRequestLobbyListStringFilter(key, value, ELobbyComparison.k_ELobbyComparisonEqual);
        }

        SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
        SteamMatchmaking.AddRequestLobbyListResultCountFilter(query.MaxResults);

        _searchResult.Set(SteamMatchmaking.RequestLobbyList(), (matches, ioFailure) =>
        {
            if (_pendingSearch != completion)
            {
                return;
            }

            _pendingSearch = null;
            var listings = new List<LobbyListing>();
            for (var i = 0; !ioFailure && i < matches.m_nLobbiesMatching; i++)
            {
                var id = SteamMatchmaking.GetLobbyByIndex(i);
                var owner = SteamMatchmaking.GetLobbyOwner(id);
                var name = SteamMatchmaking.GetLobbyData(id, "name");
                listings.Add(new LobbyListing(new LobbyId(id.m_SteamID),
                    owner.IsValid() ? new PlatformUserId(Platform.Steam, owner.m_SteamID) : null,
                    name.Length > 0 ? name : $"Lobby {id.m_SteamID}",
                    SteamMatchmaking.GetNumLobbyMembers(id),
                    SteamMatchmaking.GetLobbyMemberLimit(id)));
            }

            completion.SetResult(listings);
        });
        return completion.Task;
    }

    public void Leave()
    {
        if (_current == null)
        {
            return;
        }

        SteamMatchmaking.LeaveLobby(_current.SteamId);
        _current = null;
    }

    public void ShowInviteDialog()
    {
        if (_current != null)
        {
            SteamFriends.ActivateGameOverlayInviteDialog(_current.SteamId);
        }
    }

    public bool TryTakeLaunchLobby(out LobbyId lobby)
    {
        lobby = _launchLobby ?? default;
        _launchLobby = null;
        return lobby != default;
    }

    public void Dispose()
    {
        Leave();
        Supersede(ref _pendingCreate);
        Supersede(ref _pendingJoin);
        _pendingSearch?.TrySetResult(Array.Empty<LobbyListing>());
        _createResult.Dispose();
        _joinResult.Dispose();
        _searchResult.Dispose();
        _chatUpdateCallback.Dispose();
        _dataUpdateCallback.Dispose();
        _lobbyJoinRequestedCallback.Dispose();
        _presenceJoinRequestedCallback.Dispose();
    }

    private static void Supersede(ref TaskCompletionSource<LobbyResult>? pending)
    {
        pending?.TrySetResult(LobbyResult.Failure("Cancelled"));
        pending = null;
    }

    private static void Supersede(ref TaskCompletionSource<IReadOnlyList<LobbyListing>>? pending)
    {
        pending?.TrySetResult(Array.Empty<LobbyListing>());
        pending = null;
    }

    /// <summary>
    ///     Friends playing this game who are in a lobby. Friends-only lobbies never show up in searches, so this is how
    ///     they're found. Member counts aren't known until Steam sends the lobby's data.
    /// </summary>
    private static IReadOnlyList<LobbyListing> FindFriendLobbies(int maxResults)
    {
        var listings = new Dictionary<ulong, LobbyListing>();
        var appId = SteamUtils.GetAppID();
        var count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
        for (var i = 0; i < count && listings.Count < maxResults; i++)
        {
            var friend = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
            if (!SteamFriends.GetFriendGamePlayed(friend, out var game) || game.m_gameID.AppID() != appId ||
                !game.m_steamIDLobby.IsValid() || listings.ContainsKey(game.m_steamIDLobby.m_SteamID))
            {
                continue;
            }

            listings[game.m_steamIDLobby.m_SteamID] = new LobbyListing(new LobbyId(game.m_steamIDLobby.m_SteamID),
                null, SteamFriends.GetFriendPersonaName(friend), 0, 0);
        }

        return listings.Values.ToList();
    }

    private static string Describe(EChatRoomEnterResponse response)
    {
        return response switch
        {
            EChatRoomEnterResponse.k_EChatRoomEnterResponseDoesntExist => "That lobby no longer exists",
            EChatRoomEnterResponse.k_EChatRoomEnterResponseNotAllowed => "You need an invite to join that lobby",
            EChatRoomEnterResponse.k_EChatRoomEnterResponseFull => "That lobby is full",
            EChatRoomEnterResponse.k_EChatRoomEnterResponseBanned => "You're banned from that lobby",
            EChatRoomEnterResponse.k_EChatRoomEnterResponseLimited =>
                "Limited Steam accounts can't join lobbies",
            _ => $"Steam couldn't join the lobby ({response})"
        };
    }

    private void OnChatUpdate(LobbyChatUpdate_t update)
    {
        if (_current?.SteamId.m_SteamID == update.m_ulSteamIDLobby)
        {
            _current.RaiseChanged();
        }
    }

    private void OnDataUpdate(LobbyDataUpdate_t update)
    {
        if (_current?.SteamId.m_SteamID == update.m_ulSteamIDLobby)
        {
            _current.RaiseChanged();
        }
    }

    /// <summary>
    ///     A running game accepted an invite or chose "Join game" on a friend. When the game isn't running, Steam
    ///     launches it with +connect_lobby instead (see <see cref="TryTakeLaunchLobby" />).
    /// </summary>
    private void OnLobbyJoinRequested(GameLobbyJoinRequested_t request)
    {
        JoinRequested?.Invoke(new LobbyId(request.m_steamIDLobby.m_SteamID));
    }

    /// <summary>
    ///     "Join game" on a friend whose game advertises no lobby connect string: follow them into their lobby, if any.
    /// </summary>
    private void OnPresenceJoinRequested(GameRichPresenceJoinRequested_t request)
    {
        if (SteamFriends.GetFriendGamePlayed(request.m_steamIDFriend, out var game) &&
            game.m_gameID.AppID() == SteamUtils.GetAppID() && game.m_steamIDLobby.IsValid())
        {
            JoinRequested?.Invoke(new LobbyId(game.m_steamIDLobby.m_SteamID));
        }
    }
}

internal sealed class SteamLobby : ILobby
{
    public SteamLobby(CSteamID steamId)
    {
        SteamId = steamId;
    }

    public CSteamID SteamId { get; }

    public LobbyId Id => new(SteamId.m_SteamID);

    public PlatformUserId Owner => new(Platform.Steam, SteamMatchmaking.GetLobbyOwner(SteamId).m_SteamID);

    public IReadOnlyList<PlatformUserId> Members
    {
        get
        {
            var count = SteamMatchmaking.GetNumLobbyMembers(SteamId);
            var members = new List<PlatformUserId>(count);
            for (var i = 0; i < count; i++)
            {
                members.Add(new PlatformUserId(Platform.Steam,
                    SteamMatchmaking.GetLobbyMemberByIndex(SteamId, i).m_SteamID));
            }

            return members;
        }
    }

    public int MaxMembers => SteamMatchmaking.GetLobbyMemberLimit(SteamId);

    public string? GetData(string key)
    {
        // Steam returns "" for missing keys
        var value = SteamMatchmaking.GetLobbyData(SteamId, key);
        return value.Length > 0 ? value : null;
    }

    public bool SetData(string key, string value)
    {
        return SteamMatchmaking.SetLobbyData(SteamId, key, value);
    }

    public bool SetJoinable(bool joinable)
    {
        return SteamMatchmaking.SetLobbyJoinable(SteamId, joinable);
    }

    public event Action? Changed;

    public void RaiseChanged()
    {
        Changed?.Invoke();
    }
}
