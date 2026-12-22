using System.Diagnostics;
using FriendShapedMultiplayer.Direct;
using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Tests;

/// <summary>
///     Real UDP sockets on localhost, so these run in wall-clock time.
/// </summary>
[Collection("Direct")]
public class DirectTransportTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void ClientsConnectAndExchangePayloads()
    {
        using var host = new Recorder(new DirectTransport(new DirectOptions { Port = 0 }));
        host.Transport.StartHost(new HostOptions());
        using var alice = new Recorder(new DirectTransport());
        using var bob = new Recorder(new DirectTransport());

        alice.Transport.Connect(new DirectTarget("127.0.0.1", host.Transport.LocalPort));
        bob.Transport.Connect(new DirectTarget("127.0.0.1", host.Transport.LocalPort));
        PumpUntil(() => host.Transport.ConnectedPeers.Count == 2 && alice.Connected && bob.Connected,
            host, alice, bob);

        Assert.Equal([new PeerId(1), new PeerId(2)], host.Transport.ConnectedPeers.Order());

        var big = Enumerable.Range(0, 20_000).Select(i => (byte)i).ToArray();
        foreach (var peer in host.Transport.ConnectedPeers)
        {
            host.Transport.Send(peer, big, Delivery.Reliable);
        }

        alice.Transport.Send(PeerId.Host, [1, 2, 3], Delivery.Reliable, 2);
        PumpUntil(() => alice.Payloads.Count == 1 && bob.Payloads.Count == 1 && host.Payloads.Count == 1,
            host, alice, bob);

        Assert.Equal(big, alice.Payloads[0].Bytes);
        Assert.Equal(big, bob.Payloads[0].Bytes);
        Assert.Equal(PeerId.Host, alice.Payloads[0].From);
        Assert.Equal([1, 2, 3], host.Payloads[0].Bytes);
        Assert.Equal(2, host.Payloads[0].Lane);
    }

    [Fact]
    public void DisconnectReasonReachesTheOtherSide()
    {
        using var host = new Recorder(new DirectTransport(new DirectOptions { Port = 0 }));
        host.Transport.StartHost(new HostOptions());
        using var alice = new Recorder(new DirectTransport());
        alice.Transport.Connect(new DirectTarget("127.0.0.1", host.Transport.LocalPort));
        PumpUntil(() => alice.Connected && host.Transport.ConnectedPeers.Count == 1, host, alice);

        host.Transport.Disconnect(new PeerId(1), DisconnectReason.Kicked);
        PumpUntil(() => alice.Disconnects.Count == 1 && host.Disconnects.Count == 1, host, alice);

        Assert.Equal((PeerId.Host, DisconnectReason.Kicked), alice.Disconnects[0]);
        Assert.Equal(TransportState.Idle, alice.Transport.State);
    }

    [Fact]
    public void FullHostRefusesWithAReason()
    {
        using var host = new Recorder(new DirectTransport(new DirectOptions { Port = 0 }));
        host.Transport.StartHost(new HostOptions { MaxClients = 1 });
        using var alice = new Recorder(new DirectTransport());
        using var bob = new Recorder(new DirectTransport());

        alice.Transport.Connect(new DirectTarget("127.0.0.1", host.Transport.LocalPort));
        PumpUntil(() => alice.Connected, host, alice);
        bob.Transport.Connect(new DirectTarget("127.0.0.1", host.Transport.LocalPort));
        PumpUntil(() => bob.Disconnects.Count == 1, host, alice, bob);

        Assert.Equal((PeerId.Host, DisconnectReason.HostFull), bob.Disconnects[0]);
    }

    /// <summary>
    ///     Requests handled in the same poll used to all be accepted, since only fully connected clients were counted.
    /// </summary>
    [Fact]
    public void SimultaneousRequestsDontExceedTheLimit()
    {
        using var host = new Recorder(new DirectTransport(new DirectOptions { Port = 0 }));
        host.Transport.StartHost(new HostOptions { MaxClients = 1 });
        using var alice = new Recorder(new DirectTransport());
        using var bob = new Recorder(new DirectTransport());

        alice.Transport.Connect(new DirectTarget("127.0.0.1", host.Transport.LocalPort));
        bob.Transport.Connect(new DirectTarget("127.0.0.1", host.Transport.LocalPort));

        // Let both requests queue up on the host before it polls, so they're handled together
        Thread.Sleep(200);
        PumpUntil(() => alice.Disconnects.Count + bob.Disconnects.Count == 1 && (alice.Connected || bob.Connected),
            host, alice, bob);

        var (admitted, refused) = alice.Connected ? (alice, bob) : (bob, alice);
        Assert.False(refused.Connected);
        Assert.Empty(admitted.Disconnects);
        Assert.Equal([(PeerId.Host, DisconnectReason.HostFull)], refused.Disconnects);
        Assert.Single(host.Transport.ConnectedPeers);
    }

    [Fact]
    public void HostShutdownReachesClients()
    {
        using var host = new Recorder(new DirectTransport(new DirectOptions { Port = 0 }));
        host.Transport.StartHost(new HostOptions());
        using var alice = new Recorder(new DirectTransport());
        alice.Transport.Connect(new DirectTarget("127.0.0.1", host.Transport.LocalPort));
        PumpUntil(() => alice.Connected, host, alice);

        host.Transport.Shutdown();
        PumpUntil(() => alice.Disconnects.Count == 1, host, alice);

        Assert.Equal((PeerId.Host, DisconnectReason.Shutdown), alice.Disconnects[0]);
    }

    [Fact]
    public void TakenPortThrows()
    {
        using var first = new DirectTransport(new DirectOptions { Port = 0 });
        first.StartHost(new HostOptions());
        using var second = new DirectTransport(new DirectOptions { Port = first.LocalPort });

        Assert.Throws<InvalidOperationException>(() => second.StartHost(new HostOptions()));
    }

    /// <summary>
    ///     Phase 2's done criterion, minus Godot: two players join a host over real UDP, chat, and get kicked.
    /// </summary>
    [Fact]
    public void SessionsJoinChatAndKickOverUdp()
    {
        var options = new SessionOptions { BuildId = "udp-test" };
        var hostTransport = new DirectTransport(new DirectOptions { Port = 0 });
        using var host = new NetSession(hostTransport, Identity(1, "Host"), options);
        host.Host(new HostOptions());

        var target = new DirectTarget("127.0.0.1", hostTransport.LocalPort);
        using var alice = new NetSession(new DirectTransport(), Identity(2, "Alice"), options);
        using var bob = new NetSession(new DirectTransport(), Identity(3, "Bob"), options);
        var bobChat = new List<string>();
        bob.ChatReceived += line => bobChat.Add($"{line.DisplayName}: {line.Text}");
        (DisconnectReason, string?)? aliceLeft = null;
        alice.Left += (reason, message) => aliceLeft = (reason, message);

        alice.Join(target);
        bob.Join(target);
        PumpUntil(() => host.Roster.Count == 3 && alice.Roster.Count == 3 && bob.Roster.Count == 3,
            host, alice, bob);

        alice.SendChat("hello over udp");
        PumpUntil(() => bobChat.Count == 1, host, alice, bob);
        Assert.Equal("Alice: hello over udp", bobChat[0]);

        host.Kick(alice.LocalPeer!.Value, "bye");
        PumpUntil(() => aliceLeft != null && bob.Roster.Count == 2, host, alice, bob);
        Assert.Equal((DisconnectReason.Kicked, "bye"), aliceLeft);
        Assert.Equal(["Host", "Bob"], bob.Roster.Select(e => e.DisplayName));
    }

    private static LocalIdentity Identity(ulong id, string name)
    {
        return new LocalIdentity(new PlatformUserId(Platform.Direct, id), name);
    }

    private static void PumpUntil(Func<bool> condition, params Recorder[] peers)
    {
        PumpUntil(condition, () =>
        {
            foreach (var peer in peers)
            {
                peer.Transport.Poll();
            }
        });
    }

    private static void PumpUntil(Func<bool> condition, params NetSession[] sessions)
    {
        PumpUntil(condition, () =>
        {
            foreach (var session in sessions)
            {
                session.Poll();
            }
        });
    }

    private static void PumpUntil(Func<bool> condition, Action poll)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > _timeout)
            {
                throw new TimeoutException("Condition not met in time");
            }

            poll();
            Thread.Sleep(5);
        }
    }

    private sealed class Recorder : IDisposable
    {
        public Recorder(DirectTransport transport)
        {
            Transport = transport;
            transport.PeerConnected += _ => Connected = true;
            transport.PeerDisconnected += (peer, reason) => Disconnects.Add((peer, reason));
            transport.PayloadReceived += (from, payload, lane) => Payloads.Add((from, payload.ToArray(), lane));
        }

        public DirectTransport Transport { get; }
        public bool Connected { get; private set; }
        public List<(PeerId Peer, DisconnectReason Reason)> Disconnects { get; } = new();
        public List<(PeerId From, byte[] Bytes, byte Lane)> Payloads { get; } = new();

        public void Dispose()
        {
            Transport.Dispose();
        }
    }
}
