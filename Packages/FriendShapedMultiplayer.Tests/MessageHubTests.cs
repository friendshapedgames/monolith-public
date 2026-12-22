using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer.Tests;

public class MessageHubTests
{
    /// <summary>
    ///     Phase 1's done criterion: a host and two clients round-trip a message carrying a 10 KB string.
    /// </summary>
    [Fact]
    public void HostAndTwoClientsRoundTripTenKilobyteString()
    {
        using var session = new LoopbackSession(2);
        session.ConnectAll();

        var text = string.Concat(Enumerable.Range(0, 10 * 1024).Select(i => (char)('a' + i % 26)));
        var hostReceived = new List<(PeerId From, string Text)>();
        session.Host.Hub.On((PeerId sender, in BigTextMessage message) => hostReceived.Add((sender, message.Text)));

        foreach (var client in session.Clients)
        {
            // Each client echoes what the host sends, so the text crosses the wire twice
            var hub = client.Hub;
            hub.On((PeerId sender, in BigTextMessage message) =>
            {
                Assert.Equal(PeerId.Host, sender);
                hub.Send(PeerId.Host, message);
            });
        }

        var sentTo = session.Host.Hub.SendToAll(new BigTextMessage { Text = text });
        session.Pump();

        Assert.Equal(2, sentTo);
        Assert.Equal([new PeerId(1), new PeerId(2)], hostReceived.Select(r => r.From).Order());
        Assert.All(hostReceived, r => Assert.Equal(text, r.Text));
        Assert.All(session.Everyone, peer => Assert.Empty(peer.Malformed));
    }

    [Fact]
    public void SendToAllExceptSkipsOnePeer()
    {
        using var session = new LoopbackSession(3);
        session.ConnectAll();
        var received = new List<int>();
        for (var i = 0; i < session.Clients.Count; i++)
        {
            var index = i;
            session.Clients[i].Hub.On((PeerId _, in EmptyMessage _) => received.Add(index));
        }

        Assert.Equal(2, session.Host.Hub.SendToAllExcept(new PeerId(2), new EmptyMessage()));
        session.Pump();

        Assert.Equal([0, 2], received.Order());
    }

    [Fact]
    public void BadPayloadsAreReportedAndDropped()
    {
        using var session = new LoopbackSession(1);
        session.ConnectAll();
        var client = session.Clients[0];
        var handled = 0;
        client.Hub.On((PeerId _, in ChatMessage _) => handled++);

        var valid = MessageHub.Serialize(new ChatMessage { Text = "hello" });
        session.Host.Transport.Send(new PeerId(1), valid[..^2], Delivery.Reliable); // truncated
        session.Host.Transport.Send(new PeerId(1), [.. valid, 0], Delivery.Reliable); // trailing byte
        session.Host.Transport.Send(new PeerId(1), [1], Delivery.Reliable); // no full header
        session.Host.Hub.Send(new PeerId(1), new ChatMessage { Text = new string('x', 100) }); // over NetMaxLength
        session.Pump();

        Assert.Equal(0, handled);
        Assert.Equal(4, client.Malformed.Count);
        Assert.All(client.Malformed, m => Assert.Equal(PeerId.Host, m.From));
    }

    [Fact]
    public void UnknownIdsAreReported()
    {
        using var session = new LoopbackSession(1);
        session.ConnectAll();

        session.Host.Hub.Send(new PeerId(1), new EmptyMessage());
        session.Pump();

        Assert.Equal([(PeerId.Host, EmptyMessage.MessageId)], session.Clients[0].Unhandled);
    }

    [Fact]
    public void DisposingASubscriptionStopsIt()
    {
        using var session = new LoopbackSession(1);
        session.ConnectAll();
        var count = 0;
        var subscription = session.Clients[0].Hub.On((PeerId _, in EmptyMessage _) => count++);

        session.Host.Hub.SendToAll(new EmptyMessage());
        session.Pump();
        subscription.Dispose();
        session.Host.Hub.SendToAll(new EmptyMessage());
        session.Pump();

        Assert.Equal(1, count);
    }

    [Fact]
    public void ClashingIdsThrowOnRegistration()
    {
        using var session = new LoopbackSession(0);
        session.Host.Hub.On((PeerId _, in ChatMessage _) => { });

        var error = Assert.Throws<InvalidOperationException>(() =>
            session.Host.Hub.On((PeerId _, in ClashesWithChat _) => { }));
        Assert.Contains("1001", error.Message);
    }

    [Fact]
    public void OversizedUnreliableMessagesWarn()
    {
        using var session = new LoopbackSession(1);
        session.ConnectAll();

        session.Host.Hub.SendToAll(new PositionMessage { Padding = new byte[100] });
        Assert.Empty(session.Host.Warnings);

        session.Host.Hub.SendToAll(new PositionMessage { Padding = new byte[MessageHub.MaxUnreliablePayloadBytes] });
        Assert.Single(session.Host.Warnings);
    }
}
