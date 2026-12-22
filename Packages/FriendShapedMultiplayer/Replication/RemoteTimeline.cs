namespace FriendShapedMultiplayer.Replication;

/// <summary>
///     How far in the past to draw what each player sends: their pose, and any body they're holding. Share one between
///     a <see cref="PlayerPoseReplicator" /> and a <see cref="BodyReplicator" /> so a player and what they carry are
///     drawn at the same moment, and the carried thing stays in their hands.
/// </summary>
/// <remarks>
///     <para>
///         Everything is stamped with the session time it was true at, so data from one origin (the player who
///         produced it) lines up no matter which way it travelled. The lag for an origin is how old its data is on
///         arrival: one hop from the host, two for players relayed through it.
///     </para>
///     <para>
///         The lag in use changes gradually: a jump would move the drawing time with it, snapping the player backwards
///         (or forwards) in time. Instead their motion plays a little slower or faster for a moment.
///     </para>
/// </remarks>
public sealed class RemoteTimeline
{
    private readonly double _maxLagChangePerSecond;
    private readonly Dictionary<PeerId, Source> _sources = new();

    /// <param name="maxLagChangePerSecond">
    ///     How fast the lag in use may follow a change, in seconds per second. 0.1 plays others at 90-110% speed while
    ///     it catches up.
    /// </param>
    public RemoteTimeline(double maxLagChangePerSecond = 0.1)
    {
        _maxLagChangePerSecond = maxLagChangePerSecond;
    }

    /// <summary>
    ///     Something from <paramref name="origin" /> arrived. Call for each fresh piece of data (not for reliable
    ///     resends, whose age says nothing about the connection).
    /// </summary>
    /// <param name="origin">The player who produced it.</param>
    /// <param name="sentAt">The session time it was stamped with.</param>
    /// <param name="now">The session time now.</param>
    public void Observe(PeerId origin, double sentAt, double now)
    {
        var lag = Math.Max(0, now - sentAt);
        if (!_sources.TryGetValue(origin, out var source))
        {
            _sources[origin] = new Source { Lag = lag, TargetLag = lag, LastAdvancedAt = now };
            return;
        }

        // Rises at once (so we soon stop running out of data to draw) and falls slowly (so one lucky packet doesn't
        // pull it down); the lag in use follows in Advance
        source.TargetLag = lag > source.TargetLag ? lag : source.TargetLag + (lag - source.TargetLag) * 0.05;
    }

    /// <summary>
    ///     Moves each origin's lag toward what its data is arriving with. Call every tick; calling more than once at the
    ///     same time is harmless.
    /// </summary>
    /// <param name="now">The session time now.</param>
    public void Advance(double now)
    {
        foreach (var source in _sources.Values)
        {
            // The session clock can step back slightly when it resyncs
            var elapsed = Math.Max(0, now - source.LastAdvancedAt);
            source.LastAdvancedAt = now;

            var step = _maxLagChangePerSecond * elapsed;
            source.Lag += Math.Clamp(source.TargetLag - source.Lag, -step, step);
        }
    }

    /// <summary>
    ///     How far behind to draw <paramref name="origin" />'s data, beyond the interpolation delay. Null until
    ///     something has arrived from them.
    /// </summary>
    public double? GetLag(PeerId origin)
    {
        return _sources.TryGetValue(origin, out var source) ? source.Lag : null;
    }

    /// <summary>
    ///     They left; anything that arrives from them later starts fresh.
    /// </summary>
    public void Forget(PeerId origin)
    {
        _sources.Remove(origin);
    }

    public void Clear()
    {
        _sources.Clear();
    }

    private sealed class Source
    {
        public double Lag { get; set; }
        public double TargetLag { get; set; }
        public double LastAdvancedAt { get; set; }
    }
}
