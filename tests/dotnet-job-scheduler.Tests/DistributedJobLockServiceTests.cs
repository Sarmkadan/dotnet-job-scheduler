#nullable enable

using FluentAssertions;
using JobScheduler.Core.Data;
using JobScheduler.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DotnetJobScheduler.Tests;

/// <summary>
/// Tests for the DistributedJobLockService class.
/// </summary>
public sealed class DistributedJobLockServiceTests
{
    /// <summary>
    /// Creates a new in-memory JobSchedulerContext instance.
    /// </summary>
    /// <returns>A new JobSchedulerContext instance.</returns>
    private static JobSchedulerContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<JobSchedulerContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new JobSchedulerContext(options);
    }

    /// <summary>
    /// Creates a new DistributedJobLockService instance, optionally using the provided JobSchedulerContext.
    /// </summary>
    /// <param name="ctx">The JobSchedulerContext to use, or null to create a new in-memory context.</param>
    /// <returns>A new DistributedJobLockService instance.</returns>
    private static DistributedJobLockService CreateService(JobSchedulerContext? ctx = null) =>
        new(ctx ?? CreateInMemoryContext());

    /// <summary>
    /// Tests that TryAcquireLockAsync returns true when acquiring a lock for the first time.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_FirstAcquisition_ReturnsTrue()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        // Act
        var acquired = await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(5));

        // Assert
        acquired.Should().BeTrue();
        var locks = await ctx.DistributedJobLocks.ToListAsync();
        locks.Should().HaveCount(1);
        locks[0].JobId.Should().Be(jobId);
        locks[0].HolderInstanceId.Should().Be("node-1");
    }

    /// <summary>
    /// Tests that TryAcquireLockAsync renews a lock when the same holder attempts to acquire it again.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_SameHolderRenewsLock_ReturnsTrue()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(5));
        var firstExpiry = (await ctx.DistributedJobLocks.FirstAsync()).ExpiresAt;

        // Act — renew
        var renewed = await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(10));

        // Assert
        renewed.Should().BeTrue();
        var updatedExpiry = (await ctx.DistributedJobLocks.FirstAsync()).ExpiresAt;
        updatedExpiry.Should().BeAfter(firstExpiry);
    }

    /// <summary>
    /// Tests that TryAcquireLockAsync returns false when a different holder attempts to acquire a lock that is already held by another holder.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_DifferentHolderOnActiveLock_ReturnsFalse()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(5));

        // Act
        var acquired = await service.TryAcquireLockAsync(jobId, "node-2", TimeSpan.FromMinutes(5));

        // Assert
        acquired.Should().BeFalse();
    }

    /// <summary>
    /// Tests that TryAcquireLockAsync allows a different holder to acquire a lock after the previous lock has expired.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_AfterExpiry_DifferentHolderSucceeds()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        // Acquire with very short duration so it expires immediately
        await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMilliseconds(1));
        await Task.Delay(10); // ensure expiry

        // Act
        var acquired = await service.TryAcquireLockAsync(jobId, "node-2", TimeSpan.FromMinutes(5));

        // Assert
        acquired.Should().BeTrue();
        var lockEntry = await ctx.DistributedJobLocks.FirstAsync();
        lockEntry.HolderInstanceId.Should().Be("node-2");
    }

    /// <summary>
    /// Tests that ReleaseLockAsync removes a lock when called by the correct holder.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task ReleaseLockAsync_ByCorrectHolder_RemovesLock()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(5));

        // Act
        await service.ReleaseLockAsync(jobId, "node-1");

        // Assert
        var count = await ctx.DistributedJobLocks.CountAsync();
        count.Should().Be(0);
    }

    /// <summary>
    /// Tests that ReleaseLockAsync does not remove a lock when called by an incorrect holder.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task ReleaseLockAsync_ByWrongHolder_DoesNotRemoveLock()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(5));

        // Act — wrong holder
        await service.ReleaseLockAsync(jobId, "node-999");

        // Assert — lock still present
        var count = await ctx.DistributedJobLocks.CountAsync();
        count.Should().Be(1);
    }

    /// <summary>
    /// Tests that IsLockedAsync returns true when a lock is active.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task IsLockedAsync_WithActiveLock_ReturnsTrue()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(5));

        // Act
        var locked = await service.IsLockedAsync(jobId);

        // Assert
        locked.Should().BeTrue();
    }

    /// <summary>
    /// Tests that IsLockedAsync returns false when no lock is present.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task IsLockedAsync_WithNoLock_ReturnsFalse()
    {
        // Arrange
        var service = CreateService();

        // Act
        var locked = await service.IsLockedAsync(Guid.NewGuid());

        // Assert
        locked.Should().BeFalse();
    }

    /// <summary>
    /// Tests that RenewLockAsync renews a lock when called by the correct holder.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task RenewLockAsync_ByCorrectHolder_ExtendsExpiry()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(1));
        var before = (await ctx.DistributedJobLocks.FirstAsync()).ExpiresAt;

        // Act
        var renewed = await service.RenewLockAsync(jobId, "node-1", TimeSpan.FromMinutes(10));

        // Assert
        renewed.Should().BeTrue();
        var after = (await ctx.DistributedJobLocks.FirstAsync()).ExpiresAt;
        after.Should().BeAfter(before);
    }

    /// <summary>
    /// Tests that RenewLockAsync returns false when called by an incorrect holder.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task RenewLockAsync_ByWrongHolder_ReturnsFalse()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);
        var jobId = Guid.NewGuid();

        await service.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(5));

        // Act
        var renewed = await service.RenewLockAsync(jobId, "node-999", TimeSpan.FromMinutes(10));

        // Assert
        renewed.Should().BeFalse();
    }

    /// <summary>
    /// Tests that CleanExpiredLocksAsync removes only expired locks.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task CleanExpiredLocksAsync_RemovesOnlyExpiredLocks()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);

        // Add two locks: one active, one already expired
        ctx.DistributedJobLocks.AddRange(
            new DistributedJobLock { JobId = Guid.NewGuid(), HolderInstanceId = "node-1", AcquiredAt = DateTime.UtcNow.AddMinutes(-10), ExpiresAt = DateTime.UtcNow.AddMinutes(5) },
            new DistributedJobLock { JobId = Guid.NewGuid(), HolderInstanceId = "node-2", AcquiredAt = DateTime.UtcNow.AddMinutes(-20), ExpiresAt = DateTime.UtcNow.AddMinutes(-5) }
        );
        await ctx.SaveChangesAsync();

        // Act
        var removed = await service.CleanExpiredLocksAsync();

        // Assert
        removed.Should().Be(1);
        var remaining = await ctx.DistributedJobLocks.CountAsync();
        remaining.Should().Be(1);
    }

    /// <summary>
    /// Tests that GetActiveLocksAsync returns only non-expired locks.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task GetActiveLocksAsync_ReturnsOnlyNonExpiredLocks()
    {
        // Arrange
        var ctx = CreateInMemoryContext();
        var service = CreateService(ctx);

        ctx.DistributedJobLocks.AddRange(
            new DistributedJobLock { JobId = Guid.NewGuid(), HolderInstanceId = "node-1", AcquiredAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(5) },
            new DistributedJobLock { JobId = Guid.NewGuid(), HolderInstanceId = "node-2", AcquiredAt = DateTime.UtcNow.AddMinutes(-20), ExpiresAt = DateTime.UtcNow.AddMinutes(-1) }
        );
        await ctx.SaveChangesAsync();

        // Act
        var active = await service.GetActiveLocksAsync();

        // Assert
        active.Should().HaveCount(1);
        active[0].HolderInstanceId.Should().Be("node-1");
    }

    /// <summary>
    /// Tests that TryAcquireLockAsync throws an ArgumentException when the holder ID is empty.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_WithEmptyHolderId_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => service.TryAcquireLockAsync(Guid.NewGuid(), "", TimeSpan.FromMinutes(1)));
    }

    /// <summary>
    /// Tests that TryAcquireLockAsync throws an ArgumentException when the duration is non-positive.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_WithNonPositiveDuration_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => service.TryAcquireLockAsync(Guid.NewGuid(), "node-1", TimeSpan.Zero));
    }

    /// <summary>
    /// Tests that TryAcquireLockAsync throws an ArgumentException when the job ID is an empty GUID.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_WithEmptyJobId_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.TryAcquireLockAsync(Guid.Empty, "node-1", TimeSpan.FromMinutes(1)));
        ex.ParamName.Should().Be("jobId");
    }

    /// <summary>
    /// Tests that TryAcquireLockAsync throws an ArgumentException when the holder ID is null.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_WithNullHolderId_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.TryAcquireLockAsync(Guid.NewGuid(), null!, TimeSpan.FromMinutes(1)));
        ex.ParamName.Should().Be("holderInstanceId");
    }

    /// <summary>
    /// Tests that ReleaseLockAsync throws an ArgumentException when the job ID is an empty GUID.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task ReleaseLockAsync_WithEmptyJobId_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.ReleaseLockAsync(Guid.Empty, "node-1"));
        ex.ParamName.Should().Be("jobId");
    }

    /// <summary>
    /// Tests that ReleaseLockAsync throws an ArgumentNullException when the holder ID is null.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task ReleaseLockAsync_WithNullHolderId_ThrowsArgumentNullException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentNullException>(
            () => service.ReleaseLockAsync(Guid.NewGuid(), null!));
        ex.ParamName.Should().Be("holderInstanceId");
    }

    /// <summary>
    /// Tests that ReleaseLockAsync throws an ArgumentException when the holder ID is empty.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task ReleaseLockAsync_WithEmptyHolderId_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.ReleaseLockAsync(Guid.NewGuid(), ""));
        ex.ParamName.Should().Be("holderInstanceId");
    }

    /// <summary>
    /// Tests that IsLockedAsync throws an ArgumentException when the job ID is an empty GUID.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task IsLockedAsync_WithEmptyJobId_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.IsLockedAsync(Guid.Empty));
        ex.ParamName.Should().Be("jobId");
    }

    /// <summary>
    /// Tests that RenewLockAsync throws an ArgumentException when the job ID is an empty GUID.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task RenewLockAsync_WithEmptyJobId_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.RenewLockAsync(Guid.Empty, "node-1", TimeSpan.FromMinutes(1)));
        ex.ParamName.Should().Be("jobId");
    }

    /// <summary>
    /// Tests that RenewLockAsync throws an ArgumentNullException when the holder ID is null.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task RenewLockAsync_WithNullHolderId_ThrowsArgumentNullException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentNullException>(
            () => service.RenewLockAsync(Guid.NewGuid(), null!, TimeSpan.FromMinutes(1)));
        ex.ParamName.Should().Be("holderInstanceId");
    }

    /// <summary>
    /// Tests that RenewLockAsync throws an ArgumentException when the holder ID is empty.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task RenewLockAsync_WithEmptyHolderId_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.RenewLockAsync(Guid.NewGuid(), "", TimeSpan.FromMinutes(1)));
        ex.ParamName.Should().Be("holderInstanceId");
    }

    /// <summary>
    /// Tests that RenewLockAsync throws an ArgumentException when the lock duration is non-positive.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task RenewLockAsync_WithNonPositiveDuration_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.RenewLockAsync(Guid.NewGuid(), "node-1", TimeSpan.Zero));
        ex.ParamName.Should().Be("lockDuration");
    }

    /// <summary>
    /// Builds context options bound to an already-open SQLite in-memory connection, so several
    /// contexts can read and write the same rows and exercise real concurrency-token checks.
    /// </summary>
    /// <param name="connection">An open SQLite connection that outlives the contexts.</param>
    /// <returns>Options for creating contexts that share the database behind <paramref name="connection"/>.</returns>
    private static DbContextOptions<JobSchedulerContext> CreateSharedSqliteOptions(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<JobSchedulerContext>()
            .UseSqlite(connection)
            .Options;

        using var schema = new JobSchedulerContext(options);
        schema.Database.EnsureCreated();
        return options;
    }

    /// <summary>
    /// Tests that when two nodes both read the same expired lock and both attempt takeover, only the first
    /// save succeeds; the second fails the concurrency check and returns false.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task TryAcquireLockAsync_BothNodesTakeOverSameExpiredLock_ExactlyOneSucceeds()
    {
        // Arrange
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = CreateSharedSqliteOptions(connection);
        var jobId = Guid.NewGuid();

        await using (var seed = new JobSchedulerContext(options))
        {
            seed.DistributedJobLocks.Add(new DistributedJobLock
            {
                JobId = jobId,
                HolderInstanceId = "node-0",
                AcquiredAt = DateTime.UtcNow.AddMinutes(-10),
                ExpiresAt = DateTime.UtcNow.AddMinutes(-5)
            });
            await seed.SaveChangesAsync();
        }

        await using var ctx1 = new JobSchedulerContext(options);
        await using var ctx2 = new JobSchedulerContext(options);

        // Both nodes read the expired row before either one attempts the takeover
        await ctx1.DistributedJobLocks.ToListAsync();
        await ctx2.DistributedJobLocks.ToListAsync();

        var service1 = new DistributedJobLockService(ctx1);
        var service2 = new DistributedJobLockService(ctx2);

        // Act
        var node1Acquired = await service1.TryAcquireLockAsync(jobId, "node-1", TimeSpan.FromMinutes(5));
        var node2Acquired = await service2.TryAcquireLockAsync(jobId, "node-2", TimeSpan.FromMinutes(5));

        // Assert
        new[] { node1Acquired, node2Acquired }.Count(acquired => acquired).Should().Be(1);

        await using var verify = new JobSchedulerContext(options);
        var stored = await verify.DistributedJobLocks.SingleAsync(l => l.JobId == jobId);
        stored.HolderInstanceId.Should().Be(node1Acquired ? "node-1" : "node-2");
    }

    /// <summary>
    /// Builds a service provider whose scopes each resolve a new JobSchedulerContext over the same in-memory store,
    /// matching how the lock heartbeat renews from its own scope.
    /// </summary>
    /// <param name="options">Options that point every context at the same in-memory database.</param>
    /// <returns>A service provider that must be disposed by the caller.</returns>
    private static ServiceProvider BuildRenewalProvider(DbContextOptions<JobSchedulerContext> options)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new JobSchedulerContext(options));
        services.AddScoped<IDistributedJobLockService, DistributedJobLockService>();
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Tests that a 300ms lease wrapping 1s of work stays held by its holder for the whole action,
    /// because the heartbeat renews it, and is released once the action completes.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task ExecuteWithLockAsync_LongWork_LockStaysHeldThroughout()
    {
        // Arrange
        var options = new DbContextOptionsBuilder<JobSchedulerContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var provider = BuildRenewalProvider(options);
        var renewalScopes = provider.GetRequiredService<IServiceScopeFactory>();
        await using var ctx = new JobSchedulerContext(options);
        var service = new DistributedJobLockService(ctx);
        var jobId = Guid.NewGuid();
        var heldSamples = new List<bool>();

        // Act
        var executed = await service.ExecuteWithLockAsync(
            jobId,
            "node-1",
            TimeSpan.FromMilliseconds(300),
            renewalScopes,
            async ct =>
            {
                var deadline = DateTime.UtcNow.AddSeconds(1);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(50, ct);
                    await using var probeCtx = new JobSchedulerContext(options);
                    heldSamples.Add(await new DistributedJobLockService(probeCtx).IsHeldByAsync(jobId, "node-1", ct));
                }
            });

        // Assert
        executed.Should().BeTrue();
        heldSamples.Count.Should().BeGreaterThan(10);
        heldSamples.Should().OnlyContain(held => held);

        await using var verify = new JobSchedulerContext(options);
        (await verify.DistributedJobLocks.CountAsync()).Should().Be(0);
    }

    /// <summary>
    /// Tests that when another holder takes over the lock during the action, the heartbeat's next renewal fails
    /// and cancels the work token, and the action does not run to completion.
    /// </summary>
    /// <returns>A task that completes when the test is finished.</returns>
    [Fact]
    public async Task ExecuteWithLockAsync_LockStolenDuringWork_CancelsWorkToken()
    {
        // Arrange
        var options = new DbContextOptionsBuilder<JobSchedulerContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var provider = BuildRenewalProvider(options);
        var renewalScopes = provider.GetRequiredService<IServiceScopeFactory>();
        await using var ctx = new JobSchedulerContext(options);
        var service = new DistributedJobLockService(ctx);
        var jobId = Guid.NewGuid();
        var workCancelled = false;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // Act
        var run = () => service.ExecuteWithLockAsync(
            jobId,
            "node-1",
            TimeSpan.FromMilliseconds(300),
            renewalScopes,
            async ct =>
            {
                await using (var stealCtx = new JobSchedulerContext(options))
                {
                    var row = await stealCtx.DistributedJobLocks.SingleAsync(l => l.JobId == jobId, ct);
                    row.HolderInstanceId = "node-2";
                    row.ExpiresAt = DateTime.UtcNow.AddMinutes(5);
                    row.Version = Guid.NewGuid();
                    await stealCtx.SaveChangesAsync(ct);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    workCancelled = true;
                    throw;
                }
            });

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(run);
        workCancelled.Should().BeTrue();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        await using var verify = new JobSchedulerContext(options);
        var remaining = await verify.DistributedJobLocks.SingleAsync(l => l.JobId == jobId);
        remaining.HolderInstanceId.Should().Be("node-2");
    }
}
