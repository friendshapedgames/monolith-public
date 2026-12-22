using FriendShapedMultiplayer.Platforms;
using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;
using FriendShapedMultiplayer.Transport.Loopback;

namespace FriendShapedMultiplayer.Tests;

public sealed class LobbyHarness : IDisposable
{
    private ulong _nextUserId = 1000;

    public LobbyHarness()
    {
        Time = new ManualTime();
        Network = new LoopbackNetwork(new LoopbackSettings { Time = Time });
    }

    public ManualTime Time { get; }
    public LoopbackNetwork Network { get; }
    public LoopbackLobbyDirectory Directory { get; } = new();
    public List<LobbySession> Players { get; } = new();

    public void Dispose()
    {
        foreach (var player in Players)
        {
            player.Dispose();
            player.Platform.Dispose();
        }
    }

    public LobbySession AddPlayer(string name)
    {
        var identity = new LocalIdentity(new PlatformUserId(Platform.Steam, _nextUserId++), name);
        var player = new LobbySession(new LoopbackPlatform(Network, Directory, identity), time: Time);
        Players.Add(player);
        return player;
    }

    public void Pump(int rounds = 8)
    {
        for (var i = 0; i < rounds; i++)
        {
            foreach (var player in Players)
            {
                player.Poll();
            }
        }
    }

    public T Await<T>(Task<T> task)
    {
        for (var i = 0; i < 20 && !task.IsCompleted; i++)
        {
            Pump(1);
        }

        Assert.True(task.IsCompleted, "Task didn't finish");
        return task.Result;
    }

    public LobbyResult Host(LobbySession player)
    {
        var result = Await(player.HostAsync(new LobbySettings(), new HostOptions()));
        Pump();
        return result;
    }

    public LobbyResult Join(LobbySession player, LobbyId lobby)
    {
        var result = Await(player.JoinAsync(lobby));
        Pump();
        return result;
    }
}

public class LobbySessionTests
{
    [Fact]
    public void HostAndJoinThroughALobby()
    {
        using var harness = new LobbyHarness();
        var host = harness.AddPlayer("Host");
        var guest = harness.AddPlayer("Guest");
        var started = new List<SessionState>();
        guest.SessionStarted += session => started.Add(session.State);

        var hosted = harness.Host(host);
        Assert.True(hosted.Succeeded, hosted.Error);
        Assert.Equal(host.Platform.LocalUser.User.Id.ToString(), hosted.Lobby!.GetData(LobbySession.HostUserKey));

        var joined = harness.Join(guest, hosted.Lobby.Id);
        Assert.True(joined.Succeeded, joined.Error);
        Assert.Equal(SessionState.Joined, guest.Session!.State);
        Assert.Equal(["Host", "Guest"], host.Session!.Roster.Select(e => e.DisplayName));
        Assert.Equal(2, host.Lobby!.Members.Count);

        // Handlers can be attached before the session connects
        Assert.Equal([SessionState.Idle], started);
    }

    [Fact]
    public void LeavingTheSessionLeavesTheLobby()
    {
        using var harness = new LobbyHarness();
        var host = harness.AddPlayer("Host");
        var guest = harness.AddPlayer("Guest");
        var lobby = harness.Host(host).Lobby!;
        harness.Join(guest, lobby.Id);

        guest.Leave();
        harness.Pump();
        Assert.Null(guest.Lobby);
        Assert.Equal([host.Platform.LocalUser.User], host.Lobby!.Members);
        Assert.True(guest.IsIdle);

        host.Leave();
        harness.Pump();
        Assert.Empty(harness.Directory.Lobbies);
    }

    [Fact]
    public void KickedPlayerLeavesTheLobbyToo()
    {
        using var harness = new LobbyHarness();
        var host = harness.AddPlayer("Host");
        var guest = harness.AddPlayer("Guest");
        var lobby = harness.Host(host).Lobby!;
        harness.Join(guest, lobby.Id);
        (DisconnectReason, string?)? left = null;
        guest.Left += (reason, message) => left = (reason, message);

        host.Session!.Kick(guest.Session!.LocalPeer!.Value, "out");
        harness.Pump();

        Assert.Equal((DisconnectReason.Kicked, "out"), left);
        Assert.Null(guest.Lobby);
        Assert.Single(host.Lobby!.Members);
    }

    [Fact]
    public void HostEndingTheSessionEndsItForGuestsEvenThoughTheLobbySurvives()
    {
        using var harness = new LobbyHarness();
        var host = harness.AddPlayer("Host");
        var guest = harness.AddPlayer("Guest");
        var late = harness.AddPlayer("Late");
        var lobby = harness.Host(host).Lobby!;
        harness.Join(guest, lobby.Id);

        // Steam-style: the guest briefly owns the lobby before leaving it, so a latecomer could still find it
        host.Leave();
        var result = harness.Await(late.JoinAsync(lobby.Id));
        harness.Pump();

        Assert.False(result.Succeeded);
        Assert.True(guest.IsIdle);
        Assert.Null(late.Lobby);
    }

    [Fact]
    public void HostClosesTheLobbyToNewcomersOnTheWayOut()
    {
        using var harness = new LobbyHarness();
        var host = harness.AddPlayer("Host");
        var guest = harness.AddPlayer("Guest");
        var late = harness.AddPlayer("Late");
        var lobby = harness.Host(host).Lobby!;
        harness.Join(guest, lobby.Id);

        // Only the host polls: the guest hasn't noticed yet, so the lobby still exists, owned by the guest
        host.Leave();
        host.Poll();
        Assert.Equal([guest.Platform.LocalUser.User], guest.Lobby!.Members);

        var task = late.JoinAsync(lobby.Id);
        late.Poll();
        Assert.Equal("That lobby is closed", harness.Await(task).Error);
    }

    [Fact]
    public void LobbyWithoutAHostIsRefused()
    {
        using var harness = new LobbyHarness();
        var owner = harness.AddPlayer("Owner");
        var guest = harness.AddPlayer("Guest");
        var lobby = harness.Await(owner.Platform.Lobbies.Create(new LobbySettings())).Lobby!;

        var result = harness.Join(guest, lobby.Id);

        Assert.Equal("That lobby isn't hosting a game", result.Error);
        Assert.Null(guest.Platform.Lobbies.Current);
    }

    [Fact]
    public void LeavingWhileTheLobbyIsBeingCreatedCancels()
    {
        using var harness = new LobbyHarness();
        var host = harness.AddPlayer("Host");

        var task = host.HostAsync(new LobbySettings(), new HostOptions());
        Assert.True(host.IsBusy);
        host.Leave();
        var result = harness.Await(task);

        Assert.Equal("Cancelled", result.Error);
        Assert.Empty(harness.Directory.Lobbies);
        Assert.True(host.IsIdle);
    }

    [Fact]
    public void JoinRequestsAreForwarded()
    {
        using var harness = new LobbyHarness();
        var player = harness.AddPlayer("Player");
        var requested = new List<LobbyId>();
        player.JoinRequested += requested.Add;

        ((LoopbackLobbyService)player.Platform.Lobbies).SimulateJoinRequest(new LobbyId(42));
        harness.Pump();

        Assert.Equal([new LobbyId(42)], requested);
    }

    [Fact]
    public void ClaimingSomeoneElsesIdentityIsRejected()
    {
        using var harness = new SessionHarness();
        var real = new PlatformUserId(Platform.Steam, 1);
        var claimed = new PlatformUserId(Platform.Steam, 2);
        var transport = new LoopbackTransport(harness.Network, "impostor", real);
        using var impostor = new NetSession(transport, new LocalIdentity(claimed, "Impostor"), harness.Options,
            time: harness.Time);
        (DisconnectReason, string?)? left = null;
        impostor.Left += (reason, message) => left = (reason, message);

        impostor.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        for (var i = 0; i < 6; i++)
        {
            harness.Pump(1);
            impostor.Poll();
        }

        Assert.Equal(DisconnectReason.IdentityMismatch, left?.Item1);
        Assert.Equal(["Host"], harness.Host.RosterNames);
    }
}
