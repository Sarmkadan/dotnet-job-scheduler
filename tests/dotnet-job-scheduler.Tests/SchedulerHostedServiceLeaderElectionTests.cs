#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using JobScheduler.Core;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Data;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotnetJobScheduler.Tests;

/// <summary>
/// Runs <see cref="SchedulerHostedService"/> instances with leader election enabled against one shared
/// SQLite in-memory database, and checks that only the lease holder fires due jobs and that shutdown hands the lease over.
/// </summary>
public sealed class SchedulerHostedServiceLeaderElectionTests : IAsyncLifetime
{
    private const string HandlerName = "recording";

    /// <summary>
    /// Upper bound for polling conditions. Kept below the 30 s lease so the takeover test can only pass through release.
    /// </summary>
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(20);

    private readonly string _connectionString = $"Data Source=file:{Guid.NewGuid():N}?mode=memory&cache=shared";
    private readonly List<(ServiceProvider Provider, SchedulerHostedService Host)> _nodes = new();
    private SqliteConnection? _keepAlive;

    /// <summary>
    /// Opens the connection that keeps the shared in-memory database alive and creates the schema.
    /// </summary>
    /// <returns>A task that completes when the schema exists.</returns>
    public async Task InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();

        await using var context = new JobSchedulerContext(ContextOptions());
        await context.Database.EnsureCreatedAsync();
    }

    /// <summary>
    /// Stops every started host and releases the shared database.
    /// </summary>
    /// <returns>A task that completes when all nodes are disposed.</returns>
    public async Task DisposeAsync()
    {
        foreach (var (provider, host) in _nodes)
        {
            await host.StopAsync(CancellationToken.None);
            provider.Dispose();
        }

        _keepAlive?.Dispose();
    }

    /// <summary>
    /// Two nodes started at the same moment both tick against a due job; exactly one of them executes it.
    /// </summary>
    /// <returns>A task that completes when the test finishes.</returns>
    [Fact]
    public async Task TwoInstances_StartedTogether_OnlyOneExecutesDueJob()
    {
        // Arrange
        var log = new ExecutionLog();
        await SeedDueJobAsync();

        // Act
        await StartNodeAsync("node-a", log);
        await StartNodeAsync("node-b", log);

        var executed = await WaitUntilAsync(() => Task.FromResult(log.Nodes.Count >= 1));

        // Give the other node several poll ticks to see the job.
        await Task.Delay(TimeSpan.FromSeconds(7));

        // Assert
        executed.Should().BeTrue();
        log.Nodes.Should().ContainSingle();
    }

    /// <summary>
    /// A node that does not hold the lease leaves due jobs alone while another node's lease is valid.
    /// </summary>
    /// <returns>A task that completes when the test finishes.</returns>
    [Fact]
    public async Task NonLeader_DoesNotExecuteDueJob_WhileOtherNodeHoldsLease()
    {
        // Arrange
        await using (var context = new JobSchedulerContext(ContextOptions()))
        {
            context.SchedulerLeaderLocks.Add(new SchedulerLeaderLock
            {
                LockName = SchedulerLeaderLock.DefaultLockName,
                LeaderInstanceId = "node-a",
                AcquiredAt = DateTime.UtcNow,
                LeaseExpiresAt = DateTime.UtcNow.AddHours(1)
            });
            await context.SaveChangesAsync();
        }

        await SeedDueJobAsync();
        var log = new ExecutionLog();

        // Act
        await StartNodeAsync("node-b", log);

        // The first tick runs immediately, so this covers at least one poll.
        await Task.Delay(TimeSpan.FromSeconds(2));

        // Assert
        log.Nodes.Should().BeEmpty();
        await using var verify = new JobSchedulerContext(ContextOptions());
        (await verify.Jobs.CountAsync(j => j.NextExecutionAt <= DateTime.UtcNow)).Should().Be(1);
    }

    /// <summary>
    /// Stopping the leader releases its lease, so the other node takes over without waiting for the 30 s lease to expire.
    /// </summary>
    /// <returns>A task that completes when the test finishes.</returns>
    [Fact]
    public async Task Shutdown_ReleasesLease_SoOtherNodeTakesOverBeforeLeaseExpires()
    {
        // Arrange
        var log = new ExecutionLog();
        var (_, nodeA) = await StartNodeAsync("node-a", log);
        await WaitUntilAsync(async () => await CurrentLeaderAsync() == "node-a");
        await StartNodeAsync("node-b", log);

        // Act
        await nodeA.StopAsync(CancellationToken.None);
        var tookOver = await WaitUntilAsync(async () => await CurrentLeaderAsync() == "node-b");

        // Assert
        tookOver.Should().BeTrue();
    }

    /// <summary>
    /// Builds a service provider for one scheduler node that uses leader election with the given instance id.
    /// </summary>
    /// <param name="instanceId">The leader-election instance id for this node.</param>
    /// <param name="log">Shared log that the node's handler writes to.</param>
    /// <returns>A service provider for the node.</returns>
    private ServiceProvider BuildNode(string instanceId, ExecutionLog log)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddJobScheduler(options =>
        {
            options.Store = new SqliteJobStore(_connectionString);
            options.EnableLeaderElection = true;
            options.LeaderElectionInstanceId = instanceId;
            options.LeaderElectionLeaseDurationSeconds = 30;
        });

        services.AddSingleton(new NodeIdentity(instanceId));
        services.AddSingleton(log);
        services.AddJobHandler<RecordingHandler>(HandlerName);

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Builds a node and starts its hosted service.
    /// </summary>
    /// <param name="instanceId">The leader-election instance id for this node.</param>
    /// <param name="log">Shared log that the node's handler writes to.</param>
    /// <returns>The node's provider and started hosted service.</returns>
    private async Task<(ServiceProvider Provider, SchedulerHostedService Host)> StartNodeAsync(string instanceId, ExecutionLog log)
    {
        var provider = BuildNode(instanceId, log);
        var host = new SchedulerHostedService(provider, NullLogger<SchedulerHostedService>.Instance);
        await host.StartAsync(CancellationToken.None);

        _nodes.Add((provider, host));
        return (provider, host);
    }

    /// <summary>
    /// Inserts one active job whose next execution time is already in the past.
    /// </summary>
    /// <returns>A task that completes when the job is saved.</returns>
    private async Task SeedDueJobAsync()
    {
        await using var context = new JobSchedulerContext(ContextOptions());
        context.Jobs.Add(new Job
        {
            Name = "due-job",
            CronExpression = "0 9 * * *",
            HandlerType = HandlerName,
            MaxRetries = 0,
            // WHY: more than 60 s overdue counts as misfired and is skipped, so only a few seconds overdue is due.
            NextExecutionAt = DateTime.UtcNow.AddSeconds(-5)
        });
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Reads the instance id that currently owns the leader lock row.
    /// </summary>
    /// <returns>The leader instance id, or <see langword="null"/> when no lock row exists yet.</returns>
    private async Task<string?> CurrentLeaderAsync()
    {
        await using var context = new JobSchedulerContext(ContextOptions());
        return await context.SchedulerLeaderLocks
            .Where(l => l.LockName == SchedulerLeaderLock.DefaultLockName)
            .Select(l => l.LeaderInstanceId)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Polls a condition until it holds or <see cref="WaitTimeout"/> elapses.
    /// </summary>
    /// <param name="condition">The condition to poll.</param>
    /// <returns><see langword="true"/> when the condition held in time; otherwise <see langword="false"/>.</returns>
    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }

    /// <summary>
    /// Creates context options bound to this test's shared in-memory database.
    /// </summary>
    /// <returns>Options that every context in this test uses.</returns>
    private DbContextOptions<JobSchedulerContext> ContextOptions() =>
        new DbContextOptionsBuilder<JobSchedulerContext>()
            .UseSqlite(_connectionString)
            .Options;

    /// <summary>
    /// Identifies the node whose container resolved the handler.
    /// </summary>
    /// <param name="Id">The leader-election instance id of the node.</param>
    public sealed record NodeIdentity(string Id);

    /// <summary>
    /// Thread-safe record of which node executed a job, in execution order.
    /// </summary>
    public sealed class ExecutionLog
    {
        private readonly ConcurrentQueue<string> _nodes = new();

        /// <summary>
        /// Gets the ids of the nodes that executed a job, in execution order.
        /// </summary>
        public IReadOnlyCollection<string> Nodes => _nodes.ToArray();

        /// <summary>
        /// Records that a node executed a job.
        /// </summary>
        /// <param name="nodeId">The id of the node that executed the job.</param>
        public void Record(string nodeId) => _nodes.Enqueue(nodeId);
    }

    /// <summary>
    /// Job handler that records which node ran it.
    /// </summary>
    public sealed class RecordingHandler : IJobHandler
    {
        private readonly NodeIdentity _identity;
        private readonly ExecutionLog _log;

        /// <summary>
        /// Initializes a new instance of the RecordingHandler class.
        /// </summary>
        /// <param name="identity">The node the handler runs on.</param>
        /// <param name="log">Log that receives the node id.</param>
        public RecordingHandler(NodeIdentity identity, ExecutionLog log)
        {
            _identity = identity;
            _log = log;
        }

        /// <summary>
        /// Records the node id and returns a fixed output.
        /// </summary>
        /// <param name="job">The job being executed.</param>
        /// <param name="cancellationToken">Cancellation token for the execution.</param>
        /// <returns>The fixed output string <c>ok</c>.</returns>
        public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken)
        {
            _log.Record(_identity.Id);
            return Task.FromResult("ok");
        }
    }
}
