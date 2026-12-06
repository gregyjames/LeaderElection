using Microsoft.Extensions.Time.Testing;

namespace LeaderElection.Tests;

/// <summary>
/// A <see cref="FakeTimeProvider"/> that tracks active timers and notifies waiters
/// when a new timer is created, allowing deterministic time advancement without
/// fixed <see cref="Task.Delay(int)"/> sleeps.
/// </summary>
internal sealed class TrackingFakeTimeProvider : FakeTimeProvider
{
    private readonly Lock _lock = new();
    private readonly HashSet<TrackedTimer> _activeTimers = [];
    private int _timerCreatedCount;
    private TaskCompletionSource _timerCreatedTcs = CreateTcs();

    public int TimerCreatedCount
    {
        get
        {
            lock (_lock)
            {
                return _timerCreatedCount;
            }
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        TrackedTimer? tracked = null;
        var inner = base.CreateTimer(
            s =>
            {
                if (period == Timeout.InfiniteTimeSpan && tracked != null)
                {
                    lock (_lock)
                    {
                        tracked.FireAt = null;
                        _activeTimers.Remove(tracked);
                    }
                }
                callback(s);
            },
            state,
            dueTime,
            period
        );
        tracked = new TrackedTimer(this, inner, GetFireAt(dueTime));

        lock (_lock)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                _activeTimers.Add(tracked);
            }
            _timerCreatedCount++;
            _timerCreatedTcs.TrySetResult();
            _timerCreatedTcs = CreateTcs();
        }

        return tracked;
    }

    public async Task WaitForTimerCreatedAsync(int minCount, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        while (true)
        {
            Task waitTask;
            lock (_lock)
            {
                if (_timerCreatedCount >= minCount)
                {
                    return;
                }
                waitTask = _timerCreatedTcs.Task;
            }

            await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
    }

    public async Task AdvanceAndWaitAsync(
        TimeSpan timeSpan,
        CancellationToken cancellationToken,
        bool waitForNextTimer = true
    )
    {
        if (TimerCreatedCount == 0)
        {
            await WaitForTimerCreatedAsync(1, cancellationToken).ConfigureAwait(false);
        }

        int beforeCount;
        bool willFire;
        var targetTime = GetUtcNow() + timeSpan;

        lock (_lock)
        {
            beforeCount = _timerCreatedCount;
            willFire =
                timeSpan > TimeSpan.Zero
                && _activeTimers.Any(t => t.FireAt.HasValue && t.FireAt.Value <= targetTime);
        }

        Advance(timeSpan);

        if (willFire && waitForNextTimer)
        {
            await WaitForTimerCreatedAsync(beforeCount + 1, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private DateTimeOffset? GetFireAt(TimeSpan dueTime) =>
        dueTime == Timeout.InfiniteTimeSpan ? null : GetUtcNow() + dueTime;

    private void UpdateTimer(TrackedTimer timer, TimeSpan dueTime)
    {
        lock (_lock)
        {
            timer.FireAt = GetFireAt(dueTime);
            if (timer.FireAt.HasValue)
            {
                _activeTimers.Add(timer);
            }
            else
            {
                _activeTimers.Remove(timer);
            }
        }
    }

    private void RemoveTimer(TrackedTimer timer)
    {
        lock (_lock)
        {
            _activeTimers.Remove(timer);
        }
    }

    private static TaskCompletionSource CreateTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class TrackedTimer(
        TrackingFakeTimeProvider owner,
        ITimer inner,
        DateTimeOffset? fireAt
    ) : ITimer
    {
        public DateTimeOffset? FireAt { get; set; } = fireAt;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var changed = inner.Change(dueTime, period);
            if (changed)
            {
                owner.UpdateTimer(this, dueTime);
            }
            return changed;
        }

        public void Dispose()
        {
            owner.RemoveTimer(this);
            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            owner.RemoveTimer(this);
            return inner.DisposeAsync();
        }
    }
}
