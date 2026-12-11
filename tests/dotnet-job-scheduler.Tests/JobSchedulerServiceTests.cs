#nullable enable

using FluentAssertions;
using JobScheduler.Core.Constants;
using JobScheduler.Core.Data;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Exceptions;
using JobScheduler.Core.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace DotnetJobScheduler.Tests;

/// <summary>
/// Contains unit tests for the <see cref="JobSchedulerService"/> class, ensuring correct job scheduling, management, and execution logic.
/// </summary>
public sealed class JobSchedulerServiceTests
{
    private readonly Mock<IJobRepository> _jobRepoMock = new();
    private readonly Mock<IExecutionRepository> _executionRepoMock = new();
    private readonly Mock<JobExecutorService> _executorServiceMock = new(
        Mock.Of<IJobRepository>(), Mock.Of<IExecutionRepository>(), new ConcurrencyManager(Mock.Of<IExecutionRepository>()));
    private readonly Mock<CronExpressionService> _cronServiceMock = new();
    private readonly Mock<RetryService> _retryServiceMock = new(
        Mock.Of<IJobRepository>(), Mock.Of<IExecutionRepository>());
    private readonly Mock<ConcurrencyManager> _concurrencyManagerMock = new(
        Mock.Of<IExecutionRepository>());
    private static readonly CronExpressionService RealCronService = new();

    private JobSchedulerService CreateService() => new(
        _jobRepoMock.Object,
        _executionRepoMock.Object,
        _executorServiceMock.Object,
        _cronServiceMock.Object,
        _retryServiceMock.Object,
        _concurrencyManagerMock.Object);

    private static Job CreateValidJob(string name = "test-job") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        CronExpression = "0 9 * * *",
        HandlerType = "TestApp.Jobs.TestJob, TestApp",
        MaxRetries = 3,
        ExecutionTimeoutSeconds = 300,
        MaxConcurrentExecutions = 1,
        Status = JobStatus.Scheduled
    };

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> persists a valid job and returns the created job instance.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithValidJob_PersistsAndReturnsJob()
    {
        // Arrange
        var job = CreateValidJob();
        _jobRepoMock.Setup(r => r.GetByNameAsync(job.Name)).ReturnsAsync((Job?)null);
        _cronServiceMock.Setup(c => c.IsValidCronExpression(job.CronExpression)).Returns(true);
        _cronServiceMock.Setup(c => c.GetNextExecutionTime(job.CronExpression))
            .Returns(DateTime.UtcNow.AddHours(1));

        // Act
        var service = CreateService();
        var result = await service.CreateJobAsync(job, "user@example.com");

        // Assert
        result.Should().NotBeNull();
        result.Name.Should().Be(job.Name);
        result.Status.Should().Be(JobStatus.Scheduled);
        result.CreatedBy.Should().Be("user@example.com");
        result.NextExecutionAt.Should().NotBeNull();
        _jobRepoMock.Verify(r => r.AddAsync(It.IsAny<Job>()), Times.Once);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> throws an <see cref="ArgumentNullException"/> when the job is null.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithNullJob_ThrowsArgumentNullException()
    {
        // Arrange
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => service.CreateJobAsync(null!));
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> throws an <see cref="ArgumentException"/> when the job name is empty.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithEmptyJobName_ThrowsArgumentException()
    {
        // Arrange
        var job = CreateValidJob();
        job.Name = string.Empty;
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<JobValidationException>(() => service.CreateJobAsync(job));
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> throws a <see cref="CronExpressionException"/> when the cron expression is invalid.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithInvalidCronExpression_ThrowsCronExpressionException()
    {
        // Arrange
        var job = CreateValidJob();
        job.CronExpression = "invalid";
        _jobRepoMock.Setup(r => r.GetByNameAsync(job.Name)).ReturnsAsync((Job?)null);
        _cronServiceMock.Setup(c => c.ParseCronExpression("invalid"))
            .Throws(new CronExpressionException("invalid", "Failed to parse expression"));
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<CronExpressionException>(() => service.CreateJobAsync(job));
        ex.Message.Should().Contain("'invalid'");
        ex.Message.Should().Contain("Failed to parse expression");
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> rejects an invalid cron expression before anything is written to the repository.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithInvalidCronExpression_DoesNotPersistJob()
    {
        // Arrange
        var job = CreateValidJob();
        job.CronExpression = "not a cron";
        _cronServiceMock.Setup(c => c.ParseCronExpression("not a cron"))
            .Throws(new CronExpressionException("not a cron", "Failed to parse expression"));
        var service = CreateService();

        // Act
        await Assert.ThrowsAsync<CronExpressionException>(() => service.CreateJobAsync(job));

        // Assert
        _jobRepoMock.Verify(r => r.AddAsync(It.IsAny<Job>()), Times.Never);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Never);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> rejects an empty job Id with a <see cref="JobValidationException"/> naming the Id property.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithEmptyId_ThrowsJobValidationExceptionNamingId()
    {
        // Arrange
        var job = CreateValidJob();
        job.Id = Guid.Empty;
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.CreateJobAsync(job));
        ex.PropertyName.Should().Be(nameof(Job.Id));
        _jobRepoMock.Verify(r => r.AddAsync(It.IsAny<Job>()), Times.Never);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> rejects a job whose Id already exists.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithDuplicateId_ThrowsJobValidationExceptionNamingId()
    {
        // Arrange
        var job = CreateValidJob();
        _jobRepoMock.Setup(r => r.GetByNameAsync(job.Name)).ReturnsAsync((Job?)null);
        _jobRepoMock.Setup(r => r.GetByIdAsync(job.Id)).ReturnsAsync(CreateValidJob("other-job"));
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.CreateJobAsync(job));
        ex.PropertyName.Should().Be(nameof(Job.Id));
        ex.Message.Should().Contain(job.Id.ToString());
        _jobRepoMock.Verify(r => r.AddAsync(It.IsAny<Job>()), Times.Never);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> rejects a job with an invalid retry policy, naming the property and its value.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithNegativeRetryMaxRetries_ThrowsJobValidationExceptionNamingPropertyAndValue()
    {
        // Arrange
        var job = CreateValidJob();
        job.RetryPolicy = new RetryPolicy { JobId = job.Id, MaxRetries = -4 };
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.CreateJobAsync(job));
        ex.PropertyName.Should().Be(nameof(RetryPolicy.MaxRetries));
        ex.Message.Should().Contain("-4");
        _jobRepoMock.Verify(r => r.AddAsync(It.IsAny<Job>()), Times.Never);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.ValidateAllJobsAsync"/> completes without throwing when every stored job is valid.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ValidateAllJobsAsync_WithAllValidJobs_DoesNotThrow()
    {
        // Arrange
        _jobRepoMock.Setup(r => r.GetAllAsync()).ReturnsAsync(new[] { CreateValidJob("a"), CreateValidJob("b") });
        var service = CreateService();

        // Act
        var exception = await Record.ExceptionAsync(() => service.ValidateAllJobsAsync());

        // Assert
        exception.Should().BeNull();
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.ValidateAllJobsAsync"/> reports every invalid job in one exception,
    /// including jobs whose cron expression fails to parse, and does not stop at the first bad job.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ValidateAllJobsAsync_WithSeveralInvalidJobs_ReportsAllOfThem()
    {
        // Arrange
        var badName = CreateValidJob("bad-name");
        badName.Name = string.Empty;

        var badCron = CreateValidJob("bad-cron");
        badCron.CronExpression = "99 99 99 99 99";
        _cronServiceMock.Setup(c => c.ParseCronExpression("99 99 99 99 99"))
            .Throws(new CronExpressionException("99 99 99 99 99", "Failed to parse expression"));

        var badRetry = CreateValidJob("bad-retry");
        badRetry.RetryPolicy = new RetryPolicy { JobId = badRetry.Id, MaxRetries = -1 };

        var valid = CreateValidJob("good");

        _jobRepoMock.Setup(r => r.GetAllAsync()).ReturnsAsync(new[] { badName, badCron, badRetry, valid });
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.ValidateAllJobsAsync());
        ex.Message.Should().StartWith("Found 3 invalid jobs:");
        ex.Message.Should().Contain($"Job {badName.Id} ");
        ex.Message.Should().Contain($"Job {badCron.Id} (bad-cron): Invalid cron expression '99 99 99 99 99'");
        ex.Message.Should().Contain($"Job {badRetry.Id} (bad-retry): MaxRetries must be >= 0. Current value: -1");
        ex.Message.Should().NotContain($"Job {valid.Id} ");
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> throws a <see cref="JobValidationException"/> when a job with the same name already exists.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithDuplicateJobName_ThrowsJobValidationException()
    {
        // Arrange
        var job = CreateValidJob();
        var existingJob = CreateValidJob(job.Name);
        _jobRepoMock.Setup(r => r.GetByNameAsync(job.Name)).ReturnsAsync(existingJob);
        _cronServiceMock.Setup(c => c.IsValidCronExpression(job.CronExpression)).Returns(true);
        var service = CreateService();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.CreateJobAsync(job));
        ex.Message.Should().Contain(job.Name);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> correctly calculates the next execution time when a timezone is specified.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithTimeZone_CalculatesNextExecutionInTimeZone()
    {
        // Arrange
        var job = CreateValidJob();
        job.TimeZoneId = "Eastern Standard Time";
        _jobRepoMock.Setup(r => r.GetByNameAsync(job.Name)).ReturnsAsync((Job?)null);
        _cronServiceMock.Setup(c => c.IsValidCronExpression(job.CronExpression)).Returns(true);
        var expectedNextRun = DateTime.UtcNow.AddHours(2);
        _cronServiceMock.Setup(c => c.GetNextExecutionTimeInZone(job.CronExpression, job.TimeZoneId, It.IsAny<DateTime?>()))
            .Returns(expectedNextRun);

        // Act
        var service = CreateService();
        var result = await service.CreateJobAsync(job);

        // Assert
        result.NextExecutionAt.Should().Be(expectedNextRun);
        _cronServiceMock.Verify(c => c.GetNextExecutionTimeInZone(
            job.CronExpression, job.TimeZoneId, It.IsAny<DateTime?>()), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.CreateJobAsync(Job, string?)"/> throws a <see cref="JobValidationException"/> when the job configuration is invalid.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CreateJobAsync_WithInvalidJobConfiguration_ThrowsJobValidationException()
    {
        // Arrange
        var job = CreateValidJob();
        job.HandlerType = string.Empty; // Invalid configuration
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<JobValidationException>(() => service.CreateJobAsync(job));
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.SuspendJobAsync(Guid)"/> successfully suspends an active job.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task SuspendJobAsync_WithActiveJob_SuspendsProperly()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var job = CreateValidJob();
        job.Id = jobId;
        job.Status = JobStatus.Scheduled;
        _jobRepoMock.Setup(r => r.GetByIdAsync(jobId)).ReturnsAsync(job);
        var service = CreateService();

        // Act
        await service.SuspendJobAsync(jobId);

        // Assert
        job.Status.Should().Be(JobStatus.Suspended);
        _jobRepoMock.Verify(r => r.Update(job), Times.Once);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.SuspendJobAsync(Guid)"/> throws a <see cref="JobNotFoundException"/> when the job does not exist.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task SuspendJobAsync_WithNonexistentJob_ThrowsJobNotFoundException()
    {
        // Arrange
        _jobRepoMock.Setup(r => r.GetByIdAsync(It.IsAny<Guid>())).ReturnsAsync((Job?)null);
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<JobNotFoundException>(() => service.SuspendJobAsync(Guid.NewGuid()));
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.ResumeJobAsync(Guid)"/> successfully resumes a suspended job.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ResumeJobAsync_WithSuspendedJob_ResumesScheduling()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var job = CreateValidJob();
        job.Id = jobId;
        job.Status = JobStatus.Suspended;
        _jobRepoMock.Setup(r => r.GetByIdAsync(jobId)).ReturnsAsync(job);
        _cronServiceMock.Setup(c => c.GetNextExecutionTime(job.CronExpression))
            .Returns(DateTime.UtcNow.AddHours(1));
        var service = CreateService();

        // Act
        await service.ResumeJobAsync(jobId);

        // Assert
        job.Status.Should().Be(JobStatus.Scheduled);
        job.NextExecutionAt.Should().NotBeNull();
        _jobRepoMock.Verify(r => r.Update(job), Times.Once);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.DeleteJobAsync(Guid)"/> removes the job from the repository.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DeleteJobAsync_RemovesJobFromRepository()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var job = CreateValidJob();
        job.Id = jobId;
        _jobRepoMock.Setup(r => r.GetByIdAsync(jobId)).ReturnsAsync(job);
        var service = CreateService();

        // Act
        await service.DeleteJobAsync(jobId);

        // Assert
        _jobRepoMock.Verify(r => r.Remove(job), Times.Once);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.DeleteJobAsync(Guid)"/> throws a <see cref="JobNotFoundException"/> when the job does not exist.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DeleteJobAsync_WithNonexistentJob_ThrowsJobNotFoundException()
    {
        // Arrange
        _jobRepoMock.Setup(r => r.GetByIdAsync(It.IsAny<Guid>())).ReturnsAsync((Job?)null);
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<JobNotFoundException>(() => service.DeleteJobAsync(Guid.NewGuid()));
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.UpdateJobScheduleAsync(Guid, string)"/> successfully updates a job's schedule.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task UpdateJobScheduleAsync_WithValidCron_UpdatesSchedule()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var job = CreateValidJob();
        job.Id = jobId;
        const string newCron = "0 12 * * *";
        _jobRepoMock.Setup(r => r.GetByIdAsync(jobId)).ReturnsAsync(job);
        _cronServiceMock.Setup(c => c.IsValidCronExpression(newCron)).Returns(true);
        _cronServiceMock.Setup(c => c.GetNextExecutionTime(newCron))
            .Returns(DateTime.UtcNow.AddHours(2));
        var service = CreateService();

        // Act
        await service.UpdateJobScheduleAsync(jobId, newCron);

        // Assert
        job.CronExpression.Should().Be(newCron);
        _jobRepoMock.Verify(r => r.Update(job), Times.Once);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.UpdateJobScheduleAsync(Guid, string)"/> correctly calculates
    /// the next execution time in the job's timezone when TimeZoneId is set.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task UpdateJobScheduleAsync_WithTimeZone_CalculatesNextExecutionInTimeZone()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var job = CreateValidJob();
        job.Id = jobId;
        job.TimeZoneId = "Europe/Berlin";
        const string newCron = "0 9 * * *";
        var expectedNextRun = DateTime.UtcNow.AddHours(3); // 09:00 Berlin = 07:00 or 08:00 UTC depending on DST

        _jobRepoMock.Setup(r => r.GetByIdAsync(jobId)).ReturnsAsync(job);
        _cronServiceMock.Setup(c => c.IsValidCronExpression(newCron)).Returns(true);
        _cronServiceMock.Setup(c => c.GetNextExecutionTimeInZone(newCron, job.TimeZoneId, It.IsAny<DateTime?>()))
            .Returns(expectedNextRun);
        _jobRepoMock.Setup(r => r.AddScheduleHistoryAsync(It.IsAny<JobScheduleHistory>()))
            .Returns(Task.CompletedTask);

        var service = CreateService();

        // Act
        await service.UpdateJobScheduleAsync(jobId, newCron);

        // Assert
        job.NextExecutionAt.Should().Be(expectedNextRun);
        _cronServiceMock.Verify(c => c.GetNextExecutionTimeInZone(
            newCron, job.TimeZoneId, It.IsAny<DateTime?>()), Times.Once);
        _cronServiceMock.Verify(c => c.GetNextExecutionTime(newCron, It.IsAny<DateTime?>()), Times.Never);
        _jobRepoMock.Verify(r => r.AddScheduleHistoryAsync(It.IsAny<JobScheduleHistory>()), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.UpdateJobScheduleAsync(Guid, string)"/> persists a
    /// <see cref="JobScheduleHistory"/> record with the old and new cron expressions.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task UpdateJobScheduleAsync_PersistsScheduleHistory()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var job = CreateValidJob();
        job.Id = jobId;
        const string oldCron = "0 9 * * *";
        const string newCron = "0 12 * * *";
        job.CronExpression = oldCron;

        _jobRepoMock.Setup(r => r.GetByIdAsync(jobId)).ReturnsAsync(job);
        _cronServiceMock.Setup(c => c.IsValidCronExpression(newCron)).Returns(true);
        _cronServiceMock.Setup(c => c.GetNextExecutionTime(newCron))
            .Returns(DateTime.UtcNow.AddHours(2));

        JobScheduleHistory? capturedHistory = null;
        _jobRepoMock.Setup(r => r.AddScheduleHistoryAsync(It.IsAny<JobScheduleHistory>()))
            .Callback<JobScheduleHistory>(h => capturedHistory = h)
            .Returns(Task.CompletedTask);

        var service = CreateService();

        // Act
        await service.UpdateJobScheduleAsync(jobId, newCron, "test-user");

        // Assert
        capturedHistory.Should().NotBeNull();
        capturedHistory!.JobId.Should().Be(jobId);
        capturedHistory.PropertyName.Should().Be("CronExpression");
        capturedHistory.OldValue.Should().Be(oldCron);
        capturedHistory.NewValue.Should().Be(newCron);
        capturedHistory.ChangedBy.Should().Be("test-user");
        capturedHistory.ChangeReason.Should().Be("Cron schedule modified");
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.ExecuteDueJobsAsync()"/> successfully executes due jobs.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_ExecutesDueJobs()
    {
        // Arrange
        var dueJob = CreateValidJob();
        var dueJobs = new List<Job> { dueJob };
        _jobRepoMock.Setup(r => r.GetScheduledJobsForExecutionAsync())
            .ReturnsAsync(dueJobs);
        _concurrencyManagerMock.Setup(c => c.CanExecuteAsync(dueJob))
            .ReturnsAsync(true);

        var mockExecution = new JobExecution
        {
            Id = Guid.NewGuid(),
            JobId = dueJob.Id,
            Status = ExecutionStatus.Success,
            CompletedAt = DateTime.UtcNow
        };
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(dueJob, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockExecution);

        var service = CreateService();

        // Act
        var executions = await service.ExecuteDueJobsAsync();

        // Assert
        executions.Should().HaveCount(1);
        executions.First().Status.Should().Be(ExecutionStatus.Success);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.ExecuteDueJobsAsync()"/> skips jobs that exceed concurrency limits.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_SkipsJobsExceedingConcurrency()
    {
        // Arrange
        var dueJob = CreateValidJob();
        dueJob.MaxConcurrentExecutions = 1;
        var dueJobs = new List<Job> { dueJob };
        _jobRepoMock.Setup(r => r.GetScheduledJobsForExecutionAsync())
            .ReturnsAsync(dueJobs);
        _concurrencyManagerMock.Setup(c => c.CanExecuteAsync(dueJob))
            .ReturnsAsync(false);

        var service = CreateService();

        // Act
        var executions = await service.ExecuteDueJobsAsync();

        // Assert
        executions.Should().BeEmpty();
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(It.IsAny<Job>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Verifies that a job 10 minutes past due with <see cref="MisfirePolicy.SkipToNext"/> is not executed and
    /// that its next execution time moves into the future.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_MisfiredSkipToNext_DoesNotExecuteAndAdvancesNextExecution()
    {
        // Arrange
        var job = CreateValidJob();
        job.MisfirePolicy = MisfirePolicy.SkipToNext;
        job.NextExecutionAt = DateTime.UtcNow.AddMinutes(-10);
        SetupDueAndMisfired(job);
        UseRealNextExecutionTimes();

        var service = CreateService();

        // Act
        var executions = await service.ExecuteDueJobsAsync();

        // Assert
        executions.Should().BeEmpty();
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(It.IsAny<Job>(), It.IsAny<CancellationToken>()), Times.Never);
        job.NextExecutionAt.Should().BeAfter(DateTime.UtcNow);
    }

    /// <summary>
    /// Verifies that a job 10 minutes past due with <see cref="MisfirePolicy.FireOnceNow"/> is executed exactly once
    /// and that its next execution time moves into the future.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_MisfiredFireOnceNow_ExecutesOnceAndAdvancesNextExecution()
    {
        // Arrange
        var job = CreateValidJob();
        job.MisfirePolicy = MisfirePolicy.FireOnceNow;
        job.NextExecutionAt = DateTime.UtcNow.AddMinutes(-10);
        SetupDueAndMisfired(job);
        UseRealNextExecutionTimes();
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(job, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobExecution { Id = Guid.NewGuid(), JobId = job.Id, Status = ExecutionStatus.Success });

        var service = CreateService();

        // Act
        var executions = await service.ExecuteDueJobsAsync();

        // Assert
        executions.Should().HaveCount(1);
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(job, It.IsAny<CancellationToken>()), Times.Once);
        job.NextExecutionAt.Should().BeAfter(DateTime.UtcNow);
    }

    /// <summary>
    /// Verifies that a job that became due 5 seconds ago (within the misfire grace period) is executed exactly once.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_JobDueFiveSecondsAgo_ExecutesExactlyOnce()
    {
        // Arrange
        var job = CreateValidJob();
        job.NextExecutionAt = DateTime.UtcNow.AddSeconds(-5);
        _jobRepoMock.Setup(r => r.GetScheduledJobsForExecutionAsync()).ReturnsAsync(new List<Job> { job });
        _jobRepoMock.Setup(r => r.GetMisfiredJobsAsync()).ReturnsAsync(new List<Job>());
        _concurrencyManagerMock.Setup(c => c.CanExecuteAsync(job)).ReturnsAsync(true);
        UseRealNextExecutionTimes();
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(job, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobExecution { Id = Guid.NewGuid(), JobId = job.Id, Status = ExecutionStatus.Success });

        var service = CreateService();

        // Act
        var executions = await service.ExecuteDueJobsAsync();

        // Assert
        executions.Should().HaveCount(1);
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(job, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.ExecuteDueJobsAsync(CancellationToken)"/> returns immediately with no executions
    /// and writes nothing when the cancellation token is already cancelled.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_WithCancelledToken_ExecutesNothingAndWritesNothing()
    {
        // Arrange
        var job = CreateValidJob();
        SetupDueJobs(job);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var executions = await CreateService().ExecuteDueJobsAsync(cts.Token);

        // Assert
        executions.Should().BeEmpty();
        _concurrencyManagerMock.Verify(c => c.CanExecuteAsync(It.IsAny<Job>()), Times.Never);
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(It.IsAny<Job>(), It.IsAny<CancellationToken>()), Times.Never);
        _jobRepoMock.Verify(r => r.Update(It.IsAny<Job>()), Times.Never);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Never);
        _executionRepoMock.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Verifies that a due job rejected by <see cref="ConcurrencyManager.CanExecuteAsync(Job)"/> is skipped and that its
    /// <see cref="Job.NextExecutionAt"/> and persisted state are left untouched.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_WhenConcurrencyDenies_SkipsJobAndKeepsNextExecutionAt()
    {
        // Arrange
        var job = CreateValidJob();
        var originalNextExecution = DateTime.UtcNow.AddMinutes(-1);
        job.NextExecutionAt = originalNextExecution;
        _jobRepoMock.Setup(r => r.GetScheduledJobsForExecutionAsync()).ReturnsAsync(new List<Job> { job });
        _jobRepoMock.Setup(r => r.GetMisfiredJobsAsync()).ReturnsAsync(new List<Job>());
        _concurrencyManagerMock.Setup(c => c.CanExecuteAsync(job)).ReturnsAsync(false);

        // Act
        var executions = await CreateService().ExecuteDueJobsAsync();

        // Assert
        executions.Should().BeEmpty();
        job.NextExecutionAt.Should().Be(originalNextExecution);
        _executionRepoMock.Verify(r => r.GetCurrentlyRunningCountAsync(It.IsAny<Guid>()), Times.Never);
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(It.IsAny<Job>(), It.IsAny<CancellationToken>()), Times.Never);
        _jobRepoMock.Verify(r => r.Update(It.IsAny<Job>()), Times.Never);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Never);
    }

    /// <summary>
    /// Verifies that a suspended job passing the concurrency check is still skipped by <see cref="Job.CanExecuteNow(int)"/>.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_WithSuspendedJob_SkipsExecution()
    {
        // Arrange
        var job = CreateValidJob();
        job.Status = JobStatus.Suspended;
        SetupDueJobs(job);

        // Act
        var executions = await CreateService().ExecuteDueJobsAsync();

        // Assert
        executions.Should().BeEmpty();
        _executionRepoMock.Verify(r => r.GetCurrentlyRunningCountAsync(job.Id), Times.Once);
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(It.IsAny<Job>(), It.IsAny<CancellationToken>()), Times.Never);
        _jobRepoMock.Verify(r => r.Update(It.IsAny<Job>()), Times.Never);
    }

    /// <summary>
    /// Verifies that a <see cref="ConcurrencyException"/> thrown for one job (claimed by another scheduler instance)
    /// is swallowed and the remaining due jobs in the batch still execute.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_WhenJobClaimedElsewhere_SwallowsExceptionAndExecutesRemainingJobs()
    {
        // Arrange
        var jobA = CreateValidJob("job-a");
        var jobB = CreateValidJob("job-b");
        SetupDueJobs(jobA, jobB);
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(jobA, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConcurrencyException(jobA.Id, 1, 1));
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(jobB, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateExecution(jobB));

        // Act
        var executions = await CreateService().ExecuteDueJobsAsync();

        // Assert
        executions.Should().ContainSingle().Which.JobId.Should().Be(jobB.Id);
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(jobB, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Verifies that an unexpected exception thrown while executing one due job is contained and the next job in the batch still executes.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_WhenJobThrows_ContinuesWithRemainingJobs()
    {
        // Arrange
        var jobA = CreateValidJob("job-a");
        var jobB = CreateValidJob("job-b");
        SetupDueJobs(jobA, jobB);
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(jobA, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("handler exploded"));
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(jobB, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateExecution(jobB));

        // Act
        var executions = await CreateService().ExecuteDueJobsAsync();

        // Assert
        executions.Should().ContainSingle().Which.JobId.Should().Be(jobB.Id);
        _executorServiceMock.Verify(e => e.ExecuteJobAsync(jobB, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Verifies that after a successful run a job without a time zone gets its <see cref="Job.NextExecutionAt"/>
    /// recomputed from the current UTC time and persisted.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_AfterSuccess_RecomputesNextExecutionFromUtcNow()
    {
        // Arrange
        var job = CreateValidJob();
        job.NextExecutionAt = DateTime.UtcNow.AddMinutes(-1);
        var nextRun = DateTime.UtcNow.AddHours(1);
        DateTime? capturedBase = null;
        SetupDueJobs(job);
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(job, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateExecution(job));
        _cronServiceMock.Setup(c => c.GetNextExecutionTime(job.CronExpression, It.IsAny<DateTime?>()))
            .Callback<string, DateTime?>((_, baseTime) => capturedBase = baseTime)
            .Returns(nextRun);

        // Act
        var before = DateTime.UtcNow;
        await CreateService().ExecuteDueJobsAsync();
        var after = DateTime.UtcNow;

        // Assert
        capturedBase.Should().NotBeNull();
        capturedBase!.Value.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
        job.NextExecutionAt.Should().Be(nextRun);
        _jobRepoMock.Verify(r => r.Update(job), Times.Once);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Once);
    }

    /// <summary>
    /// Verifies that after a successful run a job with a time zone gets its <see cref="Job.NextExecutionAt"/>
    /// recomputed through the zoned cron calculation from the current UTC time, and not the plain UTC calculation.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_AfterSuccessWithTimeZone_RecomputesNextExecutionInZone()
    {
        // Arrange
        var job = CreateValidJob();
        job.TimeZoneId = "Europe/Berlin";
        job.NextExecutionAt = DateTime.UtcNow.AddMinutes(-1);
        var nextRun = DateTime.UtcNow.AddHours(1);
        SetupDueJobs(job);
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(job, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateExecution(job));
        _cronServiceMock.Setup(c => c.GetNextExecutionTimeInZone(job.CronExpression, job.TimeZoneId, It.IsAny<DateTime?>()))
            .Returns(nextRun);

        // Act
        var before = DateTime.UtcNow;
        await CreateService().ExecuteDueJobsAsync();
        var after = DateTime.UtcNow;

        // Assert
        _cronServiceMock.Verify(c => c.GetNextExecutionTimeInZone(
            job.CronExpression, job.TimeZoneId,
            It.Is<DateTime?>(b => b >= before && b <= after)), Times.Once);
        _cronServiceMock.Verify(c => c.GetNextExecutionTime(It.IsAny<string>(), It.IsAny<DateTime?>()), Times.Never);
        job.NextExecutionAt.Should().Be(nextRun);
        _jobRepoMock.Verify(r => r.Update(job), Times.Once);
    }

    /// <summary>
    /// Verifies that a job the executor leaves in <see cref="JobStatus.FailedPermanently"/> keeps its
    /// <see cref="Job.NextExecutionAt"/> and is not rescheduled or persisted again.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecuteDueJobsAsync_WhenJobEndsFailedPermanently_DoesNotReschedule()
    {
        // Arrange
        var job = CreateValidJob();
        var originalNextExecution = DateTime.UtcNow.AddMinutes(-1);
        job.NextExecutionAt = originalNextExecution;
        SetupDueJobs(job);
        _executorServiceMock.Setup(e => e.ExecuteJobAsync(job, It.IsAny<CancellationToken>()))
            .Callback<Job, CancellationToken>((j, _) => j.Status = JobStatus.FailedPermanently)
            .ReturnsAsync(CreateExecution(job, ExecutionStatus.Failed));

        // Act
        var executions = await CreateService().ExecuteDueJobsAsync();

        // Assert
        executions.Should().ContainSingle();
        job.Status.Should().Be(JobStatus.FailedPermanently);
        job.NextExecutionAt.Should().Be(originalNextExecution);
        _cronServiceMock.Verify(c => c.GetNextExecutionTime(It.IsAny<string>(), It.IsAny<DateTime?>()), Times.Never);
        _cronServiceMock.Verify(c => c.GetNextExecutionTimeInZone(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>()), Times.Never);
        _jobRepoMock.Verify(r => r.Update(It.IsAny<Job>()), Times.Never);
        _jobRepoMock.Verify(r => r.SaveChangesAsync(), Times.Never);
    }

    /// <summary>
    /// Configures the repositories and concurrency manager so that the given jobs are returned as due and allowed to run.
    /// </summary>
    /// <param name="jobs">The jobs to report as due.</param>
    private void SetupDueJobs(params Job[] jobs)
    {
        _jobRepoMock.Setup(r => r.GetScheduledJobsForExecutionAsync()).ReturnsAsync(jobs.ToList());
        _jobRepoMock.Setup(r => r.GetMisfiredJobsAsync()).ReturnsAsync(new List<Job>());
        foreach (var job in jobs)
            _concurrencyManagerMock.Setup(c => c.CanExecuteAsync(job)).ReturnsAsync(true);
    }

    /// <summary>
    /// Creates an execution record for the given job, used as the result of a mocked executor call.
    /// </summary>
    /// <param name="job">The job the execution belongs to.</param>
    /// <param name="status">The execution status to report.</param>
    /// <returns>A new <see cref="JobExecution"/> for the job.</returns>
    private static JobExecution CreateExecution(Job job, ExecutionStatus status = ExecutionStatus.Success) => new()
    {
        Id = Guid.NewGuid(),
        JobId = job.Id,
        Status = status,
        CompletedAt = DateTime.UtcNow
    };

    /// <summary>
    /// Mirrors the repository: a misfired job is returned by both the due query and the misfired query.
    /// </summary>
    /// <param name="job">The job to return from both queries.</param>
    private void SetupDueAndMisfired(Job job)
    {
        _jobRepoMock.Setup(r => r.GetScheduledJobsForExecutionAsync()).ReturnsAsync(new List<Job> { job });
        _jobRepoMock.Setup(r => r.GetMisfiredJobsAsync()).ReturnsAsync(new List<Job> { job });
        _concurrencyManagerMock.Setup(c => c.CanExecuteAsync(job)).ReturnsAsync(true);
    }

    /// <summary>
    /// Makes the cron service mock compute real next occurrences so that assertions on NextExecutionAt test actual cron arithmetic.
    /// </summary>
    private void UseRealNextExecutionTimes() =>
        _cronServiceMock.Setup(c => c.GetNextExecutionTime(It.IsAny<string>(), It.IsAny<DateTime?>()))
            .Returns<string, DateTime?>((cron, baseTime) => RealCronService.GetNextExecutionTime(cron, baseTime));

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.GetJobDetailsAsync(Guid)"/> returns a job with its execution history.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task GetJobDetailsAsync_ReturnsJobWithExecutionHistory()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var job = CreateValidJob();
        job.Id = jobId;
        var execution = new JobExecution
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            Status = ExecutionStatus.Success,
            CompletedAt = DateTime.UtcNow
        };

        _jobRepoMock.Setup(r => r.GetByIdAsync(jobId)).ReturnsAsync(job);
        _executionRepoMock.Setup(r => r.GetExecutionsByJobAsync(jobId))
            .ReturnsAsync(new List<JobExecution> { execution });

        var service = CreateService();

        // Act
        var result = await service.GetJobDetailsAsync(jobId);

        // Assert
        result.Should().NotBeNull();
        result!.Job.Id.Should().Be(jobId);
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.GetJobDetailsAsync(Guid)"/> returns null when the job does not exist.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task GetJobDetailsAsync_WithNonexistentJob_ThrowsJobNotFoundException()
    {
        // Arrange
        _jobRepoMock.Setup(r => r.GetByIdAsync(It.IsAny<Guid>())).ReturnsAsync((Job?)null);
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<JobNotFoundException>(() => service.GetJobDetailsAsync(Guid.NewGuid()));
    }

    /// <summary>
    /// Verifies that <see cref="JobSchedulerService.ProcessRetriesAsync()"/> triggers retries for failed executions when appropriate.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ProcessRetriesAsync_RetriesFailedExecutions()
    {
        // Arrange
        var failedExecution = new JobExecution
        {
            Id = Guid.NewGuid(),
            JobId = Guid.NewGuid(),
            Status = ExecutionStatus.Failed,
            AttemptNumber = 1,
            IsRetryable = true,
            CompletedAt = DateTime.UtcNow.AddSeconds(-10)
        };

        var job = CreateValidJob();
        job.Id = failedExecution.JobId;

        _executionRepoMock.Setup(r => r.GetFailedExecutionsRequiringRetryAsync())
            .ReturnsAsync(new List<JobExecution> { failedExecution });
        _jobRepoMock.Setup(r => r.GetByIdAsync(job.Id)).ReturnsAsync(job);
        _retryServiceMock.Setup(r => r.ShouldRetryAsync(job, failedExecution))
            .ReturnsAsync(true);

        var retryExecution = new JobExecution
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 2,
            Status = ExecutionStatus.Success
        };
        _concurrencyManagerMock.Setup(c => c.CanExecuteAsync(job)).ReturnsAsync(true);
        _executorServiceMock.Setup(e => e.ExecuteRetryAsync(job, failedExecution, It.IsAny<CancellationToken>()))
            .ReturnsAsync(retryExecution);

        var service = CreateService();

        // Act
        var retries = await service.ProcessRetriesAsync();

        // Assert
        _retryServiceMock.Verify(r => r.ShouldRetryAsync(job, failedExecution), Times.Once);
        _executorServiceMock.Verify(e => e.ExecuteRetryAsync(job, failedExecution, It.IsAny<CancellationToken>()), Times.Once);
        failedExecution.IsRetryable.Should().BeFalse();
        retries.Should().ContainSingle().Which.Should().BeSameAs(retryExecution);
    }

    /// <summary>
    /// Handler that counts invocations and can be told to fail, used by the <c>ProcessRetriesAsync</c> tests
    /// that run against a real in-memory store.
    /// </summary>
    private sealed class CountingRetryHandler : IJobHandler
    {
        public static int Invocations;
        public static bool FailRuns;

        public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Invocations);
            if (FailRuns)
                throw new InvalidOperationException("Simulated handler failure");

            return Task.FromResult("ok");
        }
    }

    private static void ResetCountingRetryHandler(bool failRuns)
    {
        CountingRetryHandler.Invocations = 0;
        CountingRetryHandler.FailRuns = failRuns;
    }

    private static (JobSchedulerService Service, JobRepository Jobs, ExecutionRepository Executions, JobSchedulerContext Context) CreateRealStack()
    {
        var options = new DbContextOptionsBuilder<JobSchedulerContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new JobSchedulerContext(options);
        var jobRepository = new JobRepository(context);
        var executionRepository = new ExecutionRepository(context);
        var concurrencyManager = new ConcurrencyManager(executionRepository);
        var executor = new JobExecutorService(jobRepository, executionRepository, concurrencyManager);
        var service = new JobSchedulerService(
            jobRepository,
            executionRepository,
            executor,
            new CronExpressionService(),
            new RetryService(jobRepository, executionRepository),
            concurrencyManager);

        return (service, jobRepository, executionRepository, context);
    }

    /// <summary>
    /// Verifies that after <see cref="JobSchedulerService.ProcessRetriesAsync()"/> no execution is left in
    /// <see cref="ExecutionStatus.Running"/> without the handler having run, so a
    /// <c>DisallowConcurrentExecution</c> job is not blocked by a placeholder row.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ProcessRetriesAsync_AfterRetry_LeavesNoRunningExecutionsAndRunsHandlerOnce()
    {
        // Arrange
        ResetCountingRetryHandler(failRuns: false);
        var (service, jobs, executions, context) = CreateRealStack();
        await using var _ = context;

        var job = CreateValidJob();
        job.HandlerType = typeof(CountingRetryHandler).AssemblyQualifiedName!;
        job.DisallowConcurrentExecution = true;
        job.MaxRetries = 1;
        job.RetryBackoffSeconds = 1;
        await jobs.AddAsync(job);
        await jobs.SaveChangesAsync();

        var failed = new JobExecution
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            Status = ExecutionStatus.Failed,
            AttemptNumber = 1,
            IsRetryable = true,
            ExecutorName = "test-executor",
            StartedAt = DateTime.UtcNow.AddSeconds(-20),
            CompletedAt = DateTime.UtcNow.AddSeconds(-10)
        };
        await executions.AddAsync(failed);
        await executions.SaveChangesAsync();

        // Act
        var retries = await service.ProcessRetriesAsync();
        var secondTick = await service.ProcessRetriesAsync();

        // Assert
        CountingRetryHandler.Invocations.Should().Be(1);
        retries.Should().ContainSingle().Which.AttemptNumber.Should().Be(2);
        secondTick.Should().BeEmpty();
        (await executions.GetRunningExecutionsAsync()).Should().BeEmpty();
        (await executions.GetConcurrentRunningCountAsync()).Should().Be(0);
        (await executions.GetCurrentlyRunningCountAsync(job.Id)).Should().Be(0);
    }

    /// <summary>
    /// Verifies that a failed execution is resumed at most once: after a retry is taken, the original failure is
    /// no longer returned by <see cref="IExecutionRepository.GetFailedExecutionsRequiringRetryAsync"/> and later ticks
    /// do not invoke the handler again.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ProcessRetriesAsync_FailedRetry_IsNotResumedAgainOnLaterTicks()
    {
        // Arrange
        ResetCountingRetryHandler(failRuns: true);
        var (service, jobs, executions, context) = CreateRealStack();
        await using var _ = context;

        var job = CreateValidJob();
        job.HandlerType = typeof(CountingRetryHandler).AssemblyQualifiedName!;
        job.MaxRetries = 1;
        job.RetryBackoffSeconds = 1;
        await jobs.AddAsync(job);
        await jobs.SaveChangesAsync();

        var failed = new JobExecution
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            Status = ExecutionStatus.Failed,
            AttemptNumber = 1,
            IsRetryable = true,
            ExecutorName = "test-executor",
            StartedAt = DateTime.UtcNow.AddSeconds(-20),
            CompletedAt = DateTime.UtcNow.AddSeconds(-10)
        };
        await executions.AddAsync(failed);
        await executions.SaveChangesAsync();

        // Act
        var firstTick = await service.ProcessRetriesAsync();
        var failedAfterFirstTick = await executions.GetFailedExecutionsRequiringRetryAsync();
        await service.ProcessRetriesAsync();
        await service.ProcessRetriesAsync();

        // Assert
        firstTick.Should().ContainSingle().Which.AttemptNumber.Should().Be(2);
        failedAfterFirstTick.Should().NotContain(e => e.Id == failed.Id);
        CountingRetryHandler.Invocations.Should().Be(1);
        (await jobs.GetByIdAsync(job.Id))!.Status.Should().Be(JobStatus.FailedPermanently);
        (await executions.GetRunningExecutionsAsync()).Should().BeEmpty();
    }
}
