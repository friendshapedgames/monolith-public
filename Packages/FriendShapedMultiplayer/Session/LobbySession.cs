using System.Globalization;
using FriendShapedMultiplayer.Platforms;
using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Session;

/// <summary>
///     Hosting and joining through a platform lobby: the host creates a lobby and starts a session; joiners enter the
///     lobby, find the host there, and connect to them. Leaving either one leaves both.
/// </summary>
/// <remarks>
///     <para>
///         Each host or join attempt makes a new <see cref="NetSession" />. Register game message handlers in
///         <see cref="SessionStarted" />, which fires before the session connects.
///     </para>
///     <para>
///         The lobby records which member is the host (<see cref="HostUserKey" />) rather than trusting the lobby
///         owner: if the host leaves, the platform hands ownership to someone else, but the session has ended.
///     </para>
/// </remarks>
public sealed class LobbySession : IDisposable
{
    /// <summary>
    ///     Lobby data key holding the host's platform user id.
    /// </summary>
    public const string HostUserKey = "fsm_host";

    private readonly IBanStore _bans;
    private readonly SessionOptions _options;
    private readonly TimeProvider? _time;

    // Bumped by Leave so an attempt that's still waiting on the platform knows it was abandoned
    private int _attempt;
    private bool _isLobbyHost;
    private ILobby? _lobby;

    /// <param name="platform">Supplies lobbies, transports and the local identity.</param>
    /// <param name="options">Passed to each session.</param>
    /// <param name="bans">Shared by every session this hosts; in-memory if null.</param>
    /// <param name="time">The clock for sessions; the system clock if null.</param>
    public LobbySession(IPlatform platform, SessionOptions? options = null, IBanStore? bans = null,
        TimeProvider? time = null)
    {
        Platform = platform;
        _options = options ?? new SessionOptions();
        _bans = bans ?? new InMemoryBanStore();
        _time = time;
        Platform.Lobbies.JoinRequested += OnJoinRequested;
    }

    public IPlatform Platform { get; }

    /// <summary>
    ///     Applied to each new session's transport, e.g. to wrap it in a <see cref="SimulatedConditionsTransport" />.
    /// </summary>
    public Func<ITransport, ITransport>? TransportWrapper { get; set; }

    /// <summary>
    ///     The current (or most recent) session. Null before the first attempt.
    /// </summary>
    public NetSession? Session { get; private set; }

    public ILobby? Lobby => _lobby;

    /// <summary>
    ///     Waiting on the platform to create or enter a lobby.
    /// </summary>
    public bool IsBusy { get; private set; }

    /// <summary>
    ///     Idle and not busy: free to host or join.
    /// </summary>
    public bool IsIdle => !IsBusy && (Session == null || Session.State == SessionState.Idle);

    public void Dispose()
    {
        Leave();
        Platform.Lobbies.JoinRequested -= OnJoinRequested;
        Session?.Dispose();
    }

    /// <summary>
    ///     A new session was made for a host or join attempt. Attach game message handlers here.
    /// </summary>
    public event Action<NetSession>? SessionStarted;

    /// <summary>
    ///     The session ended (and we've left the lobby).
    /// </summary>
    public event SessionLeftHandler? Left;

    /// <summary>
    ///     The player accepted an invite or chose "Join game" from the platform's UI.
    /// </summary>
    public event Action<LobbyId>? JoinRequested;

    /// <summary>
    ///     Creates a lobby and hosts a session in it.
    /// </summary>
    /// <param name="lobbySettings">Visibility, size and data for the lobby.</param>
    /// <param name="hostOptions">Transport limits for the session.</param>
    public async Task<LobbyResult> HostAsync(LobbySettings lobbySettings, HostOptions hostOptions)
    {
        var attempt = BeginAttempt();
        try
        {
            var result = await Platform.Lobbies.Create(lobbySettings);
            if (attempt != _attempt)
            {
                LeaveLobbyIfJoined(result);
                return LobbyResult.Failure("Cancelled");
            }

            if (result.Lobby is not { } lobby)
            {
                return result;
            }

            var session = StartSession();
            try
            {
                session.Host(hostOptions);
            }
            catch (InvalidOperationException exception)
            {
                Platform.Lobbies.Leave();
                return LobbyResult.Failure(exception.Message);
            }

            lobby.SetData(HostUserKey, Platform.LocalUser.User.Id.ToString(CultureInfo.InvariantCulture));
            _lobby = lobby;
            _isLobbyHost = true;
            return result;
        }
        finally
        {
            EndAttempt(attempt);
        }
    }

    /// <summary>
    ///     Enters a lobby and joins the session its host is running.
    /// </summary>
    /// <returns>
    ///     The lobby once entered and connecting. The session's own <see cref="NetSession.Joined" /> or
    ///     <see cref="Left" /> follows.
    /// </returns>
    public async Task<LobbyResult> JoinAsync(LobbyId id)
    {
        var attempt = BeginAttempt();
        try
        {
            var result = await Platform.Lobbies.Join(id);
            if (attempt != _attempt)
            {
                LeaveLobbyIfJoined(result);
                return LobbyResult.Failure("Cancelled");
            }

            if (result.Lobby is not { } lobby)
            {
                return result;
            }

            if (!ulong.TryParse(lobby.GetData(HostUserKey), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var hostId))
            {
                Platform.Lobbies.Leave();
                return LobbyResult.Failure("That lobby isn't hosting a game");
            }

            var host = new PlatformUserId(Platform.Kind, hostId);
            if (host == Platform.LocalUser.User)
            {
                Platform.Lobbies.Leave();
                return LobbyResult.Failure("That's your own lobby");
            }

            if (!lobby.Members.Contains(host))
            {
                Platform.Lobbies.Leave();
                return LobbyResult.Failure("The host has left that lobby");
            }

            var session = StartSession();
            _lobby = lobby;
            _isLobbyHost = false;
            session.Join(Platform.GetConnectTarget(host));
            return result;
        }
        finally
        {
            EndAttempt(attempt);
        }
    }

    /// <summary>
    ///     Leaves the session and the lobby, or abandons an attempt still waiting on the platform.
    /// </summary>
    public void Leave()
    {
        _attempt++;
        IsBusy = false;
        Session?.Leave();
        LeaveLobby();
    }

    public void ShowInviteDialog()
    {
        Platform.Lobbies.ShowInviteDialog();
    }

    public void Poll()
    {
        Platform.Poll();
        Session?.Poll();
    }

    private int BeginAttempt()
    {
        if (!IsIdle)
        {
            throw new InvalidOperationException("Already in a session; call Leave first");
        }

        IsBusy = true;
        return ++_attempt;
    }

    private void EndAttempt(int attempt)
    {
        if (attempt == _attempt)
        {
            IsBusy = false;
        }
    }

    private NetSession StartSession()
    {
        Session?.Dispose();
        var transport = Platform.CreateTransport();
        if (TransportWrapper != null)
        {
            transport = TransportWrapper(transport);
        }

        var session = new NetSession(transport, Platform.LocalUser, _options, _bans, _time);
        session.Left += OnSessionLeft;
        Session = session;
        SessionStarted?.Invoke(session);
        return session;
    }

    private void OnSessionLeft(DisconnectReason reason, string? message)
    {
        LeaveLobby();
        Left?.Invoke(reason, message);
    }

    private void LeaveLobby()
    {
        if (_lobby == null)
        {
            return;
        }

        // The session dies with its host, but the platform keeps the lobby alive (with a new owner) until everyone
        // has left. Close it first, while we still own it, so nobody can wander in during that window.
        if (_isLobbyHost)
        {
            _lobby.SetJoinable(false);
        }

        _lobby = null;
        _isLobbyHost = false;
        Platform.Lobbies.Leave();
    }

    private void LeaveLobbyIfJoined(LobbyResult result)
    {
        if (result.Succeeded && Platform.Lobbies.Current?.Id == result.Lobby!.Id)
        {
            Platform.Lobbies.Leave();
        }
    }

    private void OnJoinRequested(LobbyId lobby)
    {
        JoinRequested?.Invoke(lobby);
    }
}
