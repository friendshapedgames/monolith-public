using ExTween.Core;

namespace ExTween.Tweens;

/// <summary>
///     Wraps a <see cref="SequenceTween" /> so callers can await its completion.
///     Clearing the sequence also releases anyone awaiting it.
/// </summary>
public class AwaitableSequenceTween : ITween
{
    private readonly SequenceTween _sequence = new();
    private TaskCompletionSource? _completion;

    public ITweenDuration TotalDuration => _sequence.TotalDuration;

    public float Update(float dt)
    {
        var overflow = _sequence.Update(dt);
        if (_sequence.IsDone())
        {
            ReleaseWaiters();
        }

        return overflow;
    }

    public bool IsDone()
    {
        return _sequence.IsDone();
    }

    public void Reset()
    {
        _sequence.Reset();
    }

    public void JumpTo(float time)
    {
        _sequence.JumpTo(time);
        if (_sequence.IsDone())
        {
            ReleaseWaiters();
        }
    }

    public void SkipToEnd()
    {
        _sequence.SkipToEnd();
        ReleaseWaiters();
    }

    public AwaitableSequenceTween Add(ITween tween)
    {
        _sequence.Add(tween);
        return this;
    }

    public void UpdateAndClearIfDone(float dt)
    {
        Update(dt);
        if (IsDone())
        {
            Clear();
        }
    }

    public void Clear()
    {
        _sequence.Clear();
        ReleaseWaiters();
    }

    /// <summary>
    ///     Returns a task that completes when the sequence finishes or is cleared.
    /// </summary>
    public Task WaitUntilDone()
    {
        if (_sequence.IsDone())
        {
            return Task.CompletedTask;
        }

        // RunContinuationsAsynchronously so awaiting code resumes after UpdateAndClearIfDone returns,
        // rather than re-entrantly inside it (where it might mutate this sequence mid-update)
        _completion ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _completion.Task;
    }

    private void ReleaseWaiters()
    {
        var completion = _completion;
        _completion = null;
        completion?.TrySetResult();
    }
}