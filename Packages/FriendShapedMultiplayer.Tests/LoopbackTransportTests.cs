using FriendShapedMultiplayer.Transport;
using FriendShapedMultiplayer.Transport.Loopback;

namespace FriendShapedMultiplayer.Tests;

public class LoopbackTransportTests
{
    private static readonly TimeSpan _latency = TimeSpan.FromMilliseconds(100);

    [Fact]
    public void ClientsConnectAndGetSequentialIds()
    {
        using var session = new LoopbackSession(2);
        session.ConnectAll();

        Assert.Equal(["connected Peer(1)", "connected Peer(2)"], session.Host.Events);
        Assert.Equal([new PeerId(1), new PeerId(2)], session.Host.Transport.ConnectedPeers.Order());
        foreach (var client in session.Clients)
        {
            Assert.Equal(["connected Peer(Host)"], client.Events);
            Assert.Equal(TransportState.Connected, client.Transport.State);
            Assert.Equal([PeerId.Host], client.Transport.ConnectedPeers);
        }
    }

    [Fact]
    public void ConnectingToNobodyFails()
    {
        using var session = new LoopbackSession(1);
        var client = session.Clients[0];
        client.Transport.Connect(new LoopbackTarget("nobody"));
        Assert.Equal(TransportState.Connecting, client.Transport.State);

        session.Pump();

        Assert.Equal(["disconnected Peer(Host) ConnectionFailed"], client.Events);
        Assert.Equal(TransportState.Idle, client.Transport.State);
    }

    [Fact]
    public void FullHostRefusesExtraClients()
    {
        using var session = new LoopbackSession(2, maxClients: 1);
        session.ConnectAll();

        Assert.Equal(["connected Peer(1)"], session.Host.Events);
        Assert.Equal(["connected Peer(Host)"], session.Clients[0].Events);
        Assert.Equal(["disconnected Peer(Host) HostFull"], session.Clients[1].Events);
    }

    [Fact]
    public void LatencyDelaysEverything()
    {
        using var session = new LoopbackSession(1, new LoopbackSettings { Latency = _latency });
        var client = session.Clients[0];
        client.Transport.Connect(new LoopbackTarget(LoopbackTransport.DefaultHostName));

        session.Pump();
        Assert.Empty(session.Host.Events);

        // One way: the host hears about it first
        session.Advance(_latency);
        Assert.Equal(["connected Peer(1)"], session.Host.Events);
        Assert.Empty(client.Events);

        // Round trip: now the client knows too
        session.Advance(_latency);
        Assert.Equal(["connected Peer(Host)"], client.Events);

        session.Host.Transport.Send(new PeerId(1), [42], Delivery.Reliable);
        session.Advance(_latency - TimeSpan.FromMilliseconds(1));
        Assert.Empty(client.Payloads);
        session.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Single(client.Payloads);
    }

    [Fact]
    public void ReliableArrivesInOrderAndUnreliableCanBeLost()
    {
        using var session = new LoopbackSession(1, new LoopbackSettings { UnreliableLossRate = 1 });
        session.ConnectAll();

        for (byte i = 0; i < 100; i++)
        {
            session.Host.Transport.Send(new PeerId(1), [i], Delivery.Reliable);
            session.Host.Transport.Send(new PeerId(1), [255], Delivery.Unreliable);
        }

        session.Pump();

        var received = session.Clients[0].Payloads.Select(p => p.Bytes[0]).ToList();
        Assert.Equal(Enumerable.Range(0, 100).Select(i => (byte)i), received);
    }

    [Fact]
    public void SendingToAnUnknownPeerReturnsFalse()
    {
        using var session = new LoopbackSession(0);
        Assert.False(session.Host.Transport.Send(new PeerId(5), [1], Delivery.Reliable));
    }

    [Fact]
    public void HostDisconnectingAClientTellsBothSides()
    {
        using var session = new LoopbackSession(2);
        session.ConnectAll();
        session.Host.Events.Clear();

        session.Host.Transport.Disconnect(new PeerId(1), DisconnectReason.Requested);
        // Bookkeeping is immediate; the event waits for Poll
        Assert.Equal([new PeerId(2)], session.Host.Transport.ConnectedPeers);
        Assert.Empty(session.Host.Events);

        session.Pump();

        Assert.Equal(["disconnected Peer(1) Requested"], session.Host.Events);
        Assert.Equal(["connected Peer(Host)", "disconnected Peer(Host) Requested"], session.Clients[0].Events);
        Assert.Equal(TransportState.Idle, session.Clients[0].Transport.State);
        Assert.Equal(["connected Peer(Host)"], session.Clients[1].Events);
    }

    [Fact]
    public void HostShutdownDisconnectsEveryone()
    {
        using var session = new LoopbackSession(2);
        session.ConnectAll();

        session.Host.Transport.Shutdown();
        session.Pump();

        foreach (var client in session.Clients)
        {
            Assert.Equal("disconnected Peer(Host) Shutdown", client.Events.Last());
            Assert.Equal(TransportState.Idle, client.Transport.State);
        }

        // The name is free again
        session.Host.Transport.StartHost(new HostOptions());
        Assert.True(session.Host.Transport.IsHost);
    }

    [Fact]
    public void PayloadsSentBeforeADisconnectStillArriveFirst()
    {
        using var session = new LoopbackSession(1, new LoopbackSettings { Latency = _latency });
        session.ConnectAll();
        session.Advance(_latency * 2);
        var client = session.Clients[0];
        client.Events.Clear();

        session.Host.Transport.Send(new PeerId(1), [7], Delivery.Reliable);
        session.Host.Transport.Disconnect(new PeerId(1), DisconnectReason.Requested);
        session.Advance(_latency);

        Assert.Single(client.Payloads);
        Assert.Equal(["disconnected Peer(Host) Requested"], client.Events);
    }

    [Fact]
    public void ClientCanReconnectInTheSameFrame()
    {
        using var session = new LoopbackSession(1, new LoopbackSettings { Latency = _latency });
        var client = session.Clients[0];
        var target = new LoopbackTarget(LoopbackTransport.DefaultHostName);
        client.Transport.Connect(target);
        session.Advance(_latency * 2);

        client.Transport.Shutdown();
        client.Transport.Connect(target);
        session.Advance(_latency * 2);

        Assert.Equal(
            ["connected Peer(Host)", "disconnected Peer(Host) Requested", "connected Peer(Host)"],
            client.Events);
        Assert.Equal(TransportState.Connected, client.Transport.State);
        Assert.Equal(["connected Peer(1)", "disconnected Peer(1) Requested", "connected Peer(2)"],
            session.Host.Events);
    }

    [Fact]
    public void StartingTwiceThrows()
    {
        using var session = new LoopbackSession(0);
        Assert.Throws<InvalidOperationException>(() => session.Host.Transport.StartHost(new HostOptions()));
    }
}
