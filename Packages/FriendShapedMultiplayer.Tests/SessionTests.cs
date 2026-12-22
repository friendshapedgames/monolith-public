using FriendShapedMultiplayer.Messages;
using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;
using FriendShapedMultiplayer.Transport.Loopback;

namespace FriendShapedMultiplayer.Tests;

/// <summary>
///     A hosting session plus client sessions on one loopback network, with a manual clock.
/// </summary>
public sealed class SessionHarness : IDisposable
{
    private int _nextUserId = 100;

    public SessionHarness(LoopbackSettings? settings = null, SessionOptions? options = null)
    {
        Time = new ManualTime();
        Network = new LoopbackNetwork((settings ?? new LoopbackSettings()) with { Time = Time });
        Options = options ?? new SessionOptions { BuildId = "test-build" };
        Host = CreatePeer("Host");
        Host.Session.Host(new HostOptions());
    }

    public ManualTime Time { get; }
    public LoopbackNetwork Network { get; }
    public SessionOptions Options { get; }
    public Peer Host { get; }
    public List<Peer> Clients { get; } = new();
    public IEnumerable<Peer> Everyone => Clients.Prepend(Host);

    public void Dispose()
    {
        foreach (var peer in Everyone)
        {
            peer.Session.Dispose();
        }
    }

    /// <summary>
    ///     A client session that hasn't joined yet.
    /// </summary>
    /// <param name="name">Display name to ask for.</param>
    /// <param name="options">Overrides the harness's options, e.g. to fake a different build.</param>
    /// <param name="user">Platform identity; a fresh one if null.</param>
    public Peer AddClient(string name, SessionOptions? options = null, PlatformUserId? user = null)
    {
        var peer = CreatePeer(name, options, user);
        Clients.Add(peer);
        return peer;
    }

    public Peer Join(string name, SessionOptions? options = null, PlatformUserId? user = null)
    {
        var peer = AddClient(name, options, user);
        peer.Session.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        Pump();
        return peer;
    }

    public void Pump(int rounds = 6)
    {
        for (var i = 0; i < rounds; i++)
        {
            foreach (var peer in Everyone)
            {
                peer.Session.Poll();
            }
        }
    }

    /// <summary>
    ///     Moves the clock forward in small steps, polling as it goes, so periodic work (pings) happens on time.
    /// </summary>
    public void Advance(TimeSpan total, TimeSpan? step = null)
    {
        var stepSize = step ?? TimeSpan.FromMilliseconds(10);
        for (var elapsed = TimeSpan.Zero; elapsed < total; elapsed += stepSize)
        {
            Time.Advance(stepSize);
            Pump(2);
        }
    }

    private Peer CreatePeer(string name, SessionOptions? options = null, PlatformUserId? user = null)
    {
        var transport = new LoopbackTransport(Network, name == "Host" ? LoopbackTransport.DefaultHostName : name);
        var identity = new LocalIdentity(user ?? new PlatformUserId(Platform.Direct, (ulong)_nextUserId++), name);
        return new Peer(new NetSession(transport, identity, options ?? Options, time: Time));
    }

    public sealed class Peer
    {
        public Peer(NetSession session)
        {
            Session = session;
            session.Joined += () => Events.Add("joined");
            session.Left += (reason, message) => Left.Add((reason, message));
            session.PeerJoined += entry => Events.Add($"+{entry.DisplayName}");
            session.PeerLeft += (entry, reason) => Events.Add($"-{entry.DisplayName} {reason}");
            session.ChatReceived += line => Chat.Add($"{line.DisplayName}: {line.Text}");
            session.Messages.UnauthorizedMessage += (from, id) => Unauthorized.Add((from, id));
        }

        public NetSession Session { get; }
        public List<string> Events { get; } = new();
        public List<(DisconnectReason Reason, string? Message)> Left { get; } = new();
        public List<string> Chat { get; } = new();
        public List<(PeerId From, ushort Id)> Unauthorized { get; } = new();

        public List<string> RosterNames => Session.Roster.Select(e => e.DisplayName).ToList();
    }
}

public class SessionTests
{
    [Fact]
    public void ClientsJoinAndEveryoneSeesTheSameRoster()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");
        var bob = harness.Join("Bob");

        foreach (var peer in harness.Everyone)
        {
            Assert.Equal(["Host", "Alice", "Bob"], peer.RosterNames);
        }

        Assert.Equal(new PeerId(1), alice.Session.LocalPeer);
        Assert.Equal(new PeerId(2), bob.Session.LocalPeer);
        Assert.Equal(SessionState.Joined, bob.Session.State);
        Assert.Equal(["joined", "+Alice", "+Bob"], harness.Host.Events);
        Assert.Equal(["joined", "+Bob"], alice.Events);
        Assert.Equal(["joined"], bob.Events);
    }

    [Fact]
    public void DuplicateNamesGetANumber()
    {
        using var harness = new SessionHarness();
        harness.Join("Bob");
        harness.Join("Bob");
        harness.Join("   ");

        Assert.Equal(["Host", "Bob", "Bob 2", "Player"], harness.Host.RosterNames);
    }

    [Fact]
    public void DifferentBuildIsTurnedAway()
    {
        using var harness = new SessionHarness();
        var outdated = harness.Join("Old", harness.Options with { BuildId = "older-build" });

        var (reason, message) = Assert.Single(outdated.Left);
        Assert.Equal(DisconnectReason.VersionMismatch, reason);
        Assert.Contains("test-build", message);
        Assert.Equal(SessionState.Idle, outdated.Session.State);
        Assert.Equal(["Host"], harness.Host.RosterNames);
    }

    [Fact]
    public void SameUserCantJoinTwice()
    {
        using var harness = new SessionHarness();
        var user = new PlatformUserId(Platform.Direct, 7);
        harness.Join("First", user: user);
        var second = harness.Join("Second", user: user);

        Assert.Equal(DisconnectReason.DuplicateUser, Assert.Single(second.Left).Reason);
    }

    [Fact]
    public void KickedPlayerIsToldWhyAndCanRejoin()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");
        var bob = harness.Join("Bob");

        harness.Host.Session.Kick(alice.Session.LocalPeer!.Value, "take a break");
        harness.Pump();

        Assert.Equal([(DisconnectReason.Kicked, "take a break")], alice.Left);
        Assert.Equal(["Host", "Bob"], harness.Host.RosterNames);
        Assert.Equal(["Host", "Bob"], bob.RosterNames);
        Assert.Contains("-Alice Kicked", bob.Events);

        alice.Session.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        harness.Pump();
        Assert.Equal(SessionState.Joined, alice.Session.State);
    }

    [Fact]
    public void BannedPlayerCantRejoinUntilUnbanned()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");
        var aliceUser = alice.Session.Roster.Single(e => e.DisplayName == "Alice").User;

        harness.Host.Session.Ban(alice.Session.LocalPeer!.Value, "no griefing");
        harness.Pump();
        Assert.Equal([(DisconnectReason.Banned, "no griefing")], alice.Left);
        Assert.True(harness.Host.Session.Bans.IsBanned(aliceUser));

        alice.Session.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        harness.Pump();
        Assert.Equal((DisconnectReason.Banned, "no griefing"), alice.Left.Last());

        harness.Host.Session.Bans.Remove(aliceUser);
        alice.Session.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        harness.Pump();
        Assert.Equal(SessionState.Joined, alice.Session.State);
    }

    [Fact]
    public void ChatReachesEveryoneWithNames()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");
        var bob = harness.Join("Bob");

        alice.Session.SendChat("  hi all  ");
        harness.Pump();
        harness.Host.Session.SendChat("welcome");
        harness.Pump();

        foreach (var peer in harness.Everyone)
        {
            Assert.Equal(["Alice: hi all", "Host: welcome"], peer.Chat);
        }

        Assert.Empty(bob.Unauthorized);
    }

    [Fact]
    public void ChatIsRateLimitedPerPlayer()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");

        for (var i = 0; i < 8; i++)
        {
            alice.Session.SendChat($"spam {i}");
        }

        harness.Pump();
        Assert.Equal(harness.Options.ChatRateLimit, harness.Host.Chat.Count);

        harness.Advance(harness.Options.ChatRateWindow);
        alice.Session.SendChat("later");
        harness.Pump();
        Assert.Equal("Alice: later", harness.Host.Chat.Last());
    }

    [Fact]
    public void MutedPlayersChatIsDropped()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");
        var aliceId = alice.Session.LocalPeer!.Value;

        harness.Host.Session.SetMuted(aliceId, true);
        alice.Session.SendChat("can anyone hear me");
        harness.Pump();
        Assert.Empty(harness.Host.Chat);
        Assert.True(harness.Host.Session.IsMuted(aliceId));

        harness.Host.Session.SetMuted(aliceId, false);
        alice.Session.SendChat("now?");
        harness.Pump();
        Assert.Equal(["Alice: now?"], harness.Host.Chat);
    }

    [Fact]
    public void MutesEndWhenTheHostStopsHosting()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");
        harness.Host.Session.SetMuted(alice.Session.LocalPeer!.Value, true);

        harness.Host.Session.Leave();
        harness.Pump();
        harness.Host.Session.Host(new HostOptions());
        alice.Session.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        harness.Pump();

        Assert.Equal(SessionState.Joined, alice.Session.State);
        Assert.False(harness.Host.Session.IsMuted(alice.Session.LocalPeer!.Value));
    }

    [Fact]
    public void ClientsCantSendHostOnlyMessages()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");

        // A tampered client pretending to be the host's chat relay
        alice.Session.Messages.Send(PeerId.Host,
            new ChatBroadcastMessage { From = PeerId.Host, Text = "I am the host" });
        harness.Pump();

        Assert.Empty(harness.Host.Chat);
        Assert.Equal([(new PeerId(1), ChatBroadcastMessage.MessageId)], harness.Host.Unauthorized);
    }

    [Fact]
    public void HostIgnoresPeersThatNeverSayHelloThenDropsThem()
    {
        using var harness = new SessionHarness();
        using var raw = new LoopbackSession.Peer(new LoopbackTransport(harness.Network, "raw"));
        raw.Transport.Connect(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        harness.Pump();
        raw.Transport.Poll();

        raw.Hub.Send(PeerId.Host, new ChatRequestMessage { Text = "skipping the handshake" });
        harness.Pump();
        Assert.Empty(harness.Host.Chat);

        harness.Advance(harness.Options.HandshakeTimeout + harness.Options.RemovalGracePeriod +
                        TimeSpan.FromMilliseconds(100));
        raw.Transport.Poll();
        Assert.Equal("disconnected Peer(Host) HandshakeTimeout", raw.Events.Last());
    }

    [Fact]
    public void ClientThatIgnoresItsKickIsDisconnectedAfterTheGracePeriod()
    {
        using var harness = new SessionHarness();
        using var raw = new LoopbackSession.Peer(new LoopbackTransport(harness.Network, "raw"));
        raw.Transport.Connect(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        harness.Pump();
        raw.Transport.Poll();
        raw.Hub.Send(PeerId.Host, new HelloMessage
        {
            BuildId = "test-build", ProtocolVersion = 1, DisplayName = "Stubborn",
            User = new PlatformUserId(Platform.Direct, 1)
        });
        harness.Pump();
        Assert.Contains("Stubborn", harness.Host.RosterNames);

        harness.Host.Session.Kick(new PeerId(1));
        harness.Pump();
        raw.Transport.Poll();
        Assert.Equal(TransportState.Connected, raw.Transport.State);

        harness.Advance(harness.Options.RemovalGracePeriod + TimeSpan.FromMilliseconds(50));
        raw.Transport.Poll();
        Assert.Equal("disconnected Peer(Host) Kicked", raw.Events.Last());
    }

    [Fact]
    public void ClockSyncsAndRoundTripIsMeasured()
    {
        var latency = TimeSpan.FromMilliseconds(50);
        using var harness = new SessionHarness(new LoopbackSettings { Latency = latency });
        var alice = harness.Join("Alice");
        harness.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(SessionState.Joined, alice.Session.State);

        Assert.InRange(alice.Session.Time - harness.Host.Session.Time, -0.011, 0.011);

        var clientRtt = alice.Session.GetRoundTripTime(PeerId.Host);
        var hostRtt = harness.Host.Session.GetRoundTripTime(new PeerId(1));
        Assert.NotNull(clientRtt);
        Assert.NotNull(hostRtt);
        // Two hops of latency, plus up to one polling step of delay on each side
        Assert.InRange(clientRtt.Value.TotalMilliseconds, 99.9, 125);
        Assert.InRange(hostRtt.Value.TotalMilliseconds, 99.9, 125);
    }

    [Fact]
    public void HostLeavingEndsTheSessionForEveryone()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");

        harness.Host.Session.Leave();
        harness.Pump();

        Assert.Equal([(DisconnectReason.Requested, (string?)null)], harness.Host.Left);
        Assert.Equal([(DisconnectReason.Shutdown, (string?)null)], alice.Left);
        Assert.Empty(alice.Session.Roster);
    }

    [Fact]
    public void ClientLeavingIsAnnounced()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");
        var bob = harness.Join("Bob");

        alice.Session.Leave();
        harness.Pump();

        Assert.Equal([(DisconnectReason.Requested, (string?)null)], alice.Left);
        Assert.Contains("-Alice Requested", harness.Host.Events);
        Assert.Contains("-Alice Requested", bob.Events);
        Assert.Equal(["Host", "Bob"], bob.RosterNames);
    }

    [Fact]
    public void GameMessagesOnlyReachJoinedPlayers()
    {
        using var harness = new SessionHarness();
        var alice = harness.Join("Alice");
        var received = new List<PeerId>();
        harness.Host.Session.Messages.On((PeerId sender, in EmptyMessage _) => received.Add(sender));
        alice.Session.Messages.On((PeerId sender, in EmptyMessage _) => received.Add(sender));

        alice.Session.SendToAll(new EmptyMessage());
        Assert.Equal(1, harness.Host.Session.SendToAll(new EmptyMessage()));
        harness.Pump();

        Assert.Equal([PeerId.Host, new PeerId(1)], received.Order());
    }
}

public class BanStoreTests
{
    [Fact]
    public void JsonFileBanStoreSurvivesReload()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fsm-bans-{Guid.NewGuid()}.json");
        try
        {
            var user = new PlatformUserId(Platform.Steam, 76561198000000000);
            var store = new JsonFileBanStore(path);
            store.Add(new BanEntry(user, "Griefer", "spawn camping", DateTimeOffset.UnixEpoch));

            var reloaded = new JsonFileBanStore(path);
            Assert.True(reloaded.IsBanned(user));
            Assert.Equal("spawn camping", Assert.Single(reloaded.Entries).Reason);

            Assert.True(reloaded.Remove(user));
            Assert.False(new JsonFileBanStore(path).IsBanned(user));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CorruptFileIsSetAsideNotOverwritten()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fsm-bans-{Guid.NewGuid()}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            var store = new JsonFileBanStore(path);
            Assert.Empty(store.Entries);
            Assert.True(File.Exists(path + ".corrupt"));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".corrupt");
        }
    }
}
