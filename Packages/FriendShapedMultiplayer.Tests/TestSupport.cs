using FriendShapedMultiplayer.Messages;
using FriendShapedMultiplayer.Transport;
using FriendShapedMultiplayer.Transport.Loopback;

namespace FriendShapedMultiplayer.Tests;

/// <summary>
///     A clock that only moves when told to, so latency tests are exact.
/// </summary>
public sealed class ManualTime : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        return _ticks;
    }

    public void Advance(TimeSpan amount)
    {
        _ticks += amount.Ticks;
    }
}

/// <summary>
///     A host and some clients on one loopback network, with every event recorded.
/// </summary>
public sealed class LoopbackSession : IDisposable
{
    public LoopbackSession(int clientCount, LoopbackSettings? settings = null, int maxClients = 7)
    {
        Time = new ManualTime();
        Network = new LoopbackNetwork((settings ?? new LoopbackSettings()) with { Time = Time });

        Host = new Peer(new LoopbackTransport(Network));
        Host.Transport.StartHost(new HostOptions { MaxClients = maxClients });

        for (var i = 0; i < clientCount; i++)
        {
            Clients.Add(new Peer(new LoopbackTransport(Network, $"client{i}")));
        }
    }

    public ManualTime Time { get; }
    public LoopbackNetwork Network { get; }
    public Peer Host { get; }
    public List<Peer> Clients { get; } = new();

    public IEnumerable<Peer> Everyone => Clients.Prepend(Host);

    public void Dispose()
    {
        foreach (var peer in Everyone)
        {
            peer.Dispose();
        }
    }

    public void ConnectAll()
    {
        foreach (var client in Clients)
        {
            client.Transport.Connect(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        }

        Pump();
    }

    /// <summary>
    ///     Polls everyone a few times, so replies to replies get delivered too.
    /// </summary>
    public void Pump(int rounds = 4)
    {
        for (var i = 0; i < rounds; i++)
        {
            foreach (var peer in Everyone)
            {
                peer.Transport.Poll();
            }
        }
    }

    public void Advance(TimeSpan amount)
    {
        Time.Advance(amount);
        Pump();
    }

    public sealed class Peer : IDisposable
    {
        public Peer(LoopbackTransport transport)
        {
            Transport = transport;
            Hub = new MessageHub(transport);
            transport.PeerConnected += peer => Events.Add($"connected {peer}");
            transport.PeerDisconnected += (peer, reason) => Events.Add($"disconnected {peer} {reason}");
            transport.PayloadReceived += (from, payload, _) => Payloads.Add((from, payload.ToArray()));
            Hub.MalformedMessage += (from, id, reason) => Malformed.Add((from, id, reason));
            Hub.UnhandledMessage += (from, id) => Unhandled.Add((from, id));
            Hub.Warning += message => Warnings.Add(message);
        }

        public LoopbackTransport Transport { get; }
        public MessageHub Hub { get; }
        public List<string> Events { get; } = new();
        public List<(PeerId From, byte[] Bytes)> Payloads { get; } = new();
        public List<(PeerId From, ushort Id, string Reason)> Malformed { get; } = new();
        public List<(PeerId From, ushort Id)> Unhandled { get; } = new();
        public List<string> Warnings { get; } = new();

        public void Dispose()
        {
            Hub.Dispose();
            Transport.Dispose();
        }
    }
}
