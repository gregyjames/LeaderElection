using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LeaderElection;

/// <summary>
/// A thread-safe abstract implementation of the <see cref="ILeaderElection"/> interface that
/// manages the leader loop, leadership status, and event notifications.
/// <para/>
/// Derived classes are responsible for implementing the specific logic to acquire, renew,
/// and release leadership by implementing the abstract methods
/// <see cref="TryAcquireLeadershipInternalAsync"/>, <see cref="RenewLeadershipInternalAsync"/>,
/// and <see cref="ReleaseLeadershipAsync"/>.
/// </summary>
/// <typeparam name="TSettings">The settings used by the derived implementation.</typeparam>
public abstract partial class LeaderElectionBase<TSettings> : ILeaderElection
    where TSettings : LeaderElectionSettingsBase
{
    // We use an int for the disposed flag since Interlocked doesn't support bool.
    // 0 = not disposed, 1 = disposed.
    private int _disposedValue;

    // A random number generator used for applying jitter to retry intervals.
    // Must return a value in the range [0.0, 1.0).
    private readonly Func<double> _getRandomDouble;

    // Semaphore to protect access to the leader loop and related state.
    private readonly SemaphoreSlim _leaderLoopSemaphore = new(1, 1);
    private Task? _leaderLoopTask;
    private CancellationTokenSource? _leaderLoopTaskCTS;
    private CancellationTokenSource? _delayInterruptCTS;
    private bool _isLeader;
    private long _lastLeadershipRenewalTicks;

    /// <summary>
    /// The configuration settings for this leader election instance.
    /// </summary>
    [SuppressMessage("Design", "CA1051", Justification = "Field readonly to derived types")]
    protected readonly TSettings _settings;

    /// <summary>
    /// The logger used by this leader election instance.
    /// </summary>
    [SuppressMessage("Design", "CA1051", Justification = "Field readonly to derived types")]
    protected readonly ILogger _logger;

    /// <summary>
    /// The time provider used for delays and timestamps.
    /// </summary>
    [SuppressMessage("Design", "CA1051", Justification = "Field readonly to derived types")]
    protected readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="LeaderElectionBase{TSettings}"/> class.
    /// </summary>
    /// <param name="settings">The leader election settings.</param>
    /// <param name="logger">Optional logger instance.</param>
    /// <param name="timeProvider">Optional time provider.</param>
    /// <param name="getRandomDouble">Optional random double generator in [0.0, 1.0) for retry jitter.</param>
    protected LeaderElectionBase(
        TSettings settings,
        ILogger? logger = null,
        TimeProvider? timeProvider = null,
        Func<double>? getRandomDouble = null
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;

#pragma warning disable CA5394 // We do not need a cryptographically secure RNG
#if NET6_0_OR_GREATER
        _getRandomDouble = getRandomDouble ?? Random.Shared.NextDouble;
#else
        if (getRandomDouble == null)
        {
            var random = new Random(Guid.NewGuid().GetHashCode());
            getRandomDouble = () =>
            {
                lock (random)
                {
                    return random.NextDouble();
                }
            };
        }
        _getRandomDouble = getRandomDouble;
#endif
#pragma warning restore CA5394 // Do not use insecure randomness
    }

    /// <inheritdoc />
    public event EventHandler<LeadershipChangedEventArgs>? LeadershipChanged;

    /// <inheritdoc />
    public event EventHandler<LeadershipExceptionEventArgs>? ErrorOccurred;

    /// <inheritdoc />
    public bool LeaderLoopRunning => Volatile.Read(ref _leaderLoopTask)?.IsCompleted is false;

    /// <inheritdoc />
    public bool IsLeader => Volatile.Read(ref _isLeader);

    /// <inheritdoc />
    public DateTime LastLeadershipRenewal =>
        IsLeader
            ? new DateTime(Interlocked.Read(ref _lastLeadershipRenewalTicks), DateTimeKind.Utc)
            : DateTime.MinValue;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (LeaderLoopRunning)
        {
            LogLeaderElectionIsAlreadyRunning(_settings.InstanceId);
            return;
        }

        CancellationTokenSource? cts = null;
        await AcquireLeaderLoopSemaphoreAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (LeaderLoopRunning)
            {
                LogLeaderElectionIsAlreadyRunning(_settings.InstanceId);
                return;
            }

            LogStartingLeaderElection(_settings.InstanceId);

            // Important: DO NOT link the Leader Loop Task to the provided cancellation
            // token since we need to control the lifetime of this task independently of
            // external cancellation requests. There is also no reason to think that the
            // provided cancellation token is long-lived -- it could be tied to a short-
            // lived API call, for example.
            // The user must call StopAsync() (or DisposeAsync()) to stop the leader loop.
            cts = new CancellationTokenSource();
            var task = RunLeaderLoopAsync(cts.Token);

            // success
            _leaderLoopTaskCTS = cts;
            Volatile.Write(ref _leaderLoopTask, task);
            cts = null; // ownership transferred
        }
        finally
        {
            ReleaseLeaderLoopSemaphore();
            cts?.Dispose();
        }
    }

    /// <inheritdoc />
    public virtual Task StopAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return InternalStopAsync(true, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> TryAcquireLeadershipAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // Fast checks before acquiring the semaphore to avoid unnecessary waits
        if (!LeaderLoopRunning)
        {
            throw new InvalidOperationException(
                "Leader loop must be running to acquire leadership"
            );
        }

        if (IsLeader)
        {
            return true; // Already the leader
        }

        var isLeader = await AcquireLeaderLoopSemaphoreAsync(cancellationToken)
            .ConfigureAwait(false);
        var acquiredLeadership = false;
        Exception? exceptionInfo = null;
        try
        {
            if (!LeaderLoopRunning)
            {
                throw new InvalidOperationException(
                    "Leader loop must be running to acquire leadership"
                );
            }

            if (isLeader)
            {
                return true; // Already the leader
            }

            if (!await TryAcquireLeadershipInternalAsync(cancellationToken).ConfigureAwait(false))
            {
                LogFailedToAcquireLeadership(_settings.InstanceId);
                return false;
            }

            // Successfully acquired leadership
            isLeader = true;
            acquiredLeadership = true;
            LogLeadershipAcquired(_settings.InstanceId);
        }
        catch (Exception ex)
        {
            // don't throw since this is a "try" method
            LogErrorAcquiringLeadership(ex, _settings.InstanceId);
            exceptionInfo = ex; // capture for event raising after releasing semaphore
        }
        finally
        {
            SetLeaderStatus(isLeader, acquiredLeadership);
            ReleaseLeaderLoopSemaphore();
        }

        if (acquiredLeadership)
        {
            WakeLeaderLoop();
        }

        // Fire events outside of the lock to avoid potential deadlocks
        // if event handlers interact with the leader election instance
        NotifyLeadershipStatus(false, isLeader, exceptionInfo);
        return isLeader;
    }

    /// <inheritdoc />
    public async Task<bool> RunTaskIfLeaderAsync(
        Func<CancellationToken, Task> leaderTask,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(leaderTask);
        ThrowIfDisposed();

        if (!IsLeader)
        {
            return false;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        void onLeadershipChange(object? _, LeadershipChangedEventArgs e)
        {
            if (!e.IsLeader)
            {
                cts.Cancel();
            }
        }

        LeadershipChanged += onLeadershipChange;

        // check again now that we have subscribed to the event...
        if (!IsLeader)
        {
            LeadershipChanged -= onLeadershipChange;
            cts.Dispose();
            return false;
        }

        await ExecTaskAndCleanupAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        return true;

        // Helper task to guarantee cleanup happens when the leader task completes,
        // not necessarily when the function ends.
        async Task ExecTaskAndCleanupAsync()
        {
            try
            {
                await leaderTask(cts.Token).ConfigureAwait(false);
            }
            finally
            {
                LeadershipChanged -= onLeadershipChange;
                cts.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public Task<bool> RunTaskIfLeaderAsync(
        Action<CancellationToken> leaderAction,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(leaderAction);
        return RunTaskIfLeaderAsync(
            ct =>
            {
                leaderAction(ct);
                return Task.CompletedTask;
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Tries to acquire leadership. Implementations should return true if leadership was
    /// successfully acquired, or false if leadership could not be acquired (e.g. another
    /// instance holds the leadership).
    /// <para/>
    /// If an unexpected error occurs, implementations should abandon leadership in their
    /// internal state and throw an exception. The leader loop will catch the exception,
    /// log it, and attempt to reacquire leadership on the next iteration. This is a safety
    /// measure to avoid a situation where an instance thinks it is the leader when it is not.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>true if leadership was successfully acquired; otherwise, false.</returns>
    protected abstract Task<bool> TryAcquireLeadershipInternalAsync(
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Tries to renew leadership. Implementations should return true if leadership was
    /// successfully renewed, or false if leadership was lost (e.g. due to a connectivity
    /// issue with the underlying store). If leadership is lost, the leader loop will attempt
    /// to reacquire leadership on the next iteration.
    /// <para/>
    /// If an unexpected error occurs, implementations should abandon leadership in their
    /// internal state and throw an exception. The leader loop will catch the exception,
    /// log it, and attempt to reacquire leadership on the next iteration. This is a safety
    /// measure to avoid a situation where an instance thinks it is the leader when it is not.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>true if leadership was successfully renewed; otherwise, false.</returns>
    protected abstract Task<bool> RenewLeadershipInternalAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Releases leadership. This will be called when StopAsync() is called while the instance
    /// is the leader. Implementations should perform any necessary cleanup to release
    /// leadership (e.g. delete leader key from the store).
    /// <para/>
    /// If an unexpected error occurs, implementations should abandon leadership in their
    /// internal state and throw an exception. The leader loop will catch the exception and
    /// log it. This is a safety measure to avoid a situation where an instance thinks it is
    /// the leader when it is not.
    /// </summary>
    protected abstract Task ReleaseLeadershipAsync();

    /// <summary>
    /// This function is called when leadership is abandoned due to ungraceful shutdown.
    /// Implementations should perform any necessary cleanup to abandon leadership and reset
    /// internal state.
    /// <para/>
    /// This will be called instead of <see cref="ReleaseLeadershipAsync"/> when StopAsync()
    /// is called with <see cref="LeaderElectionSettingsBase.EnableGracefulShutdown"/> set to false.
    /// <para/>
    /// If an unexpected error occurs, implementations should log it but swallow the exception
    /// to avoid throwing from a shutdown path.
    /// </summary>
    protected abstract ValueTask ResetLeadershipAsync();

    /// <summary>
    /// Thread-safe function to allow implementations to trigger a leadership loss from within
    /// their internal logic. This will abandon leadership internally by calling <see cref="ResetLeadershipAsync"/>.
    /// It will also fire the <see cref="LeadershipChanged"/> event if appropriate.
    /// <para/>
    /// Implementations should call this function when they detect that leadership has been
    /// lost unexpectedly (e.g. connectivity issue with the underlying store).
    /// </summary>
    protected Task OnLeadershipLostAsync() => OnLeadershipLostAsync(null);

    /// <summary>
    /// Thread-safe function to allow implementations to trigger a leadership loss from within
    /// their internal logic when <paramref name="shouldReset"/> returns <see langword="true"/>
    /// (checked while holding the leader loop semaphore).
    /// </summary>
    protected async Task OnLeadershipLostAsync(Func<bool>? shouldReset)
    {
        // just return if we're already disposed
        if (Volatile.Read(ref _disposedValue) != 0)
        {
            return;
        }

        bool isLeader;
        try
        {
            isLeader = await AcquireLeaderLoopSemaphoreAsync(CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var wasLeader = isLeader;
        var didReset = false;
        try
        {
            if (shouldReset != null && !shouldReset())
            {
                return;
            }

            didReset = true;
            if (isLeader)
            {
                isLeader = false;
                LogLeadershipLost(_settings.InstanceId);
            }

            await ResetLeadershipAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Log any exceptions but swallow them to avoid throwing from an unexpected leadership loss
            LogUnexpectedErrorInLeaderElection(ex, _settings.InstanceId);
        }
        finally
        {
            if (didReset)
            {
                SetLeaderStatus(isLeader);
            }
            try
            {
                ReleaseLeaderLoopSemaphore();
            }
            catch (ObjectDisposedException)
            {
                // Instance was disposed while OnLeadershipLostAsync was running.
            }
        }

        if (didReset)
        {
            if (wasLeader && !isLeader)
            {
                WakeLeaderLoop();
            }

            NotifyLeadershipStatus(wasLeader, isLeader, null);
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposedValue) != 0, this);

    // Helper method to acquire the leader loop semaphore and check if we are the leader.
    // Primarily used to throw ObjectDisposedException when another thread disposes this
    // instance while waiting on the semaphore.
    private async Task<bool> AcquireLeaderLoopSemaphoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _leaderLoopSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            // in critical section now, so we can read the leader status
            // safely without worrying about race conditions
            return _isLeader;
        }
        catch (ObjectDisposedException)
        {
            // semaphore was disposed by another thread.
            ThrowIfDisposed();
            throw; // should be unreachable
        }
    }

    // Helper method to release the leader loop semaphore.
    // Primarily used to throw ObjectDisposedException when another thread disposes this
    // instance while waiting on the semaphore.
    private void ReleaseLeaderLoopSemaphore()
    {
        try
        {
            _leaderLoopSemaphore.Release();
        }
        catch (ObjectDisposedException)
        {
            // semaphore was disposed by another thread.
            ThrowIfDisposed();
            throw; // should be unreachable
        }
    }

    private async Task RunLeaderLoopAsync(CancellationToken cancellationToken)
    {
        var errorCount = 0;
        while (true)
        {
            var isLeader = await AcquireLeaderLoopSemaphoreAsync(cancellationToken)
                .ConfigureAwait(false);
            var wasLeader = isLeader;
            var acquiredLeadership = false;
            Exception? exceptionInfo = null;
            try
            {
                if (!isLeader)
                {
                    isLeader = await TryAcquireLeadershipInternalAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (isLeader)
                    {
                        acquiredLeadership = true;
                        LogLeadershipAcquired(_settings.InstanceId);
                    }
                    else
                    {
                        // very common that leadership acquisition fails, typically because
                        // another instance holds the leadership
                        LogFailedToAcquireLeadershipWillRetry(_settings.InstanceId);
                    }
                }
                else
                {
                    isLeader = await RenewLeadershipInternalAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (isLeader)
                    {
                        acquiredLeadership = true;
                        // very common that leadership renewal succeeds, but we log it anyway
                        // to provide visibility into the leader loop's operations
                        LogLeadershipRenewedSuccessfully(_settings.InstanceId);
                    }
                    else
                    {
                        // unexpected
                        LogLostLeadershipDuringRenewal(_settings.InstanceId);
                    }
                }

                errorCount = 0;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogUnexpectedErrorInLeaderElection(ex, _settings.InstanceId);
                exceptionInfo = ex;
                errorCount++;

                // On any unexpected error, we assume we are no longer the leader.
                // This is a safety measure to avoid a situation where an instance thinks
                // it is the leader when it is not.
                isLeader = false;
            }
            finally
            {
                SetLeaderStatus(isLeader, acquiredLeadership);
                ReleaseLeaderLoopSemaphore();
            }

            // Fire events outside of the lock to avoid potential deadlocks
            // if event handlers interact with the leader election instance
            NotifyLeadershipStatus(wasLeader, isLeader, exceptionInfo);

            // Wait before checking again...
            var delayIsLeader = isLeader;
            while (true)
            {
                var delay = GetNextDelay(delayIsLeader, delayIsLeader ? 0 : errorCount);
                using var delayInterruptCts = new CancellationTokenSource();
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    delayInterruptCts.Token
                );
                Volatile.Write(ref _delayInterruptCTS, delayInterruptCts);
                try
                {
                    // Re-check after publishing _delayInterruptCTS in case TryAcquireLeadershipAsync
                    // or OnLeadershipLostAsync changed leadership between ReleaseLeaderLoopSemaphore() and here.
                    if (delayIsLeader != IsLeader)
                    {
                        delayIsLeader = IsLeader;
                        continue;
                    }

                    await _timeProvider.Delay(delay, linkedCts.Token).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    delayIsLeader = IsLeader;
                }
                finally
                {
                    Interlocked.CompareExchange(ref _delayInterruptCTS, null, delayInterruptCts);
                }
            }
        }
    }

    private void WakeLeaderLoop()
    {
        var cts = Interlocked.Exchange(ref _delayInterruptCTS, null);
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Delay already completed and disposed the CTS.
            }
        }
    }

    private TimeSpan GetNextDelay(bool isLeader, int errorCount)
    {
        if (isLeader)
        {
            return _settings.RenewInterval;
        }
        else
        {
            const int maxExponent = 30; // to prevent overflow
            var backoffFactor = Math.Pow(
                _settings.RetryBackoffFactor,
                Math.Min(errorCount, maxExponent)
            );
            var jitter = _settings.RetryJitter - (_getRandomDouble() * _settings.RetryJitter * 2);
            var rawTicks = _settings.RetryInterval.Ticks * backoffFactor * (1.0 - jitter);
            return TimeSpan.FromTicks((long)Math.Min(rawTicks, _settings.MaxRetryInterval.Ticks));
        }
    }

    private async Task InternalStopAsync(
        bool releaseLeadership,
        CancellationToken cancellationToken = default
    )
    {
        // Fast checks before acquiring the semaphore to avoid unnecessary waits
        if (!LeaderLoopRunning && !IsLeader)
        {
            return; // already stopped
        }

        // Cancel the leader loop task prior to acquiring the semaphore. This helps to
        // prevent potential race conditions where the leader loop could be trying to
        // acquire or renew leadership while we are trying to stop and release leadership.
        var leaderLoopTaskCTS = Volatile.Read(ref _leaderLoopTaskCTS);
        if (leaderLoopTaskCTS != null)
        {
            await leaderLoopTaskCTS.CancelAsync().ConfigureAwait(false);
        }

        var isLeader = await AcquireLeaderLoopSemaphoreAsync(cancellationToken)
            .ConfigureAwait(false);
        var wasLeader = isLeader;
        Exception? exceptionInfo = null;
        try
        {
            // First stop the leader loop to prevent any further leadership
            // changes while we are trying to stop
            if (_leaderLoopTask != null)
            {
                await StopLeaderLoopAsync().ConfigureAwait(false);
            }

            // we must not consider ourselves leader since we've abandoned the
            // leader election process
            isLeader = false;

            if (wasLeader)
            {
                if (releaseLeadership)
                {
                    try
                    {
                        await ReleaseLeadershipAsync().ConfigureAwait(false);
                        LogLeadershipReleased(_settings.InstanceId);
                    }
                    catch (Exception ex)
                    {
                        LogErrorReleasingLeadership(ex, _settings.InstanceId);
                        exceptionInfo = ex; // capture for event raising after releasing semaphore
                    }
                }
                else
                {
                    await ResetLeadershipAsync().ConfigureAwait(false);
                    LogLeadershipAbandoned(_settings.InstanceId);
                }
            }
        }
        finally
        {
            SetLeaderStatus(isLeader);
            ReleaseLeaderLoopSemaphore();
        }

        NotifyLeadershipStatus(wasLeader, isLeader, exceptionInfo);

        async Task StopLeaderLoopAsync()
        {
            Debug.Assert(_leaderLoopTask != null);
            Debug.Assert(_leaderLoopTaskCTS != null);

            LogStoppingLeaderElection(_settings.InstanceId);

            // Cancel the leader loop task, wait for it to complete, and cleanup resources...
            try
            {
                await _leaderLoopTaskCTS.CancelAsync().ConfigureAwait(false);
                await _leaderLoopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected, just proceed with stopping
            }
            catch (Exception ex)
            {
                // Task exited with an unexpected exception. Log it, but proceed
                // with stopping to avoid leaving the system in an inconsistent state.
                LogUnexpectedErrorInLeaderElection(ex, _settings.InstanceId);
            }
            finally
            {
                // Clear the task and dispose the CTS.
                Volatile.Write(ref _leaderLoopTask, null);
                _leaderLoopTaskCTS.Dispose();
                _leaderLoopTaskCTS = null;
            }
        }
    }

    // Set the leader status and update the last renewal time if we acquired leadership.
    private void SetLeaderStatus(bool isLeader, bool acquiredLeadership = false)
    {
        if (isLeader && acquiredLeadership)
        {
            // Use Interlocked to ensure that LastLeadershipRenewal
            // does not read a torn value
            Interlocked.Exchange(ref _lastLeadershipRenewalTicks, _timeProvider.GetUtcNow().Ticks);
        }

        // Use Volatile.Write to ensure this happens last since LastLeadershipRenewal
        // depends on IsLeader being true to return a valid value.
        Volatile.Write(ref _isLeader, isLeader);
    }

    // Helper method to fire the LeadershipChanged and ErrorOccurred events based on the
    // provided parameters. This consolidates the logic for firing these events in one place
    // and ensures that they are always fired in the correct order (ErrorOccurred first, then
    // LeadershipChanged).
    // This *must* be called outside of the lock to avoid potential deadlocks if event handlers
    // interact with the leader election instance.
    // Does not throw.
    private void NotifyLeadershipStatus(bool wasLeader, bool isLeader, Exception? exceptionInfo)
    {
        if (exceptionInfo != null)
        {
            SafeInvokeEventHandlers(ErrorOccurred, new LeadershipExceptionEventArgs(exceptionInfo));
        }
        if (wasLeader != isLeader)
        {
            SafeInvokeEventHandlers(LeadershipChanged, new LeadershipChangedEventArgs(isLeader));
        }
    }

    // Helper method to safely invoke event handlers. This ensures that all handlers are invoked
    // even if one throws an exception, and that exceptions from handlers are logged but do not
    // affect the leader election process.
    private void SafeInvokeEventHandlers<T>(MulticastDelegate? handler, T args)
    {
        foreach (var subscriber in handler?.GetInvocationList().Cast<EventHandler<T>>() ?? [])
        {
            try
            {
                subscriber(this, args);
            }
            catch (Exception ex)
            {
                LogEventHandlerException(ex);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedValue, 1) == 1)
        {
            return; // Already disposed/disposing
        }

        await DisposeAsyncCore().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Performs the asynchronous cleanup of managed resources.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    protected virtual async ValueTask DisposeAsyncCore()
    {
        try
        {
            await InternalStopAsync(_settings.EnableGracefulShutdown).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogErrorDuringAsyncDisposal(ex);
        }

        _leaderLoopTaskCTS?.Dispose();
        _leaderLoopSemaphore.Dispose();
        SetLeaderStatus(false);
    }

    [LoggerMessage(
        LogLevel.Information,
        "Leader election is already running for instance {InstanceId}."
    )]
    partial void LogLeaderElectionIsAlreadyRunning(string instanceId);

    [LoggerMessage(LogLevel.Information, "Starting leader election for instance {InstanceId}.")]
    partial void LogStartingLeaderElection(string instanceId);

    [LoggerMessage(LogLevel.Information, "Stopping leader election for instance {InstanceId}.")]
    partial void LogStoppingLeaderElection(string instanceId);

    // An exception occurred in the leader election process. Log at Error level since this
    // likely indicates an issue with the underlying store or infrastructure.
    [LoggerMessage(
        LogLevel.Error,
        "Unexpected error in leader election for instance {InstanceId}."
    )]
    partial void LogUnexpectedErrorInLeaderElection(Exception errorMessage, string instanceId);

    // TryAcquireLeadershipInternalAsync threw an exception. This is unexpected since
    // implementations should handle expected exceptions. Log at Error level since this
    // likely indicates an issue with the underlying store or infrastructure.
    [LoggerMessage(
        LogLevel.Error,
        "Error while trying to acquire leadership for instance {InstanceId}."
    )]
    partial void LogErrorAcquiringLeadership(Exception errorMessage, string instanceId);

    [LoggerMessage(LogLevel.Information, "Failed to acquire leadership for instance {InstanceId}.")]
    partial void LogFailedToAcquireLeadership(string instanceId);

    [LoggerMessage(LogLevel.Information, "Leadership acquired for instance {InstanceId}.")]
    partial void LogLeadershipAcquired(string instanceId);

    // It is very common that leadership acquisition fails because another instance
    // holds the leadership. Log at debug level.
    [LoggerMessage(
        LogLevel.Debug,
        "Failed to acquire leadership for instance {InstanceId}, will retry."
    )]
    partial void LogFailedToAcquireLeadershipWillRetry(string instanceId);

    // It is very common that leadership renewal succeeds, so log at debug level.
    [LoggerMessage(LogLevel.Debug, "Successfully renewed leadership for instance {InstanceId}.")]
    partial void LogLeadershipRenewedSuccessfully(string instanceId);

    // Losing leadership during renewal is not normal and could indicate a potential
    // issue (e.g. connectivity problems with the underlying store), so we log at
    // Warning level to highlight this. The leader loop will attempt to reacquire
    // leadership on the next iteration, but it is important to log this event since
    // it could indicate a potential problem that needs attention.
    [LoggerMessage(LogLevel.Warning, "Lost leadership for instance {InstanceId} during renewal.")]
    partial void LogLostLeadershipDuringRenewal(string instanceId);

    [LoggerMessage(LogLevel.Information, "Released leadership for instance {InstanceId}.")]
    partial void LogLeadershipReleased(string instanceId);

    [LoggerMessage(LogLevel.Information, "Abandoned leadership for instance {InstanceId}.")]
    partial void LogLeadershipAbandoned(string instanceId);

    [LoggerMessage(LogLevel.Warning, "Lost leadership for instance {InstanceId}.")]
    partial void LogLeadershipLost(string instanceId);

    // ReleaseLeadershipAsync threw an exception. This is unexpected since implementations
    // should handle expected exceptions. Log at Error level since this likely indicates an
    // issue with the underlying store or infrastructure.
    [LoggerMessage(LogLevel.Error, "Error releasing leadership for instance {InstanceId}.")]
    partial void LogErrorReleasingLeadership(Exception ex, string instanceId);

    // InternalStopAsync threw an exception during disposal. Log at Error level since
    // we want to avoid throwing from DisposeAsync, but we still want to log this since
    // it could indicate a potential issue that needs attention.
    [LoggerMessage(LogLevel.Error, "Error during async disposal.")]
    partial void LogErrorDuringAsyncDisposal(Exception errorMessage);

    // An exception occurred in the leader election process. Log at Error level since this
    // likely indicates an issue with the underlying store or infrastructure.
    [LoggerMessage(LogLevel.Warning, "Event handler threw an exception.")]
    partial void LogEventHandlerException(Exception errorMessage);
}
