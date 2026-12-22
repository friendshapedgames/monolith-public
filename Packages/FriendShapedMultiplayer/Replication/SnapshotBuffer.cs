namespace FriendShapedMultiplayer.Replication;

/// <summary>
///     Recent states of one body, stamped with the session clock, for drawing it a little in the past: always between
///     two known states rather than guessing ahead.
/// </summary>
public sealed class SnapshotBuffer
{
    private readonly List<(double Time, BodyState State)> _samples = new();

    /// <param name="retention">How much history to keep, in seconds. Must cover the interpolation delay.</param>
    /// <param name="maxExtrapolation">How far past the newest state to keep moving it along its velocity, in seconds.</param>
    public SnapshotBuffer(double retention = 1.0, double maxExtrapolation = 0.25)
    {
        Retention = retention;
        MaxExtrapolation = maxExtrapolation;
    }

    public double Retention { get; }
    public double MaxExtrapolation { get; }

    public int Count => _samples.Count;

    public double? NewestTime => _samples.Count > 0 ? _samples[^1].Time : null;

    /// <summary>
    ///     Adds a state. Ones older than the newest are dropped (they arrived out of order and are already stale), as
    ///     are duplicates of the newest time.
    /// </summary>
    /// <returns>False if it was dropped.</returns>
    /// <param name="time">Session time the state was true at.</param>
    /// <param name="state">The state.</param>
    public bool Add(double time, BodyState state)
    {
        if (_samples.Count > 0 && time <= _samples[^1].Time)
        {
            return false;
        }

        _samples.Add((time, state));

        // Keep one sample older than the window so there's always something to interpolate from
        var cutoff = time - Retention;
        var removable = 0;
        while (removable < _samples.Count - 2 && _samples[removable + 1].Time < cutoff)
        {
            removable++;
        }

        _samples.RemoveRange(0, removable);
        return true;
    }

    public void Clear()
    {
        _samples.Clear();
    }

    /// <summary>
    ///     The body's state at <paramref name="time" />: interpolated between the states either side (position follows a
    ///     curve that matches both velocities), extrapolated a little past the newest, or the oldest/newest when outside
    ///     that.
    /// </summary>
    /// <returns>Null if the buffer is empty.</returns>
    public BodyState? Sample(double time)
    {
        if (_samples.Count == 0)
        {
            return null;
        }

        var first = _samples[0];
        if (time <= first.Time)
        {
            return first.State;
        }

        var last = _samples[^1];
        if (time >= last.Time)
        {
            return Extrapolate(last.State, Math.Min(time - last.Time, MaxExtrapolation));
        }

        // Newest first: we nearly always sample near the end
        var index = _samples.Count - 2;
        while (_samples[index].Time > time)
        {
            index--;
        }

        var (t0, a) = _samples[index];
        var (t1, b) = _samples[index + 1];
        return Interpolate(a, b, (float)(t1 - t0), (float)((time - t0) / (t1 - t0)));
    }

    /// <summary>
    ///     Moves a state on along its velocities (no gravity or collisions), as it would be <paramref name="seconds" />
    ///     later.
    /// </summary>
    internal static BodyState Extrapolate(BodyState state, double seconds)
    {
        if (state.Sleeping || seconds <= 0)
        {
            return state;
        }

        var dt = (float)seconds;
        var position = state.Position + state.LinearVelocity * dt;

        var spin = state.AngularVelocity;
        var angle = spin.Length * dt;
        var rotation = angle > 1e-6f
            ? (Quat.FromAxisAngle(spin * (1 / spin.Length), angle) * state.Rotation).Normalized()
            : state.Rotation;

        return state with { Position = position, Rotation = rotation };
    }

    /// <summary>
    ///     Cubic Hermite for position, so the path leaves <paramref name="a" /> at its velocity and arrives at
    ///     <paramref name="b" /> at its velocity: no kinks at each snapshot, and arcs (a thrown box) stay arcs. Rotation
    ///     uses slerp; velocities are blended linearly.
    /// </summary>
    private static BodyState Interpolate(BodyState a, BodyState b, float duration, float t)
    {
        var t2 = t * t;
        var t3 = t2 * t;
        var h00 = 2 * t3 - 3 * t2 + 1;
        var h10 = t3 - 2 * t2 + t;
        var h01 = -2 * t3 + 3 * t2;
        var h11 = t3 - t2;

        // A body waking up or falling asleep has a meaningless velocity on one side; a straight line avoids overshoot
        var position = a.Sleeping || b.Sleeping
            ? Vec3.Lerp(a.Position, b.Position, t)
            : a.Position * h00 + a.LinearVelocity * (h10 * duration) + b.Position * h01 +
              b.LinearVelocity * (h11 * duration);

        return new BodyState(
            position,
            Quat.Slerp(a.Rotation, b.Rotation, t),
            Vec3.Lerp(a.LinearVelocity, b.LinearVelocity, t),
            Vec3.Lerp(a.AngularVelocity, b.AngularVelocity, t),
            t >= 1 ? b.Sleeping : a.Sleeping && b.Sleeping);
    }
}
