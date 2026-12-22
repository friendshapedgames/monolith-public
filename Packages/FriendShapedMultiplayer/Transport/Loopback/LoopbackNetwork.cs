namespace FriendShapedMultiplayer.Transport.Loopback;

public sealed record LoopbackSettings
{
    /// <summary>
    ///     One-way delay for every payload and connection event. A connect takes two of these to finish on the client.
    /// </summary>
    public TimeSpan Latency { get; init; } = TimeSpan.Zero;

    /// <summary>
    ///     Chance (0 to 1) that an unreliable payload is dropped. Reliable payloads are never dropped.
    /// </summary>
    public double UnreliableLossRate { get; init; }

    /// <summary>
    ///     Seed for the loss roll, so a lossy test fails the same way every run.
    /// </summary>
    public int Seed { get; init; } = 1;

    /// <summary>
    ///     Clock that latency is measured against. Tests pass a manual clock to step time.
    /// </summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
///     An in-memory "internet" shared by every <see cref="LoopbackTransport" /> in a process. Hosts register under a
///     name, and clients connect to that name.
/// </summary>
public sealed class LoopbackNetwork
{
    private readonly Dictionary<string, LoopbackTransport> _hosts = new();
    private readonly long _latencyTimestampTicks;
    private readonly Random _random;
    private long _nextConnectionId = 1;

    public LoopbackNetwork(LoopbackSettings? settings = null)
    {
        Settings = settings ?? new LoopbackSettings();
        _random = new Random(Settings.Seed);
        _latencyTimestampTicks =
            (long)(Settings.Latency.TotalSeconds * Settings.Time.TimestampFrequency);
    }

    public LoopbackSettings Settings { get; }

    internal long Now => Settings.Time.GetTimestamp();

    internal long DeliveryTime(int hops)
    {
        return Now + _latencyTimestampTicks * hops;
    }

    /// <summary>
    ///     Unique per connection attempt, so events from a closed connection can't be mistaken for a newer one between
    ///     the same two peers.
    /// </summary>
    internal long NewConnectionId()
    {
        return _nextConnectionId++;
    }

    internal bool RollUnreliableLoss()
    {
        return Settings.UnreliableLossRate > 0 && _random.NextDouble() < Settings.UnreliableLossRate;
    }

    internal void RegisterHost(string name, LoopbackTransport host)
    {
        if (!_hosts.TryAdd(name, host))
        {
            throw new InvalidOperationException($"A loopback host named '{name}' is already running");
        }
    }

    internal void UnregisterHost(string name, LoopbackTransport host)
    {
        if (_hosts.TryGetValue(name, out var existing) && existing == host)
        {
            _hosts.Remove(name);
        }
    }

    internal LoopbackTransport? FindHost(string name)
    {
        return _hosts.GetValueOrDefault(name);
    }
}

/// <summary>
///     Connect to the loopback host registered under <paramref name="HostName" />.
/// </summary>
public sealed record LoopbackTarget(string HostName) : ConnectTarget;
