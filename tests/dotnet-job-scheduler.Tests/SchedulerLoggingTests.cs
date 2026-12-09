#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using JobScheduler.Core;
using JobScheduler.Core.Constants;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DotnetJobScheduler.Tests;

/// <summary>
/// Handler that always throws, used to exercise the failure log path.
/// </summary>
public sealed class ThrowingJobHandler : IJobHandler
{
    /// <summary>Throws an <see cref="InvalidOperationException"/> with a fixed message.</summary>
    public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken)
        => throw new InvalidOperationException("boom");
}

/// <summary>
/// Verifies the structured log events emitted by the scheduler: job scheduling, execution
/// start/completion/failure/timeout (with job id, execution id, attempt and duration as
/// structured properties), per-execution logging scopes, and hosted-service start/stop.
/// </summary>
public sealed class SchedulerLoggingTests
{
    private readonly Mock<IJobRepository> _jobRepoMock = new();
    private readonly Mock<IExecutionRepository> _executionRepoMock = new();
    private readonly Mock<ConcurrencyManager> _concurrencyManagerMock = new(Mock.Of<IExecutionRepository>());

    /// <summary>Builds an executor wired to the test logger and the mocked repositories.</summary>
    private JobExecutorService CreateExecutor(TestLogger<JobExecutorService> logger)
    {
        _concurrencyManagerMock.Setup(c => c.EnsureCanExecuteAsync(It.IsAny<Job>()))
            .Returns(Task.CompletedTask);

        return new JobExecutorService(
            _jobRepoMock.Object,
            _executionRepoMock.Object,
            _concurrencyManagerMock.Object,
            logger,
            null);
    }

    /// <summary>Builds a valid job with a short timeout and no retries.</summary>
    private static Job CreateJob(string name = "log-job", int executionTimeoutSeconds = 5) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        CronExpression = "0 9 * * *",
        HandlerType = typeof(FastJobHandler).AssemblyQualifiedName!,
        MaxRetries = 0,
        ExecutionTimeoutSeconds = executionTimeoutSeconds,
        MaxConcurrentExecutions = 1,
        Status = JobStatus.Scheduled
    };

    /// <summary>Returns the single entry with the given event id, failing the test if absent or duplicated.</summary>
    private static CapturedLogEntry SingleEvent(TestLogger<JobExecutorService> logger, int eventId)
        => logger.Entries.Should().ContainSingle(e => e.EventId.Id == eventId).Subject;

    [Fact]
    public async Task ExecuteJobAsync_OnSuccess_LogsStartedAndCompletedWithJobIdAttemptAndDuration()
    {
        // Arrange
        var logger = new TestLogger<JobExecutorService>();
        var service = CreateExecutor(logger);
        var job = CreateJob();

        // Act
        var execution = await service.ExecuteJobAsync(job, new FastJobHandler(), "test-executor");

        // Assert: start event
        var started = SingleEvent(logger, 1201);
        started.Level.Should().Be(LogLevel.Information);
        started.Properties["JobId"].Should().Be(job.Id);
        started.Properties["ExecutionId"].Should().Be(execution.Id);
        started.Properties["Attempt"].Should().Be(1);
        started.Properties["JobName"].Should().Be(job.Name);

        // Assert: completion event carries duration and attempt as structured values
        var completed = SingleEvent(logger, 1202);
        completed.Level.Should().Be(LogLevel.Information);
        completed.Properties["JobId"].Should().Be(job.Id);
        completed.Properties["ExecutionId"].Should().Be(execution.Id);
        completed.Properties["Attempt"].Should().Be(1);
        completed.Properties["DurationMs"].Should().BeOfType<long>().Which.Should().BeGreaterThanOrEqualTo(0);
        completed.Message.Should().Contain("completed successfully");
        completed.Message.Should().Contain($"Job {job.Id} execution {execution.Id}");
    }

    [Fact]
    public async Task ExecuteJobAsync_LogsInsidePerExecutionScope()
    {
        // Arrange
        var logger = new TestLogger<JobExecutorService>();
        var service = CreateExecutor(logger);
        var job = CreateJob();

        // Act
        var execution = await service.ExecuteJobAsync(job, new FastJobHandler(), "test-executor");

        // Assert: every event for this attempt is written inside a scope bound to the execution
        var started = SingleEvent(logger, 1201);
        started.Scopes.Should().ContainSingle();
        var scope = started.Scopes[^1];
        scope["JobId"].Should().Be(job.Id);
        scope["JobName"].Should().Be(job.Name);
        scope["ExecutionId"].Should().Be(execution.Id);
        scope["Attempt"].Should().Be(1);

        SingleEvent(logger, 1202).Scopes.Should().ContainSingle()
            .Which["ExecutionId"].Should().Be(execution.Id);
    }

    [Fact]
    public async Task ExecuteJobAsync_WhenHandlerThrows_LogsErrorWithExceptionAttemptAndDuration()
    {
        // Arrange
        var logger = new TestLogger<JobExecutorService>();
        var service = CreateExecutor(logger);
        var job = CreateJob();

        // Act
        var execution = await service.ExecuteJobAsync(job, new ThrowingJobHandler(), "test-executor");

        // Assert
        var failed = SingleEvent(logger, 1205);
        failed.Level.Should().Be(LogLevel.Error);
        failed.Exception.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Be("boom");
        failed.Properties["JobId"].Should().Be(job.Id);
        failed.Properties["ExecutionId"].Should().Be(execution.Id);
        failed.Properties["Attempt"].Should().Be(1);
        failed.Properties["ErrorMessage"].Should().Be("boom");
        failed.Properties["DurationMs"].Should().BeOfType<long>();

        logger.Entries.Should().NotContain(e => e.EventId.Id == 1202, "a failed run must not report completion");
    }

    [Fact]
    public async Task ExecuteJobAsync_WhenHandlerTimesOut_LogsWarningWithAttempt()
    {
        // Arrange
        var logger = new TestLogger<JobExecutorService>();
        var service = CreateExecutor(logger);
        var job = CreateJob(executionTimeoutSeconds: 1);

        // Act
        var execution = await service.ExecuteJobAsync(job, new LongRunningJobHandler(), "test-executor");

        // Assert
        var timedOut = SingleEvent(logger, 1204);
        timedOut.Level.Should().Be(LogLevel.Warning);
        timedOut.Properties["JobId"].Should().Be(job.Id);
        timedOut.Properties["ExecutionId"].Should().Be(execution.Id);
        timedOut.Properties["Attempt"].Should().Be(1);
        timedOut.Properties["DurationMs"].Should().BeOfType<long>();
    }

    [Fact]
    public async Task CreateJobAsync_LogsScheduledEventWithJobIdAndNextExecution()
    {
        // Arrange
        var logger = new TestLogger<JobSchedulerService>();
        var job = CreateJob("scheduled-job");

        var executor = new JobExecutorService(_jobRepoMock.Object, _executionRepoMock.Object, _concurrencyManagerMock.Object);
        var scheduler = new JobSchedulerService(
            _jobRepoMock.Object,
            _executionRepoMock.Object,
            executor,
            new CronExpressionService(),
            new RetryService(_jobRepoMock.Object, _executionRepoMock.Object),
            _concurrencyManagerMock.Object,
            logger);

        // Act
        await scheduler.CreateJobAsync(job, "tester");

        // Assert
        var scheduled = logger.Entries.Should().ContainSingle(e => e.EventId.Id == 1101).Subject;
        scheduled.Level.Should().Be(LogLevel.Information);
        scheduled.Properties["JobId"].Should().Be(job.Id);
        scheduled.Properties["JobName"].Should().Be("scheduled-job");
        scheduled.Properties["NextExecution"].Should().Be(job.NextExecutionAt);
        scheduled.Properties["NextExecution"].Should().NotBeNull();
    }

    [Fact]
    public async Task SchedulerHostedService_LogsStartAndGracefulStopWithTimeout()
    {
        // Arrange: a scheduler with empty repositories, so every polling tick is a no-op
        _jobRepoMock.Setup(r => r.GetScheduledJobsForExecutionAsync()).ReturnsAsync(Array.Empty<Job>());
        _jobRepoMock.Setup(r => r.GetMisfiredJobsAsync()).ReturnsAsync(Array.Empty<Job>());
        _executionRepoMock.Setup(r => r.GetFailedExecutionsRequiringRetryAsync()).ReturnsAsync(Array.Empty<JobExecution>());

        var executor = new JobExecutorService(_jobRepoMock.Object, _executionRepoMock.Object, _concurrencyManagerMock.Object);
        var scheduler = new JobSchedulerService(
            _jobRepoMock.Object,
            _executionRepoMock.Object,
            executor,
            new CronExpressionService(),
            new RetryService(_jobRepoMock.Object, _executionRepoMock.Object),
            _concurrencyManagerMock.Object);

        var services = new ServiceCollection();
        services.AddScoped(_ => scheduler);
        var provider = services.BuildServiceProvider();

        var logger = new TestLogger<SchedulerHostedService>();
        var hostedService = new SchedulerHostedService(provider, logger);

        // Act
        await hostedService.StartAsync(CancellationToken.None);
        await hostedService.StopAsync(CancellationToken.None);

        // Assert
        var entries = logger.Entries;

        var started = entries.Should().ContainSingle(e => e.EventId.Id == 1001).Subject;
        started.Level.Should().Be(LogLevel.Information);

        var stopping = entries.Should().ContainSingle(e => e.EventId.Id == 1002).Subject;
        stopping.Level.Should().Be(LogLevel.Information);

        var graceful = entries.Should().ContainSingle(e => e.EventId.Id == 1003).Subject;
        graceful.Properties["TimeoutSeconds"].Should().Be(30d);

        entries.Should().ContainSingle(e => e.EventId.Id == 1005);
        entries.Should().NotContain(e => e.Level == LogLevel.Error, "a clean stop must not log errors");

        // Start precedes stop in the log stream
        var order = entries.Select(e => e.EventId.Id).ToList();
        order.IndexOf(1001).Should().BeLessThan(order.IndexOf(1002));
    }
}
