namespace SecretPlanGodot.Core;

/// <summary>
///     Turns the stream of small movements from a trackpad swipe into mouse wheel notches.
/// </summary>
public class SwipeToWheelConverter
{
    // This many gently shrinking movements in a row is coasting
    private const int SmoothMovementsForCoasting = 8;

    // Holds back notches once a run this long has started, so coasting can't slip a notch out before it's recognized
    private const int SmoothMovementsBeforeHolding = 2;

    // A coasting movement is at least this fraction of the one before. A finger often drops by more than that
    private const float SmoothestShrink = 0.7f;

    // A coasting run must shrink to below this fraction of where it started, so a perfectly steady swipe still counts
    private const float SmoothRunTotalShrink = 0.9f;

    // Slower swipes than this barely coast, and their movements are too coarse to judge
    private const float MinimumCoastingStartSize = 0.15f;

    // Godot delivers every movement twice, a fraction of a millisecond apart
    private const double RepeatSeconds = 0.002;

    // After a swipe's first notch, movement is ignored this long, so that a flick gives exactly one notch
    private const double FlickSeconds = 0.15;

    private readonly float _distancePerNotch;
    private readonly double _minimumSecondsBetweenNotches;
    private readonly double _pauseSeconds;
    private float _accumulatedDistance;
    private double _firstNotchTime = double.NegativeInfinity;
    private bool _isCoasting;
    private float _lastMovementSize;
    private double _lastMovementTime = double.NegativeInfinity;
    private double _lastNotchTime = double.NegativeInfinity;
    private int _previousDirection;
    private float? _referenceSize;
    private int _smoothRun;
    private float _smoothRunStartSize;
    private int _upwardMovements;

    /// <param name="distancePerNotch">How far to swipe for one notch, in pan gesture units</param>
    /// <param name="minimumSecondsBetweenNotches">Stops a hard flick from sending a burst of notches</param>
    /// <param name="pauseSeconds">A gap this long between movements starts a new swipe</param>
    public SwipeToWheelConverter(float distancePerNotch, double minimumSecondsBetweenNotches, double pauseSeconds)
    {
        _distancePerNotch = distancePerNotch;
        _minimumSecondsBetweenNotches = minimumSecondsBetweenNotches;
        _pauseSeconds = pauseSeconds;
    }

    /// <summary>
    ///     Returns the direction of the notch this movement completed: positive, negative, or 0 if it didn't complete one.
    /// </summary>
    /// <param name="distance">How far the swipe moved, the sign is the direction</param>
    /// <param name="currentTimeSeconds">Any clock that only moves forward</param>
    public int Move(float distance, double currentTimeSeconds)
    {
        var movementDirection = MathF.Sign(distance);
        var elapsedSeconds = currentTimeSeconds - _lastMovementTime;
        var hasPaused = elapsedSeconds > _pauseSeconds;
        var hasReversed = movementDirection * _previousDirection < 0;
        if (hasPaused || hasReversed)
        {
            StartNewSwipe();
        }

        _lastMovementTime = currentTimeSeconds;
        if (movementDirection != 0)
        {
            _previousDirection = movementDirection;
        }

        if (UpdateIsCoasting(MathF.Abs(distance), elapsedSeconds))
        {
            _accumulatedDistance = 0;
            return 0;
        }

        if (currentTimeSeconds - _firstNotchTime < FlickSeconds)
        {
            // A flick is over by now, so dropping this movement makes a flick give exactly one notch
            _accumulatedDistance = 0;
            return 0;
        }

        _accumulatedDistance += distance;

        if (MathF.Abs(_accumulatedDistance) < _distancePerNotch)
        {
            return 0;
        }

        var direction = MathF.Sign(_accumulatedDistance);
        var isTooSoon = currentTimeSeconds - _lastNotchTime < _minimumSecondsBetweenNotches;
        if (isTooSoon || MightBeStartingToCoast())
        {
            // Hold on to one notch at most, so the extra distance doesn't keep scrolling after the swipe ends
            _accumulatedDistance = direction * _distancePerNotch;
            return 0;
        }

        _lastNotchTime = currentTimeSeconds;
        if (double.IsNegativeInfinity(_firstNotchTime))
        {
            _firstNotchTime = currentTimeSeconds;
        }

        _accumulatedDistance %= _distancePerNotch;
        return direction;
    }

    private void StartNewSwipe()
    {
        _accumulatedDistance = 0;
        _firstNotchTime = double.NegativeInfinity;
        _isCoasting = false;
        _referenceSize = null;
        _smoothRun = 0;
        _smoothRunStartSize = 0;
        _upwardMovements = 0;
        _lastMovementSize = 0;
    }

    private bool MightBeStartingToCoast()
    {
        return _smoothRun >= SmoothMovementsBeforeHolding && _smoothRunStartSize >= MinimumCoastingStartSize &&
               _referenceSize < _smoothRunStartSize;
    }

    /// <summary>
    ///     macOS keeps sending movements after the fingers lift, and nothing marks them, so we have to recognize them.
    ///     A finger's movements jump up and down by half or more, but coasting shrinks smoothly, each movement a little
    ///     smaller than the last. Once coasting, the swipe stays coasting until it ends or the finger pushes again.
    /// </summary>
    private bool UpdateIsCoasting(float movementSize, double elapsedSeconds)
    {
        if (movementSize == 0)
        {
            return _isCoasting;
        }

        // ReSharper disable once CompareOfFloatsByEqualityOperator
        var isRepeat = movementSize == _lastMovementSize && elapsedSeconds < RepeatSeconds;
        _lastMovementSize = movementSize;
        if (isRepeat)
        {
            return _isCoasting;
        }

        if (_referenceSize is not { } referenceSize)
        {
            _referenceSize = movementSize;
            return _isCoasting;
        }

        if (movementSize > referenceSize)
        {
            // macOS sometimes merges two coasting movements into one, so one bigger movement is ignored. Two is a push
            _upwardMovements++;
            if (_upwardMovements >= 2)
            {
                _isCoasting = false;
                _smoothRun = 0;
                _referenceSize = movementSize;
                _upwardMovements = 0;
            }

            return _isCoasting;
        }

        _upwardMovements = 0;
        if (movementSize >= referenceSize * SmoothestShrink)
        {
            if (_smoothRun == 0)
            {
                _smoothRunStartSize = referenceSize;
            }

            _smoothRun++;
        }
        else
        {
            _smoothRun = 0;
        }

        _referenceSize = movementSize;
        if (_smoothRun >= SmoothMovementsForCoasting && _smoothRunStartSize >= MinimumCoastingStartSize &&
            movementSize < _smoothRunStartSize * SmoothRunTotalShrink)
        {
            _isCoasting = true;
        }

        return _isCoasting;
    }
}
