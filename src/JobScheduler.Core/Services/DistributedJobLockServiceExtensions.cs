#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Diagnostics;
using JobScheduler.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Core.Services;

/// <summary>
/// Extension methods for <see cref="DistributedJobLockService"/> that provide
/// convenient and commonly-needed operations for distributed job locking scenarios.
/// </summary>
public static class DistributedJobLockServiceExtensions
{
    /// <summary>
    /// Attempts to acquire a lock with automatic retry logic for transient failures.
    /// </summary>
    /// <param name="service">The distributed lock service.</param>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="holderInstanceId">The instance identifier holding the lock.</param>
    /// <param name="lockDuration">The duration for which the lock should be held.</param>
    /// <param name="maxAttempts">Maximum number of retry attempts. Must be at least 1.</param>
    /// <param name="retryDelay">Delay between retry attempts. Defaults to 100ms.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if lock was acquired within the retry limit, false otherwise.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="service"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAttempts"/> is less than 1.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="holderInstanceId"/> is null.</exception>
    public static async Task<bool> TryAcquireLockWithRetryAsync(
        this DistributedJobLockService service,
        Guid jobId,
        string holderInstanceId,
        TimeSpan lockDuration,
        int maxAttempts = 3,
        TimeSpan? retryDelay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(holderInstanceId);

        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Must be at least 1");

        var delay = retryDelay ?? TimeSpan.FromMilliseconds(100);
        var attempt = 0;

        while (attempt < maxAttempts)
        {
            attempt++;
            var acquired = await service.TryAcquireLockAsync(jobId, holderInstanceId, lockDuration, cancellationToken);

            if (acquired)
                return true;

            if (attempt < maxAttempts)
            {
                await Task.Delay(delay, cancellationToken);
            }
        }

        return false;
    }

    /// <summary>
    /// Executes an action while holding a distributed lock, automatically releasing it when complete.
    /// </summary>
    /// <param name="service">The distributed lock service.</param>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="holderInstanceId">The instance identifier holding the lock.</param>
    /// <param name="lockDuration">The duration for which the lock should be held.</param>
    /// <param name="action">The action to execute while holding the lock.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the action was executed successfully, false if lock could not be acquired.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="service"/> is null.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is null.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="holderInstanceId"/> is null.</exception>
    public static async Task<bool> ExecuteWithLockAsync(
        this DistributedJobLockService service,
        Guid jobId,
        string holderInstanceId,
        TimeSpan lockDuration,
        Func<Task> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(holderInstanceId);

        var acquired = await service.TryAcquireLockAsync(jobId, holderInstanceId, lockDuration, cancellationToken);

        if (!acquired)
            return false;

        try
        {
            await action();
            return true;
        }
        finally
        {
            await service.ReleaseLockAsync(jobId, holderInstanceId, cancellationToken);
        }
    }

    /// <summary>
    /// Executes a cancellable action while holding a distributed lock. A background heartbeat renews the lock
    /// every <paramref name="lockDuration"/> divided by three, so work that runs longer than one lease keeps ownership.
    /// </summary>
    /// <param name="service">The distributed lock service used to acquire the lock.</param>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="holderInstanceId">The instance identifier holding the lock.</param>
    /// <param name="lockDuration">The lease length. Each heartbeat extends the lease by this amount. Must be positive.</param>
    /// <param name="renewalScopeFactory">
    /// Creates a scope for each renewal and for the final release, so the heartbeat never shares a DbContext with
    /// <paramref name="service"/> or with <paramref name="action"/>.
    /// </param>
    /// <param name="action">
    /// The work to execute. Its token is cancelled when the lock is lost (a renewal finds another holder or fails)
    /// or when <paramref name="cancellationToken"/> is cancelled.
    /// </param>
    /// <param name="logger">Optional logger for lost-lock and renewal-failure events.</param>
    /// <param name="cancellationToken">Cancellation token for lock acquisition, release and the action.</param>
    /// <returns>
    /// True if the action completed; false if the lock could not be acquired (the action is not run).
    /// If the lock was lost, the action's token is cancelled and the action typically throws
    /// <see cref="OperationCanceledException"/>. The lock is released before this method returns or throws.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="service"/>, <paramref name="holderInstanceId"/>, <paramref name="renewalScopeFactory"/> or <paramref name="action"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="lockDuration"/> is not positive.</exception>
    public static async Task<bool> ExecuteWithLockAsync(
        this DistributedJobLockService service,
        Guid jobId,
        string holderInstanceId,
        TimeSpan lockDuration,
        IServiceScopeFactory renewalScopeFactory,
        Func<CancellationToken, Task> action,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(renewalScopeFactory);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(holderInstanceId);

        var acquired = await service.TryAcquireLockAsync(jobId, holderInstanceId, lockDuration, cancellationToken);

        if (!acquired)
            return false;

        using var workCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = RunLockHeartbeatAsync(
            renewalScopeFactory, jobId, holderInstanceId, lockDuration, workCts, logger, heartbeatStop.Token);

        try
        {
            await action(workCts.Token);
            return true;
        }
        finally
        {
            heartbeatStop.Cancel();
            await heartbeat;

            // WHY: release through a fresh scope. If the lock was taken over, the acquiring context still tracks
            // the old row version and would fail the concurrency check instead of leaving the new holder alone.
            await using var releaseScope = renewalScopeFactory.CreateAsyncScope();
            await releaseScope.ServiceProvider.GetRequiredService<IDistributedJobLockService>()
                .ReleaseLockAsync(jobId, holderInstanceId, cancellationToken);
        }
    }

    /// <summary>
    /// Renews the lock every third of <paramref name="lockDuration"/> until <paramref name="stopToken"/> is cancelled.
    /// Cancels <paramref name="workCts"/> if a renewal reports the lock is no longer held, or if a renewal throws,
    /// because ownership can no longer be confirmed. Never throws, so the heartbeat task can always be awaited.
    /// </summary>
    /// <param name="renewalScopeFactory">Creates a scope per renewal.</param>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="holderInstanceId">The instance identifier holding the lock.</param>
    /// <param name="lockDuration">The lease length used for each renewal.</param>
    /// <param name="workCts">The source whose token is passed to the work.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="stopToken">Cancelled when the work has finished.</param>
    /// <returns>A task that completes when the heartbeat stops.</returns>
    private static async Task RunLockHeartbeatAsync(
        IServiceScopeFactory renewalScopeFactory,
        Guid jobId,
        string holderInstanceId,
        TimeSpan lockDuration,
        CancellationTokenSource workCts,
        ILogger? logger,
        CancellationToken stopToken)
    {
        var interval = TimeSpan.FromTicks(Math.Max(1, lockDuration.Ticks / 3));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(stopToken))
            {
                bool renewed;

                await using (var scope = renewalScopeFactory.CreateAsyncScope())
                {
                    renewed = await scope.ServiceProvider.GetRequiredService<IDistributedJobLockService>()
                        .RenewLockAsync(jobId, holderInstanceId, lockDuration, stopToken);
                }

                if (!renewed)
                {
                    logger?.LogWarning(
                        "Distributed lock for job {JobId} is no longer held by '{InstanceId}'; cancelling work",
                        jobId, holderInstanceId);
                    workCts.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // Work finished or the caller cancelled; there is nothing left to renew.
        }
        catch (Exception ex)
        {
            logger?.LogError(ex,
                "Distributed lock renewal failed for job {JobId} by instance '{InstanceId}'; cancelling work",
                jobId, holderInstanceId);
            workCts.Cancel();
        }
    }

    /// <summary>
    /// Checks if a lock is currently held by a specific instance.
    /// </summary>
    /// <param name="service">The distributed lock service.</param>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="holderInstanceId">The instance identifier to check for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the specified instance holds the lock, false otherwise.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="service"/> is null.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="holderInstanceId"/> is null.</exception>
    public static async Task<bool> IsHeldByAsync(
        this DistributedJobLockService service,
        Guid jobId,
        string holderInstanceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(holderInstanceId);

        var isLocked = await service.IsLockedAsync(jobId, cancellationToken);

        if (!isLocked)
            return false;

        var activeLocks = await service.GetActiveLocksAsync(cancellationToken);
        var lockInfo = activeLocks.FirstOrDefault(l => l.JobId == jobId);

        return lockInfo?.HolderInstanceId == holderInstanceId;
    }

    /// <summary>
    /// Gets the remaining time for a lock if it's currently held.
    /// </summary>
    /// <param name="service">The distributed lock service.</param>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// TimeSpan representing the remaining lock duration, or TimeSpan.Zero if the lock is not held.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="service"/> is null.</exception>
    public static async Task<TimeSpan> GetRemainingLockTimeAsync(
        this DistributedJobLockService service,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);

        var now = DateTime.UtcNow;
        var lockInfo = (await service.GetActiveLocksAsync(cancellationToken))
            .FirstOrDefault(l => l.JobId == jobId);

        if (lockInfo is null || lockInfo.IsExpired(now))
            return TimeSpan.Zero;

        var remaining = lockInfo.ExpiresAt - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}