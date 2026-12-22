using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;
using FriendShapedMultiplayer.Transport.Loopback;

namespace FriendShapedMultiplayer.Tests;

public class SimulatedConditionsTests
{
    private static readonly TimeSpan _step = TimeSpan.FromMilliseconds(5);

    [Fact]
    public void LatencyDelaysBothDirections()
    {
        var conditions = new NetworkConditions { Latency = TimeSpan.FromMilliseconds(100) };
        var (time, host, client) = Connect(conditions);

        host.Transport.Send(new PeerId(1), [1], Delivery.Reliable);
        Advance(time, TimeSpan.FromMilliseconds(95), host, client);
        Assert.Empty(client.Payloads);
        Advance(time, TimeSpan.FromMilliseconds(10), host, client);
        Assert.Single(client.Payloads);

        client.Transport.Send(PeerId.Host, [2], Delivery.Reliable);
        Advance(time, TimeSpan.FromMilliseconds(95), host, client);
        Assert.Empty(host.Payloads);
        Advance(time, TimeSpan.FromMilliseconds(10), host, client);
        Assert.Single(host.Payloads);
    }

    [Fact]
    public void JitterNeverReordersReliableMessages()
    {
        var conditions = new NetworkConditions
        {
            Latency = TimeSpan.FromMilliseconds(50), Jitter = TimeSpan.FromMilliseconds(80)
        };
        var (time, host, client) = Connect(conditions);

        for (byte i = 0; i < 50; i++)
        {
            client.Transport.Send(PeerId.Host, [i], Delivery.Reliable);
            Advance(time, TimeSpan.FromMilliseconds(5), host, client);
        }

        Advance(time, TimeSpan.FromMilliseconds(300), host, client);
        Assert.Equal(Enumerable.Range(0, 50).Select(i => (byte)i), host.Payloads.Select(p => p.Bytes[0]));
    }

    [Fact]
    public void LossOnlyDropsUnreliableMessages()
    {
        var conditions = new NetworkConditions { PacketLoss = 1 };
        var (time, host, client) = Connect(conditions);

        client.Transport.Send(PeerId.Host, [1], Delivery.Unreliable);
        client.Transport.Send(PeerId.Host, [2], Delivery.Reliable);
        Advance(time, TimeSpan.FromMilliseconds(20), host, client);

        Assert.Equal([2], host.Payloads.Select(p => p.Bytes[0]));
    }

    [Fact]
    public void ConditionsCanChangeMidSession()
    {
        var conditions = new NetworkConditions();
        var (time, host, client) = Connect(conditions);

        conditions.Latency = TimeSpan.FromMilliseconds(200);
        host.Transport.Send(new PeerId(1), [1], Delivery.Reliable);
        Advance(time, TimeSpan.FromMilliseconds(100), host, client);
        Assert.Empty(client.Payloads);
        Advance(time, TimeSpan.FromMilliseconds(150), host, client);
        Assert.Single(client.Payloads);
    }

    [Fact]
    public void SessionMeasuresTheAddedRoundTrip()
    {
        var conditions = new NetworkConditions { Latency = TimeSpan.FromMilliseconds(75) };
        using var harness = new SessionHarness();
        var transport = new SimulatedConditionsTransport(new LoopbackTransport(harness.Network, "laggy"), conditions,
            harness.Time);
        using var laggy = new NetSession(transport,
            new LocalIdentity(new PlatformUserId(Platform.Direct, 99), "Laggy"), harness.Options, time: harness.Time);
        laggy.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));

        for (var i = 0; i < 600; i++)
        {
            harness.Time.Advance(_step);
            harness.Pump(1);
            laggy.Poll();
        }

        Assert.Equal(SessionState.Joined, laggy.State);
        Assert.InRange(laggy.GetRoundTripTime(PeerId.Host)!.Value.TotalMilliseconds, 148, 165);
        Assert.InRange(harness.Host.Session.GetRoundTripTime(laggy.LocalPeer!.Value)!.Value.TotalMilliseconds, 148,
            165);
    }

    private static (ManualTime Time, Peer Host, Peer Client) Connect(NetworkConditions clientConditions)
    {
        var time = new ManualTime();
        var network = new LoopbackNetwork(new LoopbackSettings { Time = time });
        var host = new Peer(new LoopbackTransport(network));
        host.Transport.StartHost(new HostOptions());
        var client = new Peer(new SimulatedConditionsTransport(new LoopbackTransport(network, "client"),
            clientConditions, time));
        client.Transport.Connect(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        Advance(time, TimeSpan.FromSeconds(1), host, client);
        Assert.Contains(PeerId.Host, client.Transport.ConnectedPeers);
        return (time, host, client);
    }

    private static void Advance(ManualTime time, TimeSpan duration, params Peer[] peers)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += _step)
        {
            time.Advance(_step);
            foreach (var peer in peers)
            {
                peer.Transport.Poll();
            }
        }
    }

    private sealed class Peer
    {
        public Peer(ITransport transport)
        {
            Transport = transport;
            transport.PayloadReceived += (from, payload, _) => Payloads.Add((from, payload.ToArray()));
        }

        public ITransport Transport { get; }
        public List<(PeerId From, byte[] Bytes)> Payloads { get; } = new();
    }
}
