#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using JobScheduler.Core.Data;

namespace JobScheduler.Core.Services;

/// <summary>
/// Database-backed leader election service.
/// Uses an optimistic-lock row in <c>SchedulerLeaderLock</c> to ensure only one
/// scheduler node is active at a time. This implementation requires no external
/// dependencies beyond the existing database.
/// </summary>
public sealed class DatabaseLeaderElectionService : ILeaderElectionService
{
    /// <summary>
    /// Lease duration used when the caller passes a non-positive value.
    /// </summary>
    private const int DefaultLeaseDurationSeconds = 30;

    /// <summary>
    /// Name of the lock row this service competes for.
    /// </summary>
    private const string LockName = SchedulerLeaderLock.DefaultLockName;

    private readonly JobSchedulerContext _context;
    private readonly string _instanceId;
    private readonly TimeSpan _leaseDuration;
    private readonly ILogger<DatabaseLeaderElectionService>? _logger;
    private volatile bool _isLeader;

    /// <summary>
    /// Initialises the service.
    /// </summary>
    /// <param name="context">EF Core context used to access the leader-lock table.</param>
    /// <param name="instanceId">
    /// Unique identifier for this scheduler node. Defaults to the machine name.
    /// </param>
    /// <param name="leaseDurationSeconds">
    /// Seconds before an un-renewed lease expires and another node may take over.
    /// Defaults to 30 s.
    /// </param>
    /// <param name="logger">Optional logger.</param>
    public DatabaseLeaderElectionService(
        JobSchedulerContext context,
        string? instanceId = null,
        int leaseDurationSeconds = DefaultLeaseDurationSeconds,
        ILogger<DatabaseLeaderElectionService>? logger = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _instanceId = string.IsNullOrWhiteSpace(instanceId) ? Environment.MachineName : instanceId;
        _leaseDuration = TimeSpan.FromSeconds(leaseDurationSeconds > 0 ? leaseDurationSeconds : DefaultLeaseDurationSeconds);
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsLeader => _isLeader;

    /// <summary>
    /// Attempts to acquire leadership by creating or renewing a lease in the database.
    /// </summary>
    /// <param name="cancellationToken">Optional token to cancel the operation.</param>
    /// <returns>True if leadership was acquired; otherwise, false.</returns>
    public async Task<bool> TryAcquireLeadershipAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var now = DateTime.UtcNow;
            var leaseExpiry = now.Add(_leaseDuration);

            // Ensure table row exists.
            var lockRow = await _context.SchedulerLeaderLocks
                .FirstOrDefaultAsync(r => r.LockName == LockName, cancellationToken);

            if (lockRow is null)
            {
                lockRow = new SchedulerLeaderLock
                {
                    LockName = LockName,
                    LeaderInstanceId = _instanceId,
                    LeaseExpiresAt = leaseExpiry,
                    AcquiredAt = now
                };
                _context.SchedulerLeaderLocks.Add(lockRow);
                await _context.SaveChangesAsync(cancellationToken);
                _isLeader = true;
                _logger?.LogInformation("Leader election: instance '{InstanceId}' acquired leadership", _instanceId);
                return true;
            }

            // We already own the lease — renew it.
            if (lockRow.LeaderInstanceId == _instanceId)
            {
                lockRow.LeaseExpiresAt = leaseExpiry;
                lockRow.Version = Guid.NewGuid();
                await _context.SaveChangesAsync(cancellationToken);
                _isLeader = true;
                return true;
            }

            // Another instance holds the lease and it has NOT expired yet.
            if (lockRow.LeaseExpiresAt > now)
            {
                _isLeader = false;
                return false;
            }

            // Lease has expired — take over.
            var previousLeader = lockRow.LeaderInstanceId;
            lockRow.LeaderInstanceId = _instanceId;
            lockRow.LeaseExpiresAt = leaseExpiry;
            lockRow.AcquiredAt = now;
            lockRow.Version = Guid.NewGuid();
            await _context.SaveChangesAsync(cancellationToken);
            _isLeader = true;
            _logger?.LogInformation(
                "Leader election: instance '{InstanceId}' took over expired lease from '{PrevLeader}'",
                _instanceId,
                previousLeader);
            return true;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Another node renewed or took over the lease after we read it; we are not the leader.
            _isLeader = false;
            _logger?.LogDebug(ex,
                "Leader election: lease changed concurrently; instance '{InstanceId}' did not acquire leadership",
                _instanceId);
            return false;
        }
        catch (Exception ex)
        {
            _isLeader = false;
            _logger?.LogWarning(ex, "Leader election: failed to acquire/renew lease for instance '{InstanceId}'", _instanceId);
            return false;
        }
    }

    /// <summary>
    /// Releases leadership by expiring the lease in the database.
    /// </summary>
    /// <param name="cancellationToken">Optional token to cancel the operation.</param>
    public async Task ReleaseLeadershipAsync(CancellationToken cancellationToken = default)
    {
        if (!_isLeader)
            return;

        try
        {
            var lockRow = await _context.SchedulerLeaderLocks
                .FirstOrDefaultAsync(
                    r => r.LockName == LockName && r.LeaderInstanceId == _instanceId,
                    cancellationToken);

            if (lockRow is not null)
            {
                // Expire the lease immediately so another node can take over.
                lockRow.LeaseExpiresAt = DateTime.UtcNow.AddSeconds(-1);
                await _context.SaveChangesAsync(cancellationToken);
            }

            _isLeader = false;
            _logger?.LogInformation("Leader election: instance '{InstanceId}' released leadership", _instanceId);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Leader election: error releasing lease for instance '{InstanceId}'", _instanceId);
        }
    }

    /// <summary>
    /// Gets the database context for testing purposes.
    /// This method is intended for test assemblies only.
    /// </summary>
    /// <returns>The JobSchedulerContext instance.</returns>
    public JobSchedulerContext GetContextForTesting() => _context;

    public override string ToString() => $"DatabaseLeaderElectionService {{ Id = {_context?.SchedulerLeaderLocks?.FirstOrDefault()?.Id ?? 0}, LockName = {LockName}, LeaderInstanceId = {_instanceId}, LeaseExpiresAt = {_context?.SchedulerLeaderLocks?.FirstOrDefault()?.LeaseExpiresAt ?? default}, AcquiredAt = {_context?.SchedulerLeaderLocks?.FirstOrDefault()?.AcquiredAt ?? default} }}";
}

/// <summary>
/// EF Core entity that represents the distributed leader lock row.
/// </summary>
public sealed class SchedulerLeaderLock
{
    /// <summary>
    /// Default lock name used for leader election.
    /// </summary>
    public const string DefaultLockName = "scheduler-leader";

    /// <summary>
    /// Gets or sets the unique identifier for the lock record.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// Gets or sets the name of the lock.
    /// </summary>
    public string LockName { get; set; } = DefaultLockName;

    /// <summary>
    /// Gets or sets the instance ID of the current leader.
    /// </summary>
    public string LeaderInstanceId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the date and time when the lease expires.
    /// </summary>
    public DateTime LeaseExpiresAt { get; set; }

    /// <summary>
    /// Gets or sets the date and time when the lock was acquired.
    /// </summary>
    public DateTime AcquiredAt { get; set; }

    /// <summary>
    /// Gets or sets the optimistic-concurrency token. Regenerated on every write so that a node
    /// holding a stale copy fails with <c>DbUpdateConcurrencyException</c> instead of overwriting the lease.
    /// </summary>
    public Guid Version { get; set; } = Guid.NewGuid();
}
