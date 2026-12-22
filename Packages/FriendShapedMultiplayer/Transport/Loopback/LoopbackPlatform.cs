using FriendShapedMultiplayer.Platforms;

namespace FriendShapedMultiplayer.Transport.Loopback;

/// <summary>
///     The lobbies and users shared by every <see cref="LoopbackPlatform" /> in a process. Everyone counts as everyone
///     else's friend.
/// </summary>
public sealed class LoopbackLobbyDirectory
{
    private ulong _nextLobbyId = 1;

    internal Dictionary<ulong, LobbyState> Lobbies { get; } = new();
    internal Dictionary<PlatformUserId, LoopbackPlatform> Platforms { get; } = new();

    internal ulong NextLobbyId()
    {
        return _nextLobbyId++;
    }

    /// <summary>
    ///     Tells every member's lobby view that something changed (on their next poll).
    /// </summary>
    internal void NotifyMembers(LobbyState lobby)
    {
        foreach (var member in lobby.Members)
        {
            if (Platforms.TryGetValue(member, out var platform))
            {
                platform.LobbyService.QueueChanged(lobby.Id);
            }
        }
    }

    internal sealed class LobbyState
    {
        public required ulong Id { get; init; }
        public required PlatformUserId Owner { get; set; }
        public required int MaxMembers { get; init; }
        public required LobbyVisibility Visibility { get; init; }
        public bool IsJoinable { get; set; } = true;
        public List<PlatformUserId> Members { get; } = new();
        public Dictionary<string, string> Data { get; } = new();
    }
}

/// <summary>
///     An in-process <see cref="IPlatform" /> for tests and for running several players in one process: lobbies live in
///     a shared <see cref="LoopbackLobbyDirectory" />, and transports are <see cref="LoopbackTransport" />s that vouch
///     for their user the way Steam does. Lobby calls finish on a later <see cref="Poll" />, like a real platform.
/// </summary>
public sealed class LoopbackPlatform : IPlatform
{
    private readonly LoopbackLobbyDirectory _directory;
    private readonly LoopbackNetwork _network;

    /// <param name="network">Carries the session traffic.</param>
    /// <param name="directory">Shared lobbies and users.</param>
    /// <param name="identity">This player.</param>
    public LoopbackPlatform(LoopbackNetwork network, LoopbackLobbyDirectory directory, LocalIdentity identity)
    {
        _network = network;
        _directory = directory;
        LocalUser = identity;
        LobbyService = new LoopbackLobbyService(directory, identity.User);
        directory.Platforms[identity.User] = this;
    }

    internal LoopbackLobbyService LobbyService { get; }

    public Platform Kind => LocalUser.User.Platform;

    public LocalIdentity LocalUser { get; }

    public ILobbyService Lobbies => LobbyService;

    public string GetDisplayName(PlatformUserId user)
    {
        return _directory.Platforms.TryGetValue(user, out var platform)
            ? platform.LocalUser.DisplayName
            : user.ToString();
    }

    public AvatarImage? GetAvatar(PlatformUserId user, AvatarSize size)
    {
        return null;
    }

    public ITransport CreateTransport()
    {
        return new LoopbackTransport(_network, HostName(LocalUser.User), LocalUser.User);
    }

    public ConnectTarget GetConnectTarget(PlatformUserId host)
    {
        return new LoopbackTarget(HostName(host));
    }

    public void Poll()
    {
        LobbyService.Poll();
    }

    // Names and avatars never change here
    public event UserInfoChangedHandler? UserInfoChanged
    {
        add { }
        remove { }
    }

    public void Dispose()
    {
        LobbyService.Leave();
        _directory.Platforms.Remove(LocalUser.User);
    }

    private static string HostName(PlatformUserId user)
    {
        return $"user:{user}";
    }
}

internal sealed class LoopbackLobbyService : ILobbyService
{
    private readonly LoopbackLobbyDirectory _directory;
    private readonly Queue<Action> _pending = new();
    private readonly PlatformUserId _user;
    private LoopbackLobby? _current;

    public LoopbackLobbyService(LoopbackLobbyDirectory directory, PlatformUserId user)
    {
        _directory = directory;
        _user = user;
    }

    /// <summary>
    ///     Tests set this to pretend the game was launched from an invite.
    /// </summary>
    public LobbyId? LaunchLobby { get; set; }

    public ILobby? Current => _current;

    public event Action<LobbyId>? JoinRequested;

    public Task<LobbyResult> Create(LobbySettings settings)
    {
        Leave();
        var completion = new TaskCompletionSource<LobbyResult>();
        _pending.Enqueue(() =>
        {
            var state = new LoopbackLobbyDirectory.LobbyState
            {
                Id = _directory.NextLobbyId(), Owner = _user, MaxMembers = settings.MaxMembers,
                Visibility = settings.Visibility
            };
            state.Members.Add(_user);
            foreach (var (key, value) in settings.Data)
            {
                state.Data[key] = value;
            }

            _directory.Lobbies[state.Id] = state;
            _current = new LoopbackLobby(state, _directory, _user);
            completion.SetResult(LobbyResult.Success(_current));
        });
        return completion.Task;
    }

    public Task<LobbyResult> Join(LobbyId id)
    {
        Leave();
        var completion = new TaskCompletionSource<LobbyResult>();
        _pending.Enqueue(() =>
        {
            if (!_directory.Lobbies.TryGetValue(id.Value, out var state))
            {
                completion.SetResult(LobbyResult.Failure("That lobby no longer exists"));
                return;
            }

            if (!state.IsJoinable)
            {
                completion.SetResult(LobbyResult.Failure("That lobby is closed"));
                return;
            }

            if (state.Members.Count >= state.MaxMembers)
            {
                completion.SetResult(LobbyResult.Failure("That lobby is full"));
                return;
            }

            state.Members.Add(_user);
            _current = new LoopbackLobby(state, _directory, _user);
            _directory.NotifyMembers(state);
            completion.SetResult(LobbyResult.Success(_current));
        });
        return completion.Task;
    }

    public Task<IReadOnlyList<LobbyListing>> Search(LobbyQuery query)
    {
        var completion = new TaskCompletionSource<IReadOnlyList<LobbyListing>>();
        _pending.Enqueue(() =>
        {
            var matches = _directory.Lobbies.Values
                .Where(l => query.Source == LobbySource.Friends
                    ? l.Members.Any(m => m != _user)
                    : l.Visibility == LobbyVisibility.Public &&
                      query.Filters.All(f => l.Data.GetValueOrDefault(f.Key) == f.Value))
                .Take(query.MaxResults)
                .Select(l => new LobbyListing(new LobbyId(l.Id), l.Owner,
                    _directory.Platforms.TryGetValue(l.Owner, out var owner)
                        ? owner.LocalUser.DisplayName
                        : l.Owner.ToString(),
                    l.Members.Count, l.MaxMembers))
                .ToList();
            completion.SetResult(matches);
        });
        return completion.Task;
    }

    public void Leave()
    {
        if (_current == null)
        {
            return;
        }

        var state = _current.State;
        _current = null;
        state.Members.Remove(_user);
        if (state.Members.Count == 0)
        {
            _directory.Lobbies.Remove(state.Id);
            return;
        }

        // Like Steam: ownership passes to someone still there
        if (state.Owner == _user)
        {
            state.Owner = state.Members[0];
        }

        _directory.NotifyMembers(state);
    }

    public void ShowInviteDialog()
    {
    }

    public bool TryTakeLaunchLobby(out LobbyId lobby)
    {
        lobby = LaunchLobby ?? default;
        LaunchLobby = null;
        return lobby != default;
    }

    /// <summary>
    ///     Pretends the player accepted an invite to <paramref name="lobby" />.
    /// </summary>
    public void SimulateJoinRequest(LobbyId lobby)
    {
        _pending.Enqueue(() => JoinRequested?.Invoke(lobby));
    }

    public void QueueChanged(ulong lobbyId)
    {
        _pending.Enqueue(() =>
        {
            if (_current?.State.Id == lobbyId)
            {
                _current.RaiseChanged();
            }
        });
    }

    public void Poll()
    {
        // Only what was queued before this poll, so a completion that queues more work waits for the next one
        for (var count = _pending.Count; count > 0 && _pending.TryDequeue(out var action); count--)
        {
            action();
        }
    }
}

internal sealed class LoopbackLobby : ILobby
{
    private readonly LoopbackLobbyDirectory _directory;
    private readonly PlatformUserId _user;

    public LoopbackLobby(LoopbackLobbyDirectory.LobbyState state, LoopbackLobbyDirectory directory,
        PlatformUserId user)
    {
        State = state;
        _directory = directory;
        _user = user;
    }

    public LoopbackLobbyDirectory.LobbyState State { get; }

    public LobbyId Id => new(State.Id);
    public PlatformUserId Owner => State.Owner;
    public IReadOnlyList<PlatformUserId> Members => State.Members;
    public int MaxMembers => State.MaxMembers;

    public string? GetData(string key)
    {
        return State.Data.GetValueOrDefault(key);
    }

    public bool SetData(string key, string value)
    {
        if (State.Owner != _user)
        {
            return false;
        }

        State.Data[key] = value;
        _directory.NotifyMembers(State);
        return true;
    }

    public bool SetJoinable(bool joinable)
    {
        if (State.Owner != _user)
        {
            return false;
        }

        State.IsJoinable = joinable;
        return true;
    }

    public event Action? Changed;

    public void RaiseChanged()
    {
        Changed?.Invoke();
    }
}
