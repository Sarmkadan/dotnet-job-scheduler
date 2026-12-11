#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using JobScheduler.Core.Constants;
using JobScheduler.Core.Controllers;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Domain.Models;
using JobScheduler.Core.Exceptions;

namespace JobScheduler.Core.Services;

/// <summary>
/// Central orchestrator for the job scheduler system.
/// Manages job scheduling, execution, retries, and monitoring.
/// </summary>
public sealed class JobSchedulerService
{
    private readonly IJobRepository _jobRepository;
    private readonly IExecutionRepository _executionRepository;
    private readonly JobExecutorService _executorService;
    private readonly CronExpressionService _cronService;
    private readonly RetryService _retryService;
    private readonly ConcurrencyManager _concurrencyManager;
    private readonly ILogger<JobSchedulerService> _logger;
    private readonly JobHandlerRegistry? _handlerRegistry;

    /// <summary>Default limit for execution history records</summary>
    private const int DefaultExecutionHistoryLimit = 20;

    /// <summary>Default page number for job listings</summary>
    private const int DefaultJobPageNumber = 1;

    /// <summary>Default page size for job listings</summary>
    private const int DefaultJobPageSize = 10;

    /// <summary>Default page number for job execution listings</summary>
    private const int DefaultJobExecutionPageNumber = 1;

    /// <summary>Default page size for job execution listings</summary>
    private const int DefaultJobExecutionPageSize = 20;

    /// <summary>Default limit for recent failed executions</summary>
    private const int DefaultRecentFailedExecutionsLimit = 50;

    /// <summary>Default count for slowest jobs retrieval</summary>
    private const int DefaultSlowestJobsCount = 10;

    /// <summary>Default count for most failing jobs retrieval</summary>
    private const int DefaultMostFailingJobsCount = 10;

    /// <exception cref="ArgumentNullException">Thrown when a required dependency is null.</exception>
    public JobSchedulerService(
        IJobRepository jobRepository,
        IExecutionRepository executionRepository,
        JobExecutorService executorService,
        CronExpressionService cronService,
        RetryService retryService,
        ConcurrencyManager concurrencyManager,
        ILogger<JobSchedulerService>? logger = null)
        : this(jobRepository, executionRepository, executorService, cronService, retryService, concurrencyManager, logger, null)
    {
    }

    /// <summary>
    /// Creates the scheduler service, validating new jobs' handler types against <paramref name="handlerRegistry"/>
    /// when unregistered handler types are disallowed.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when a required dependency is null.</exception>
    public JobSchedulerService(
        IJobRepository jobRepository,
        IExecutionRepository executionRepository,
        JobExecutorService executorService,
        CronExpressionService cronService,
        RetryService retryService,
        ConcurrencyManager concurrencyManager,
        ILogger<JobSchedulerService>? logger,
        JobHandlerRegistry? handlerRegistry)
    {
        ArgumentNullException.ThrowIfNull(jobRepository);
        ArgumentNullException.ThrowIfNull(executionRepository);
        ArgumentNullException.ThrowIfNull(executorService);
        ArgumentNullException.ThrowIfNull(cronService);
        ArgumentNullException.ThrowIfNull(retryService);
        ArgumentNullException.ThrowIfNull(concurrencyManager);

        _jobRepository = jobRepository;
        _executionRepository = executionRepository;
        _executorService = executorService;
        _cronService = cronService;
        _retryService = retryService;
        _concurrencyManager = concurrencyManager;
        _logger = logger ?? NullLogger<JobSchedulerService>.Instance;
        _handlerRegistry = handlerRegistry;
    }

    /// <summary>
    /// Creates and schedules a new job.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="job"/> is null.</exception>
    /// <exception cref="JobValidationException">Thrown when the job configuration is invalid.</exception>
    public async Task<Job> CreateJobAsync(Job job, string? createdBy = null)
    {
        ArgumentNullException.ThrowIfNull(job);

        // Validate the job configuration (includes the retry policy)
        job.EnsureValid();

        // Reject an unknown handler now rather than failing every run.
        ValidateHandlerType(job.HandlerType);

        // Parse the cron expression now so a bad schedule is rejected at registration,
        // not on the first tick. ParseCronExpression throws a CronExpressionException that
        // names the expression and the parser's reason, unlike the bool-returning IsValidCronExpression.
        _cronService.ParseCronExpression(job.CronExpression);

        // Check for duplicate job name
        var existingJob = await _jobRepository.GetByNameAsync(job.Name);
        if (existingJob is not null)
            throw new JobValidationException($"Job with name '{job.Name}' already exists", nameof(job.Name));

        // Check for duplicate job ID
        var existingJobById = await _jobRepository.GetByIdAsync(job.Id);
        if (existingJobById is not null)
            throw new JobValidationException($"Job with Id '{job.Id}' already exists", nameof(job.Id));

        // Set job properties
        job.CreatedBy = createdBy;
        job.Status = JobStatus.Scheduled;
        job.NextExecutionAt = string.IsNullOrWhiteSpace(job.TimeZoneId)
            ? _cronService.GetNextExecutionTime(job.CronExpression)
            : _cronService.GetNextExecutionTimeInZone(job.CronExpression, job.TimeZoneId);

        // Save the job
        await _jobRepository.AddAsync(job);
        await _jobRepository.SaveChangesAsync();

        SchedulerLog.JobScheduled(_logger, job.Id, job.Name, job.NextExecutionAt);

        return job;
    }

    /// <summary>
    /// Processes scheduled jobs that are due for execution.
    /// </summary>
    public async Task<IEnumerable<JobExecution>> ExecuteDueJobsAsync(CancellationToken cancellationToken = default)
    {
        var dueJobs = await _jobRepository.GetScheduledJobsForExecutionAsync();
        var misfiredJobs = await _jobRepository.GetMisfiredJobsAsync();
        // Every misfired job is also returned by GetScheduledJobsForExecutionAsync. Misfired jobs are
        // handled only in the misfire loop below, so they are excluded here to avoid firing them twice
        // and bypassing their MisfirePolicy.
        var misfiredIds = misfiredJobs.Select(j => j.Id).ToHashSet();
        var executions = new List<JobExecution>();

        // Process regular due jobs first
        foreach (var job in dueJobs)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            if (misfiredIds.Contains(job.Id))
                continue;

            try
            {
                // Check if job can execute based on concurrency and job-specific constraints
                if (!await _concurrencyManager.CanExecuteAsync(job))
                {
                    SchedulerLog.JobSkippedConcurrencyLimit(_logger, job.Id);
                    continue;
                }

                // Additional check using job's CanExecuteNow method for immediate execution validation
                var currentRunningCount = await _executionRepository.GetCurrentlyRunningCountAsync(job.Id);
                if (!job.CanExecuteNow(currentRunningCount))
                {
                    SchedulerLog.JobSkippedStateConstraint(_logger, job.Id, job.IsActive, job.Status == JobStatus.Suspended, currentRunningCount);
                    continue;
                }

                var execution = await _executorService.ExecuteJobAsync(job, cancellationToken);
                executions.Add(execution);

                // Schedule next execution
                if (job.IsActive && job.Status != JobStatus.FailedPermanently)
                {
                    job.NextExecutionAt = string.IsNullOrWhiteSpace(job.TimeZoneId)
                        ? _cronService.GetNextExecutionTime(job.CronExpression, DateTime.UtcNow)
                        : _cronService.GetNextExecutionTimeInZone(job.CronExpression, job.TimeZoneId, DateTime.UtcNow);
                    _jobRepository.Update(job);
                    await _jobRepository.SaveChangesAsync();
                }
            }
            catch (ConcurrencyException ex)
            {
                // ConcurrencyException means another scheduler instance claimed this job.
                // This is expected in a distributed environment and should not be treated as an error.
                SchedulerLog.JobSkippedClaimedElsewhere(_logger, ex, job.Id);
            }
            catch (Exception ex)
            {
                SchedulerLog.JobDueFailed(_logger, ex, job.Id);
            }
        }

        // Process misfired jobs with misfire policy
        foreach (var job in misfiredJobs)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            try
            {
                if (!await _concurrencyManager.CanExecuteAsync(job))
                {
                    SchedulerLog.JobSkippedConcurrencyLimit(_logger, job.Id);
                    continue;
                }

                // Additional check using job's CanExecuteNow method for immediate execution validation
                var currentRunningCount = await _executionRepository.GetCurrentlyRunningCountAsync(job.Id);
                if (!job.CanExecuteNow(currentRunningCount))
                {
                    SchedulerLog.JobSkippedStateConstraint(_logger, job.Id, job.IsActive, job.Status == JobStatus.Suspended, currentRunningCount);
                    continue;
                }

                // Apply misfire policy
                switch (job.MisfirePolicy)
                {
                    case MisfirePolicy.FireOnceNow:
                        SchedulerLog.JobMisfiredFireOnceNow(_logger, job.Id, job.Name);
                        var execution = await _executorService.ExecuteJobAsync(job, cancellationToken);
                        executions.Add(execution);
                        break;

                    case MisfirePolicy.SkipToNext:
                        SchedulerLog.JobMisfiredSkipToNext(_logger, job.Id, job.Name);
                        break;

                    case MisfirePolicy.FireAll:
                        SchedulerLog.JobMisfiredFireAll(_logger, job.Id, job.Name);
                        // For FireAll, we execute once now and schedule the next occurrence
                        var fireAllExecution = await _executorService.ExecuteJobAsync(job, cancellationToken);
                        executions.Add(fireAllExecution);
                        break;
                }

                // Move the job past its missed slot, otherwise it stays misfired and is handled again on the next tick.
                // The next occurrence is computed from now so that SkipToNext skips every missed occurrence.
                job.NextExecutionAt = string.IsNullOrWhiteSpace(job.TimeZoneId)
                    ? _cronService.GetNextExecutionTime(job.CronExpression, DateTime.UtcNow)
                    : _cronService.GetNextExecutionTimeInZone(job.CronExpression, job.TimeZoneId, DateTime.UtcNow);
                _jobRepository.Update(job);
                await _jobRepository.SaveChangesAsync();
            }
            catch (ConcurrencyException ex)
            {
                SchedulerLog.JobSkippedClaimedElsewhere(_logger, ex, job.Id);
            }
            catch (Exception ex)
            {
                SchedulerLog.MisfiredJobFailed(_logger, ex, job.Id);
            }
        }

        return executions;
    }

    /// <summary>
    /// Processes failed executions that are eligible for retry.
    /// </summary>
    public async Task<IEnumerable<JobExecution>> ProcessRetriesAsync()
    {
        var failedExecutions = await _executionRepository.GetFailedExecutionsRequiringRetryAsync();
        var retryExecutions = new List<JobExecution>();

        foreach (var failedExecution in failedExecutions)
        {
            var job = await _jobRepository.GetByIdAsync(failedExecution.JobId);
            if (job is null)
                continue;

            if (!await _retryService.ShouldRetryAsync(job, failedExecution))
            {
                job.Status = JobStatus.FailedPermanently;
                _jobRepository.Update(job);
                await _jobRepository.SaveChangesAsync();
                continue;
            }

            var nextRetryTime = _retryService.CalculateNextRetryTime(job, failedExecution);
            if (nextRetryTime > DateTime.UtcNow)
                continue;

            // Skip (without claiming) when the job cannot run now; the failure stays eligible for the next tick.
            if (!await _concurrencyManager.CanExecuteAsync(job))
                continue;

            // Claim the failure before running the retry so it is never resumed twice.
            failedExecution.IsRetryable = false;
            _executionRepository.Update(failedExecution);
            await _executionRepository.SaveChangesAsync();

            var retryExecution = await _executorService.ExecuteRetryAsync(job, failedExecution);
            retryExecutions.Add(retryExecution);
        }

        return retryExecutions;
    }

    /// <summary>
    /// Updates a job's schedule (cron expression).
    /// </summary>
    /// <exception cref="JobNotFoundException">Thrown when the job does not exist.</exception>
    /// <exception cref="CronExpressionException">Thrown when the cron expression is invalid.</exception>
    public async Task<Job> UpdateJobScheduleAsync(Guid jobId, string newCronExpression, string? changedBy = null)
    {
        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            throw new JobNotFoundException(jobId);

        if (string.IsNullOrWhiteSpace(newCronExpression))
            throw new ArgumentException("New cron expression cannot be null or whitespace.", nameof(newCronExpression));

        if (!_cronService.IsValidCronExpression(newCronExpression))
            throw new CronExpressionException(newCronExpression, "Invalid cron expression");

        var oldCron = job.CronExpression;
        job.CronExpression = newCronExpression;
        job.NextExecutionAt = ComputeNextExecution(job, DateTime.UtcNow);
        job.MarkAsUpdated(changedBy);

        _jobRepository.Update(job);

        // Persist schedule history
        var history = JobScheduleHistory.CreateCronChange(jobId, oldCron, newCronExpression, changedBy);
        await _jobRepository.AddScheduleHistoryAsync(history);

        await _jobRepository.SaveChangesAsync();

        SchedulerLog.JobScheduleUpdated(_logger, jobId, oldCron, newCronExpression);

        return job;
    }

    /// <summary>
    /// Computes the next execution time for a job, respecting its timezone if configured.
    /// </summary>
    /// <param name="job">The job to compute the next execution for.</param>
    /// <param name="fromUtc">Optional reference time in UTC. Defaults to <see cref="DateTime.UtcNow"/>.</param>
    /// <returns>The next execution time in UTC.</returns>
    private DateTime ComputeNextExecution(Job job, DateTime? fromUtc = null)
    {
        return string.IsNullOrWhiteSpace(job.TimeZoneId)
            ? _cronService.GetNextExecutionTime(job.CronExpression, fromUtc)
            : _cronService.GetNextExecutionTimeInZone(job.CronExpression, job.TimeZoneId, fromUtc);
    }

    /// <summary>
    /// Suspends a job to prevent further execution.
    /// </summary>
    /// <exception cref="JobNotFoundException">Thrown when the job does not exist.</exception>
    public async Task<Job> SuspendJobAsync(Guid jobId, string? reason = null, string? suspendedBy = null)
    {
        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            throw new JobNotFoundException(jobId);

        if (!string.IsNullOrEmpty(reason) && string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Reason cannot be an empty or whitespace string if provided.", nameof(reason));

        var oldStatus = job.Status;
        job.Status = JobStatus.Suspended;
        job.MarkAsUpdated(suspendedBy);

        _jobRepository.Update(job);
        await _jobRepository.SaveChangesAsync();

        SchedulerLog.JobSuspended(_logger, jobId, reason ?? "Not specified");

        return job;
    }

    /// <summary>
    /// Resumes a suspended job.
    /// </summary>
    /// <exception cref="JobNotFoundException">Thrown when the job does not exist.</exception>
    public async Task<Job> ResumeJobAsync(Guid jobId, string? resumedBy = null)
    {
        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            throw new JobNotFoundException(jobId);

        if (!string.IsNullOrEmpty(resumedBy) && string.IsNullOrWhiteSpace(resumedBy))
            throw new ArgumentException("ResumedBy cannot be an empty or whitespace string if provided.", nameof(resumedBy));

        job.Status = JobStatus.Scheduled;
        job.NextExecutionAt = string.IsNullOrWhiteSpace(job.TimeZoneId)
            ? _cronService.GetNextExecutionTime(job.CronExpression)
            : _cronService.GetNextExecutionTimeInZone(job.CronExpression, job.TimeZoneId);
        job.MarkAsUpdated(resumedBy);

        _jobRepository.Update(job);
        await _jobRepository.SaveChangesAsync();

        SchedulerLog.JobResumed(_logger, jobId);

        return job;
    }

    /// <summary>
    /// Deletes a job and all associated executions.
    /// </summary>
    /// <exception cref="JobNotFoundException">Thrown when the job does not exist.</exception>
    public async Task DeleteJobAsync(Guid jobId)
    {
        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            throw new JobNotFoundException(jobId);

        _jobRepository.Remove(job);
        await _jobRepository.SaveChangesAsync();

        SchedulerLog.JobDeleted(_logger, jobId);
    }

    /// <summary>
    /// Gets detailed information about a job.
    /// </summary>
    /// <exception cref="JobNotFoundException">Thrown when the job does not exist.</exception>
    public async Task<JobDetailsDto> GetJobDetailsAsync(Guid jobId)
    {
        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            throw new JobNotFoundException(jobId);

        var executions = await _executionRepository.GetExecutionsByJobAsync(jobId);
        var stats = await _executorService.GetExecutionStatisticsAsync(jobId);

        return new JobDetailsDto
        {
            Job = job,
            ExecutionStatistics = stats,
            LastExecution = executions.FirstOrDefault(),
            TotalExecutions = executions.Count(),
            NextScheduledTime = job.NextExecutionAt
        };
    }

    /// <summary>
    /// Gets system-wide scheduler statistics.
    /// </summary>
    public async Task<SchedulerStatisticsDto> GetSchedulerStatisticsAsync()
    {
        var allJobs = await _jobRepository.GetAllAsync();
        var runningExecutions = await _executionRepository.GetRunningExecutionsAsync();
        var concurrencyStats = _concurrencyManager.GetConcurrencyStats();

        var allExecutions = await _executionRepository.GetAllAsync();
        var successfulExecutions = allExecutions.Where(e => e.Status == ExecutionStatus.Success).ToList();

        return new SchedulerStatisticsDto
        {
            TotalJobs = allJobs.Count(),
            ActiveJobs = allJobs.Count(j => j.IsActive),
            RunningExecutions = runningExecutions.Count(),
            TotalExecutions = allJobs.Sum(j => j.TotalExecutions),
            SuccessfulExecutions = allJobs.Sum(j => j.SuccessfulExecutions),
            FailedExecutions = allJobs.Sum(j => j.FailedExecutions),
            AverageSuccessRate = allJobs.Any() ? allJobs.Average(j => j.GetSuccessRate()) : 0,
            AverageExecutionTimeMs = successfulExecutions.Any() ? (long)successfulExecutions.Average(e => e.DurationMilliseconds) : 0,
            ConcurrencyStats = concurrencyStats
        };
    }

    /// <summary>
    /// Alias for <see cref="GetSchedulerStatisticsAsync"/> used by dashboard and health endpoints.
    /// </summary>
    public Task<SchedulerStatisticsDto> GetSystemStatisticsAsync() => GetSchedulerStatisticsAsync();

    /// <summary>
    /// Returns the most recent execution records for a job, newest first.
    /// </summary>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="limit">Maximum number of records to return. Defaults to 20.</param>
    /// <exception cref="JobNotFoundException">Thrown when the job does not exist.</exception>
    public async Task<IEnumerable<JobExecution>> GetExecutionHistoryAsync(Guid jobId, int limit = DefaultExecutionHistoryLimit)
    {
        if (limit <= 0)
            limit = DefaultExecutionHistoryLimit;

        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            throw new JobNotFoundException(jobId);

        var executions = await _executionRepository.GetExecutionsByJobAsync(jobId);
        return executions.Take(limit);
    }

    /// <summary>
    /// Retrieves a single job by ID, or null if it does not exist.
    /// </summary>
    public Task<Job?> GetJobByIdAsync(Guid jobId) => _jobRepository.GetByIdAsync(jobId);

    /// <summary>
    /// Retrieves a page of jobs, optionally filtered by status.
    /// </summary>
    public async Task<IEnumerable<Job>> GetJobsAsync(JobStatus? status, int pageNumber = DefaultJobPageNumber, int pageSize = DefaultJobPageSize)
    {
        var jobs = status.HasValue
            ? await _jobRepository.GetJobsByStatusAsync(status.Value)
            : await _jobRepository.GetAllAsync();

        if (pageNumber < 1)
            pageNumber = DefaultJobPageNumber;
        if (pageSize < 1)
            pageSize = DefaultJobPageSize;

        return jobs
            .OrderByDescending(j => j.CreatedAt)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize);
    }

    /// <summary>
    /// Counts jobs, optionally filtered by status.
    /// </summary>
    public async Task<int> GetTotalJobCountAsync(JobStatus? status)
    {
        var jobs = status.HasValue
            ? await _jobRepository.GetJobsByStatusAsync(status.Value)
            : await _jobRepository.GetAllAsync();

        return jobs.Count();
    }

    /// <summary>
    /// Updates an existing job's configuration from a create/update request.
    /// Returns null if the job does not exist.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> is null.</exception>
    /// <exception cref="JobValidationException">Thrown when the job configuration is invalid.</exception>
    public async Task<Job?> UpdateJobAsync(Guid jobId, CreateJobRequest request, string? updatedBy = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            return null;

        if (!_cronService.IsValidCronExpression(request.CronExpression))
            throw new CronExpressionException(request.CronExpression, "Invalid cron expression");

        job.Name = request.Name;
        job.Description = request.Description ?? string.Empty;
        job.CronExpression = request.CronExpression;
        job.TimeZoneId = request.TimeZoneId;
        job.HandlerType = request.HandlerType;
        job.HandlerParameters = request.HandlerParameters;
        job.Priority = request.Priority;
        job.MaxRetries = request.MaxRetries;
        job.RetryBackoffSeconds = request.RetryBackoffSeconds;
        job.ExecutionTimeoutSeconds = request.ExecutionTimeoutSeconds;
        job.MaxConcurrentExecutions = request.MaxConcurrentExecutions;
        job.IsActive = request.IsActive;

        // Validate the updated job configuration
        job.EnsureValid();
        ValidateHandlerType(job.HandlerType);

        job.NextExecutionAt = string.IsNullOrWhiteSpace(job.TimeZoneId)
            ? _cronService.GetNextExecutionTime(job.CronExpression)
            : _cronService.GetNextExecutionTimeInZone(job.CronExpression, job.TimeZoneId);

        job.MarkAsUpdated(updatedBy);

        _jobRepository.Update(job);
        await _jobRepository.SaveChangesAsync();

        SchedulerLog.JobUpdated(_logger, jobId);

        return job;
    }

    /// <summary>
    /// Checks a job's handler name before the job is stored. A registered name always passes. Other names are rejected
    /// when unregistered handlers are disallowed, and otherwise must resolve to a concrete <see cref="IJobHandler"/> type.
    /// </summary>
    /// <param name="handlerType">The job's <c>HandlerType</c> value.</param>
    /// <exception cref="JobValidationException">
    /// The name is not registered while unregistered handlers are disallowed, or it does not name a concrete <see cref="IJobHandler"/> type.
    /// </exception>
    private void ValidateHandlerType(string handlerType)
    {
        if (_handlerRegistry is null || _handlerRegistry.Resolve(handlerType) is not null)
            return;

        if (!_handlerRegistry.AllowUnregisteredHandlerTypes)
            throw new JobValidationException("HandlerType is not registered with AddJobHandler", nameof(Job.HandlerType));

        var resolved = JobExecutorService.ResolveHandlerType(handlerType);
        if (resolved is null || resolved.IsAbstract || resolved.IsInterface || !typeof(IJobHandler).IsAssignableFrom(resolved))
            throw new JobValidationException("HandlerType does not name a concrete IJobHandler type", nameof(Job.HandlerType));
    }

    /// <summary>
    /// Deletes a job and reports whether it existed.
    /// </summary>
    public async Task<bool> DeleteJobAsync(Guid jobId, string? deletedBy)
    {
        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            return false;

        _jobRepository.Remove(job);
        await _jobRepository.SaveChangesAsync();

        SchedulerLog.JobDeletedBy(_logger, jobId, deletedBy ?? "unknown");

        return true;
    }

    /// <summary>
    /// Immediately executes a job outside of its normal cron schedule.
    /// Returns null if the job does not exist.
    /// </summary>
    public async Task<JobExecution?> TriggerJobExecutionAsync(Guid jobId)
    {
        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            return null;

        return await _executorService.ExecuteJobAsync(job);
    }

    /// <summary>
    /// Retrieves a page of executions for a job, or null if the job does not exist.
    /// </summary>
    public async Task<IEnumerable<JobExecution>?> GetJobExecutionsAsync(Guid jobId, int pageNumber = DefaultJobExecutionPageNumber, int pageSize = DefaultJobExecutionPageSize)
    {
        var job = await _jobRepository.GetByIdAsync(jobId);
        if (job is null)
            return null;

        if (pageNumber < 1)
            pageNumber = DefaultJobExecutionPageNumber;
        if (pageSize < 1)
            pageSize = DefaultJobExecutionPageSize;

        var executions = await _executionRepository.GetExecutionsByJobAsync(jobId);
        return executions.Skip((pageNumber - 1) * pageSize).Take(pageSize);
    }

    /// <summary>
    /// Counts executions recorded for a job.
    /// </summary>
    public async Task<int> GetJobExecutionCountAsync(Guid jobId)
    {
        var executions = await _executionRepository.GetExecutionsByJobAsync(jobId);
        return executions.Count();
    }

    /// <summary>
    /// Retrieves a single execution by ID, or null if it does not exist.
    /// </summary>
    public Task<JobExecution?> GetExecutionByIdAsync(Guid executionId) => _executionRepository.GetByIdAsync(executionId);

    /// <summary>
    /// Retrieves the most recent failed executions across all jobs, since the given cutoff.
    /// </summary>
    public async Task<IEnumerable<JobExecution>> GetRecentFailedExecutionsAsync(DateTime cutoffDate, int limit = DefaultRecentFailedExecutionsLimit)
    {
        var failed = await _executionRepository.GetExecutionsByStatusAsync(ExecutionStatus.Failed);
        return failed
            .Where(e => e.StartedAt >= cutoffDate)
            .OrderByDescending(e => e.StartedAt)
            .Take(limit);
    }

    /// <summary>
    /// Deletes execution records older than the given cutoff date.
    /// Returns the number of deleted records.
    /// </summary>
    public async Task<int> DeleteExecutionsOlderThanAsync(DateTime cutoffDate)
    {
        var oldExecutions = (await _executionRepository.FindAsync(e => e.StartedAt < cutoffDate)).ToList();
        if (oldExecutions.Count == 0)
            return 0;

        _executionRepository.RemoveRange(oldExecutions);
        await _executionRepository.SaveChangesAsync();

        return oldExecutions.Count;
    }

    /// <summary>
    /// Counts jobs currently in the Running state, used for live dashboard metrics.
    /// </summary>
    public Task<int> GetRunningJobCountAsync() => _executionRepository.GetConcurrentRunningCountAsync();

    /// <summary>
    /// Counts jobs in a failed state (Failed or FailedPermanently).
    /// </summary>
    public async Task<int> GetFailedJobCountAsync()
    {
        var failedJobs = await _jobRepository.GetFailedJobsAsync();
        return failedJobs.Count();
    }

    /// <summary>
    /// Returns a snapshot of job counts grouped by lifecycle state.
    /// </summary>
    public async Task<QueueStatus> GetQueueStatusAsync()
    {
        var allJobs = (await _jobRepository.GetAllAsync()).ToList();

        return new QueueStatus
        {
            PendingCount = allJobs.Count(j => j.Status == JobStatus.Pending || j.Status == JobStatus.Scheduled),
            RunningCount = allJobs.Count(j => j.Status == JobStatus.Running),
            FailedCount = allJobs.Count(j => j.Status == JobStatus.Failed || j.Status == JobStatus.FailedPermanently),
            CompletedCount = allJobs.Count(j => j.Status == JobStatus.Completed),
            SuspendedCount = allJobs.Count(j => j.Status == JobStatus.Suspended)
        };
    }

    /// <summary>
    /// Returns the number of jobs at each priority level.
    /// </summary>
    public async Task<Dictionary<string, int>> GetJobPriorityDistributionAsync()
    {
        var allJobs = await _jobRepository.GetAllAsync();

        return new Dictionary<string, int>
        {
            ["Critical"] = allJobs.Count(j => j.Priority == JobPriority.Critical),
            ["High"] = allJobs.Count(j => j.Priority == JobPriority.High),
            ["Normal"] = allJobs.Count(j => j.Priority == JobPriority.Normal),
            ["Low"] = allJobs.Count(j => j.Priority == JobPriority.Low)
        };
    }

    /// <summary>
    /// Returns the jobs with the highest average execution time.
    /// </summary>
    public async Task<List<JobPerformanceSummary>> GetSlowestJobsAsync(int count = DefaultSlowestJobsCount)
    {
        var allJobs = await _jobRepository.GetAllAsync();
        var allExecutions = await _executionRepository.GetAllAsync();
        var executionsByJob = allExecutions.GroupBy(e => e.JobId).ToDictionary(g => g.Key, g => g.ToList());

        var summaries = allJobs.Select(job =>
        {
            executionsByJob.TryGetValue(job.Id, out var jobExecutions);
            jobExecutions ??= new List<JobExecution>();

            return new JobPerformanceSummary
            {
                Id = job.Id,
                Name = job.Name,
                AverageExecutionTimeMs = jobExecutions.Count > 0 ? (long)jobExecutions.Average(e => e.DurationMilliseconds) : 0,
                MaxExecutionTimeMs = jobExecutions.Count > 0 ? jobExecutions.Max(e => e.DurationMilliseconds) : 0,
                TotalExecutions = job.TotalExecutions
            };
        });

        return summaries
            .OrderByDescending(s => s.AverageExecutionTimeMs)
            .Take(count)
            .ToList();
    }

    /// <summary>
    /// Returns the jobs with the highest number of failed executions.
    /// </summary>
    public async Task<List<Job>> GetMostFailingJobsAsync(int count = DefaultMostFailingJobsCount)
    {
        var allJobs = await _jobRepository.GetAllAsync();
        return allJobs
            .OrderByDescending(j => j.FailedExecutions)
            .Take(count)
            .ToList();
    }

    /// <summary>
    /// Verifies database connectivity by issuing a lightweight query.
    /// </summary>
    public async Task<bool> IsDatabaseConnectedAsync()
    {
        try
        {
            await _jobRepository.CountAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Validates all jobs in the repository, throwing a single JobValidationException that lists every invalid job.
    /// Each job is checked for field and retry policy rules and for a parseable cron expression.
    /// WHY: Reporting all bad jobs at once lets an operator fix the whole batch in one pass instead of restarting per error.
    /// </summary>
    /// <exception cref="JobValidationException">Thrown when any job in the repository is invalid.</exception>
    public async Task ValidateAllJobsAsync()
    {
        var allJobs = await _jobRepository.GetAllAsync();
        var validationErrors = new List<string>();

        foreach (var job in allJobs)
        {
            try
            {
                job.EnsureValid();
            }
            catch (JobValidationException ex)
            {
                validationErrors.Add($"Job {job.Id} ({job.Name}): {ex.Message}");
            }

            // A blank cron expression is already reported by EnsureValid above.
            if (string.IsNullOrWhiteSpace(job.CronExpression))
            {
                continue;
            }

            try
            {
                _cronService.ParseCronExpression(job.CronExpression);
            }
            catch (CronExpressionException ex)
            {
                validationErrors.Add($"Job {job.Id} ({job.Name}): {ex.Message}");
            }
        }

        if (validationErrors.Count > 0)
        {
            throw new JobValidationException($"Found {validationErrors.Count} invalid jobs:\n{string.Join("\n", validationErrors)}");
        }
    }

    /// <summary>
    /// Returns a concise, informative representation of the scheduler service.
    /// </summary>
    public override string ToString()
        => $"{nameof(JobSchedulerService)} {{ Job = n/a, ExecutionStatistics = n/a, LastExecution = n/a, TotalExecutions = n/a, NextScheduledTime = n/a, TotalJobs = n/a }}";
}

public sealed class JobDetailsDto
{
    /// <summary>
    /// Gets or sets the job entity.
    /// </summary>
    public Job Job { get; set; } = null!;

    /// <summary>
    /// Gets or sets the execution statistics for the job.
    /// </summary>
    public ExecutionStatistics ExecutionStatistics { get; set; } = null!;

    /// <summary>
    /// Gets or sets the last execution of the job.
    /// </summary>
    public JobExecution? LastExecution { get; set; }

    /// <summary>
    /// Gets or sets the total number of executions for the job.
    /// </summary>
    public int TotalExecutions { get; set; }

    /// <summary>
    /// Gets or sets the next scheduled time for the job.
    /// </summary>
    public DateTime? NextScheduledTime { get; set; }

    /// <summary>
    /// Returns a concise, informative representation of the job details.
    /// </summary>
    public override string ToString()
        => $"{nameof(JobDetailsDto)} {{ Job = {Job.Name}, TotalExecutions = {TotalExecutions}, NextScheduledTime = {NextScheduledTime} }}";
}

public sealed class SchedulerStatisticsDto
{
    /// <summary>
    /// Gets or sets the total number of jobs in the system.
    /// </summary>
    public int TotalJobs { get; set; }

    /// <summary>
    /// Gets or sets the number of active jobs (jobs with IsActive = true).
    /// </summary>
    public int ActiveJobs { get; set; }

    /// <summary>
    /// Gets or sets the number of currently running executions.
    /// </summary>
    public int RunningExecutions { get; set; }

    /// <summary>
    /// Gets or sets the total number of executions across all jobs.
    /// </summary>
    public int TotalExecutions { get; set; }

    /// <summary>
    /// Gets or sets the number of successful executions.
    /// </summary>
    public int SuccessfulExecutions { get; set; }

    /// <summary>
    /// Gets or sets the number of failed executions.
    /// </summary>
    public int FailedExecutions { get; set; }

    /// <summary>
    /// Gets or sets the average success rate across all jobs (0-100).
    /// </summary>
    public double AverageSuccessRate { get; set; }

    /// <summary>
    /// Gets or sets the average execution time in milliseconds for successful executions.
    /// </summary>
    public long AverageExecutionTimeMs { get; set; }

    /// <summary>
    /// Gets or sets concurrency statistics (job ID to running count mapping).
    /// </summary>
    public Dictionary<string, int> ConcurrencyStats { get; set; } = new();

    /// <summary>
    /// Returns a concise, informative representation of the scheduler statistics.
    /// </summary>
    public override string ToString()
        => $"{nameof(SchedulerStatisticsDto)} {{ TotalJobs = {TotalJobs}, ActiveJobs = {ActiveJobs}, RunningExecutions = {RunningExecutions}, TotalExecutions = {TotalExecutions}, SuccessfulExecutions = {SuccessfulExecutions}, FailedExecutions = {FailedExecutions}, AverageSuccessRate = {AverageSuccessRate:F2}%, AverageExecutionTimeMs = {AverageExecutionTimeMs} }}";
}

/// <summary>
/// Aggregated performance data for a single job, used by dashboard reporting.
/// </summary>
public sealed class JobPerformanceSummary
{
    /// <summary>
    /// Gets or sets the unique identifier of the job.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the name of the job.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the average execution time in milliseconds.
    /// </summary>
    public long AverageExecutionTimeMs { get; set; }

    /// <summary>
    /// Gets or sets the maximum execution time in milliseconds.
    /// </summary>
    public long MaxExecutionTimeMs { get; set; }

    /// <summary>
    /// Gets or sets the total number of executions for the job.
    /// </summary>
    public int TotalExecutions { get; set; }

    /// <summary>
    /// Returns a concise, informative representation of the job performance summary.
    /// </summary>
    public override string ToString()
        => $"{nameof(JobPerformanceSummary)} {{ Id = {Id}, Name = {Name}, AverageExecutionTimeMs = {AverageExecutionTimeMs}, MaxExecutionTimeMs = {MaxExecutionTimeMs}, TotalExecutions = {TotalExecutions} }}";
}
