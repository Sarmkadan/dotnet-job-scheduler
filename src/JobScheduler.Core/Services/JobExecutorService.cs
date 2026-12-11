#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using JobScheduler.Core.Constants;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Events;
using JobScheduler.Core.Exceptions;

namespace JobScheduler.Core.Services;

/// <summary>
/// Pluggable handler abstraction for executing a job's actual work.
/// Used by callers (e.g. benchmarks, custom hosts) that want to supply their
/// own execution logic instead of relying on <see cref="JobExecutorService"/>'s
/// default handler-type dispatch.
/// </summary>
public interface IJobHandler
{
    /// <summary>Executes the job and returns a result/output string.</summary>
    Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken);
}

/// <summary>
/// Service for executing job handlers and managing execution lifecycle.
/// Handles timeouts, error capture, and execution state management.
/// </summary>
public class JobExecutorService
{
    private readonly IJobRepository _jobRepository;
    private readonly IExecutionRepository _executionRepository;
    private readonly ConcurrencyManager _concurrencyManager;
    private readonly IEventPublisher? _eventPublisher;
    private readonly ILogger<JobExecutorService> _logger;
    private readonly IServiceProvider? _serviceProvider;
    private readonly JobHandlerRegistry? _handlerRegistry;

    /// <summary>
    /// Creates an executor service without a logger.
    /// </summary>
    /// <exception cref="ArgumentNullException">A dependency is null.</exception>
    public JobExecutorService(
        IJobRepository jobRepository,
        IExecutionRepository executionRepository,
        ConcurrencyManager concurrencyManager)
        : this(jobRepository, executionRepository, concurrencyManager, null, null)
    {
    }

    /// <summary>
    /// Creates an executor service.
    /// </summary>
    /// <exception cref="ArgumentNullException">A dependency is null.</exception>
    public JobExecutorService(
        IJobRepository jobRepository,
        IExecutionRepository executionRepository,
        ConcurrencyManager concurrencyManager,
        ILogger<JobExecutorService>? logger)
        : this(jobRepository, executionRepository, concurrencyManager, logger, null)
    {
    }

    /// <summary>
    /// Creates an executor service.
    /// </summary>
    /// <exception cref="ArgumentNullException">A dependency is null.</exception>
    public JobExecutorService(
        IJobRepository jobRepository,
        IExecutionRepository executionRepository,
        ConcurrencyManager concurrencyManager,
        ILogger<JobExecutorService>? logger,
        IEventPublisher? eventPublisher)
        : this(jobRepository, executionRepository, concurrencyManager, logger, eventPublisher, null, null)
    {
    }

    /// <summary>
    /// Creates an executor service that creates registered handlers from the container.
    /// </summary>
    /// <param name="jobRepository">Job persistence used to load and update jobs.</param>
    /// <param name="executionRepository">Execution persistence used to record each attempt.</param>
    /// <param name="concurrencyManager">Enforces global and per-job concurrency limits.</param>
    /// <param name="logger">Logger for execution diagnostics; <see cref="NullLogger{T}"/> is used when null.</param>
    /// <param name="eventPublisher">Receives execution lifecycle events; events are skipped when null.</param>
    /// <param name="serviceProvider">
    /// Provider used to open a scope for each handler execution, so registered handlers get constructor injection.
    /// Required when <paramref name="handlerRegistry"/> is supplied; otherwise handlers are created without the container.
    /// </param>
    /// <param name="handlerRegistry">
    /// The handler allowlist. When <see langword="null"/>, every handler type is resolved by reflection and a warning is logged on each run.
    /// </param>
    /// <exception cref="ArgumentNullException">A required dependency is null, or <paramref name="serviceProvider"/> is null while <paramref name="handlerRegistry"/> is set.</exception>
    public JobExecutorService(
        IJobRepository jobRepository,
        IExecutionRepository executionRepository,
        ConcurrencyManager concurrencyManager,
        ILogger<JobExecutorService>? logger,
        IEventPublisher? eventPublisher,
        IServiceProvider? serviceProvider = null,
        JobHandlerRegistry? handlerRegistry = null)
    {
        _jobRepository = jobRepository ?? throw new ArgumentNullException(nameof(jobRepository));
        _executionRepository = executionRepository ?? throw new ArgumentNullException(nameof(executionRepository));
        _concurrencyManager = concurrencyManager ?? throw new ArgumentNullException(nameof(concurrencyManager));
        _eventPublisher = eventPublisher;
        _logger = logger ?? NullLogger<JobExecutorService>.Instance;
        _serviceProvider = serviceProvider;
        _handlerRegistry = handlerRegistry;

        if (handlerRegistry is not null)
            _ = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
    }

    /// <summary>
    /// Executes a job with timeout, error handling, and state management.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    /// <exception cref="ConcurrencyException">The job cannot run because a concurrency limit is reached.</exception>
    public virtual async Task<JobExecution> ExecuteJobAsync(Job job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        // Concurrency is checked before an execution record exists: persisting a record for a run
        // that never starts would corrupt the history and the success-rate metrics.
        await _concurrencyManager.EnsureCanExecuteAsync(job);

        return await RunWithRetryAsync(job, handler: null, Environment.MachineName, cancellationToken);
    }

    /// <summary>
    /// Executes a job using an explicitly supplied <see cref="IJobHandler"/> instead of the
    /// default handler-type dispatch. Useful for tests and benchmarks that want to inject
    /// custom execution logic without registering a handler type.
    /// </summary>
    public virtual async Task<JobExecution> ExecuteJobAsync(Job job, IJobHandler handler, string executorName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentException.ThrowIfNullOrWhiteSpace(executorName);

        await _concurrencyManager.EnsureCanExecuteAsync(job);

        return await RunWithRetryAsync(job, handler, executorName, cancellationToken);
    }

    /// <summary>
    /// Resumes a failed execution's retry sequence. The next attempt is numbered
    /// <c>failedExecution.AttemptNumber + 1</c>, runs under the same retry policy and backoff as
    /// <see cref="ExecuteJobAsync(Job, CancellationToken)"/>, and is recorded as a new execution.
    /// Callers are responsible for marking <paramref name="failedExecution"/> as no longer retryable
    /// so it is not resumed twice.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> or <paramref name="failedExecution"/> is null.</exception>
    /// <exception cref="ConcurrencyException">The job cannot run because a concurrency limit is reached.</exception>
    public virtual async Task<JobExecution> ExecuteRetryAsync(Job job, JobExecution failedExecution, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(failedExecution);

        await _concurrencyManager.EnsureCanExecuteAsync(job);

        var executorName = string.IsNullOrWhiteSpace(failedExecution.ExecutorName)
            ? Environment.MachineName
            : failedExecution.ExecutorName;

        return await RunWithRetryAsync(job, handler: null, executorName, cancellationToken, failedExecution.AttemptNumber);
    }

    /// <summary>
    /// Shared execution pipeline with retry logic: records the attempt, runs the handler under a timeout,
    /// classifies the outcome, publishes events, and always releases the concurrency slot.
    /// </summary>
    private async Task<JobExecution> RunWithRetryAsync(Job job, IJobHandler? handler, string executorName, CancellationToken cancellationToken, int previousAttempts = 0)
    {
        var retryPolicy = job.GetEffectiveRetryPolicy();
        JobExecution? finalExecution = null;
        int attemptNumber = previousAttempts;
        bool willRetry = false;

        // Track if we should publish events
        var shouldPublishEvents = _eventPublisher != null;

        do
        {
            attemptNumber++;
            willRetry = false;

            var execution = new JobExecution
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                Status = ExecutionStatus.Running,
                ExecutorName = executorName,
                AttemptNumber = attemptNumber
            };

            // One logging scope per execution attempt: every log line emitted while this attempt
            // runs (including the retry-backoff message) carries these structured properties.
            using var executionScope = _logger.BeginScope(new Dictionary<string, object>
            {
                ["JobId"] = job.Id,
                ["JobName"] = job.Name,
                ["ExecutionId"] = execution.Id,
                ["Attempt"] = attemptNumber
            });

            _concurrencyManager.IncrementConcurrencyCount(job.Id);

            try
            {
                await _executionRepository.AddAsync(execution);
                await _executionRepository.SaveChangesAsync();

                SchedulerLog.ExecutionStarted(_logger, execution.Id, job.Id, job.Name, attemptNumber);

                if (shouldPublishEvents)
                {
                    await _eventPublisher!.PublishAsync(new JobExecutionStartedEvent
                    {
                        JobId = job.Id,
                        ExecutionId = execution.Id,
                        JobName = job.Name
                    });
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(job.ExecutionTimeoutSeconds));

                var stopwatch = Stopwatch.StartNew();

                try
                {
                    var result = handler is null
                        ? await ExecuteJobHandlerAsync(job, execution, cts.Token)
                        : await handler.ExecuteAsync(job, cts.Token);

                    stopwatch.Stop();
                    execution.SetOutput(result);
                    execution.MarkAsCompleted(ExecutionStatus.Success);

                    SchedulerLog.ExecutionCompleted(_logger, job.Id, execution.Id, stopwatch.ElapsedMilliseconds, attemptNumber);

                    if (shouldPublishEvents)
                    {
                        await _eventPublisher!.PublishAsync(new JobExecutionCompletedEvent
                        {
                            JobId = job.Id,
                            ExecutionId = execution.Id,
                            JobName = job.Name,
                            Success = true,
                            ExecutionTimeMs = stopwatch.ElapsedMilliseconds,
                            ErrorMessage = null
                        });
                    }

                    finalExecution = execution;
                    break; // Success - exit retry loop
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    stopwatch.Stop();
                    execution.MarkAsCompleted(ExecutionStatus.Cancelled);
                    execution.ErrorMessage = "Execution cancelled by caller";

                    SchedulerLog.ExecutionCancelled(_logger, ex, job.Id, execution.Id, stopwatch.ElapsedMilliseconds, attemptNumber);

                    // Check if cancellation should be retried based on policy
                    willRetry = retryPolicy.RetryOnCancellation && attemptNumber <= retryPolicy.MaxRetries;

                    if (shouldPublishEvents)
                    {
                        await _eventPublisher!.PublishAsync(new JobExecutionFailedEvent
                        {
                            JobId = job.Id,
                            ExecutionId = execution.Id,
                            JobName = job.Name,
                            ErrorMessage = execution.ErrorMessage ?? "Execution cancelled",
                            RetryAttempt = attemptNumber,
                            WillRetry = willRetry
                        });
                    }

                    finalExecution = execution;
                    break;
                }
                catch (OperationCanceledException ex)
                {
                    // This is a timeout-based cancellation (not graceful shutdown)
                    stopwatch.Stop();
                    execution.MarkAsCompleted(ExecutionStatus.TimedOut);
                    execution.ErrorMessage = $"Execution timed out after {job.ExecutionTimeoutSeconds} seconds";

                    SchedulerLog.ExecutionTimedOut(_logger, ex, job.Id, execution.Id, stopwatch.ElapsedMilliseconds, attemptNumber);

                    var timeoutRetryable = retryPolicy.RetryOnTimeout;
                    willRetry = timeoutRetryable && attemptNumber <= retryPolicy.MaxRetries;

                    if (shouldPublishEvents)
                    {
                        await _eventPublisher!.PublishAsync(new JobExecutionTimedOutEvent
                        {
                            JobId = job.Id,
                            ExecutionId = execution.Id,
                            JobName = job.Name,
                            ErrorMessage = execution.ErrorMessage,
                        TimeoutSeconds = job.ExecutionTimeoutSeconds,
                        ExecutionTimeMs = stopwatch.ElapsedMilliseconds
                        });
                    }

                    // Also publish a failed event for backward compatibility
                    if (shouldPublishEvents)
                    {
                        await _eventPublisher!.PublishAsync(new JobExecutionFailedEvent
                        {
                            JobId = job.Id,
                            ExecutionId = execution.Id,
                            JobName = job.Name,
                            ErrorMessage = execution.ErrorMessage,
                            RetryAttempt = attemptNumber,
                            WillRetry = willRetry
                        });
                    }
                    finalExecution = execution;
                }
                catch (Exception ex)
                {
                    stopwatch.Stop();

                    // Determine if this exception type should be retried
                    bool shouldRetry = retryPolicy.ShouldRetryOnException(ex.GetType().FullName ?? ex.GetType().Name);
                    execution.MarkAsFailed(ex.Message, ex.StackTrace, shouldRetry);

                    SchedulerLog.ExecutionFailed(_logger, ex, job.Id, execution.Id, stopwatch.ElapsedMilliseconds, attemptNumber, ex.Message);

                    willRetry = shouldRetry && attemptNumber <= retryPolicy.MaxRetries;

                    if (shouldPublishEvents)
                    {
                        await _eventPublisher!.PublishAsync(new JobExecutionFailedEvent
                        {
                            JobId = job.Id,
                            ExecutionId = execution.Id,
                            JobName = job.Name,
                            ErrorMessage = ex.Message,
                            RetryAttempt = attemptNumber,
                            WillRetry = willRetry
                        });
                    }

                    finalExecution = execution;
                }
            }
            finally
            {
                _concurrencyManager.DecrementConcurrencyCount(job.Id);

                job.UpdateExecutionMetrics(finalExecution?.Status == ExecutionStatus.Success);
                job.LastExecutedAt = DateTime.UtcNow;

                _executionRepository.Update(execution);
                _jobRepository.Update(job);
                await _executionRepository.SaveChangesAsync();
            }

            // If execution failed or timed out and we should retry, wait for the backoff period
            if ((finalExecution?.Status == ExecutionStatus.Failed || finalExecution?.Status == ExecutionStatus.TimedOut)
                && willRetry && attemptNumber <= retryPolicy.MaxRetries)
            {
                int backoffSeconds = retryPolicy.CalculateBackoffDelay(attemptNumber);
                SchedulerLog.ExecutionRetryScheduled(_logger, job.Id, backoffSeconds, attemptNumber, retryPolicy.MaxRetries);

                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), cancellationToken);
            }

        } while (willRetry && attemptNumber <= retryPolicy.MaxRetries);

        // If all retries exhausted and execution failed, publish exhausted event
        if (finalExecution?.Status == ExecutionStatus.Failed && attemptNumber > retryPolicy.MaxRetries)
        {
            if (shouldPublishEvents)
            {
                await _eventPublisher!.PublishAsync(new JobExecutionExhaustedEvent
                {
                    JobId = job.Id,
                    ExecutionId = finalExecution.Id,
                    JobName = job.Name,
                    ErrorMessage = finalExecution.ErrorMessage ?? "All retry attempts exhausted",
                    TotalAttempts = attemptNumber,
                    MaxRetries = retryPolicy.MaxRetries
                });
            }
        }

        return finalExecution ?? throw new ExecutionException("Job execution failed to produce a result", Guid.Empty, job.Id);
    }

    /// <summary>
    /// Resolves <see cref="Job.HandlerType"/> to a type implementing <see cref="IJobHandler"/>
    /// instantiates it and executes it. Override to plug in a custom handler factory.
    /// </summary>
    /// <exception cref="ExecutionException">
    /// The handler type is missing, cannot be resolved, is not registered while unregistered types are disallowed,
    /// does not implement <see cref="IJobHandler"/> or cannot be instantiated.
    /// </exception>
    protected virtual async Task<string> ExecuteJobHandlerAsync(Job job, JobExecution execution, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(execution);

        // One scope per execution: scoped dependencies of the handler (e.g. a DbContext) are disposed when it finishes.
        using var scope = _serviceProvider?.CreateScope();
        var handler = CreateHandler(job, execution, scope?.ServiceProvider);
        var output = await handler.ExecuteAsync(job, cancellationToken).ConfigureAwait(false);

        return output ?? string.Empty;
    }

    /// <summary>
    /// Instantiates the <see cref="IJobHandler"/> named by <see cref="Job.HandlerType"/>. A registered name is created from
    /// <paramref name="handlerServices"/>. Any other name is resolved by reflection, but only when the registry allows it.
    /// </summary>
    private IJobHandler CreateHandler(Job job, JobExecution execution, IServiceProvider? handlerServices)
    {
        if (string.IsNullOrWhiteSpace(job.HandlerType))
            throw new ExecutionException("Job has no handler type configured", execution.Id, job.Id);

        var registeredType = _handlerRegistry?.Resolve(job.HandlerType);
        if (registeredType is not null)
            return CreateRegisteredHandler(registeredType, job, execution, handlerServices!);

        if (_handlerRegistry is { AllowUnregisteredHandlerTypes: false })
            throw new ExecutionException("Handler type is not registered with AddJobHandler", execution.Id, job.Id);

        var handlerType = ResolveHandlerType(job.HandlerType)
            ?? throw new ExecutionException($"Handler type '{job.HandlerType}' could not be resolved", execution.Id, job.Id);

        _logger.LogWarning("Job {JobId} runs an unregistered handler type created by reflection without constructor injection; register it with AddJobHandler", job.Id);

        return CreateReflectedHandler(handlerType, job, execution);
    }

    /// <summary>
    /// Creates a registered handler through <see cref="ActivatorUtilities"/>, so its constructor parameters come from the
    /// container. <see cref="Job.HandlerParameters"/> is passed only when a constructor declares a <see cref="string"/> parameter,
    /// because <see cref="ActivatorUtilities"/> rejects arguments that no constructor parameter can take.
    /// </summary>
    private static IJobHandler CreateRegisteredHandler(Type handlerType, Job job, JobExecution execution, IServiceProvider handlerServices)
    {
        try
        {
            var takesParameters = Array.Exists(handlerType.GetConstructors(), constructor =>
                Array.Exists(constructor.GetParameters(), parameter => parameter.ParameterType == typeof(string)));
            var arguments = takesParameters ? new object[] { job.HandlerParameters ?? string.Empty } : Array.Empty<object>();

            return ActivatorUtilities.CreateInstance(handlerServices, handlerType, arguments) as IJobHandler
                ?? throw new ExecutionException($"Handler type '{job.HandlerType}' could not be instantiated", execution.Id, job.Id);
        }
        catch (Exception ex) when (ex is not ExecutionException)
        {
            throw new ExecutionException($"Handler type '{job.HandlerType}' could not be instantiated", execution.Id, job.Id, ex);
        }
    }

    /// <summary>
    /// Creates an unregistered handler without the container: it takes a constructor with the raw
    /// <see cref="Job.HandlerParameters"/> string, or a parameterless constructor.
    /// </summary>
    private static IJobHandler CreateReflectedHandler(Type handlerType, Job job, JobExecution execution)
    {
        if (!typeof(IJobHandler).IsAssignableFrom(handlerType) || handlerType.IsAbstract || handlerType.IsInterface)
            throw new ExecutionException($"Handler type '{job.HandlerType}' does not implement {nameof(IJobHandler)}", execution.Id, job.Id);

        try
        {
            var withParameters = handlerType.GetConstructor([typeof(string)]);
            var instance = withParameters is not null
                ? withParameters.Invoke([job.HandlerParameters ?? string.Empty])
                : Activator.CreateInstance(handlerType);

            return instance as IJobHandler
                ?? throw new ExecutionException($"Handler type '{job.HandlerType}' could not be instantiated", execution.Id, job.Id);
        }
        catch (Exception ex) when (ex is not ExecutionException)
        {
            throw new ExecutionException($"Handler type '{job.HandlerType}' could not be instantiated", execution.Id, job.Id, ex);
        }
    }

    /// <summary>
    /// Resolves a type name against the assembly-qualified name first, then against the
    /// full names of the types in every assembly loaded into the current domain.
    /// </summary>
    /// <returns>The matching type, or <see langword="null"/> when no loaded type has that name or the name is malformed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handlerType"/> is <see langword="null"/>.</exception>
    internal static Type? ResolveHandlerType(string handlerType)
    {
        ArgumentNullException.ThrowIfNull(handlerType);

        try
        {
            var direct = Type.GetType(handlerType, throwOnError: false, ignoreCase: false);
            if (direct is not null)
                return direct;

            // The name may carry an assembly part that is not loadable here; match on the type name alone.
            var typeName = handlerType.Split(',', 2)[0].Trim();

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var candidate = assembly.GetType(typeName, throwOnError: false, ignoreCase: false);
                if (candidate is not null)
                    return candidate;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or TypeLoadException or FileLoadException or BadImageFormatException)
        {
            // A malformed or unloadable name is treated as unresolvable; callers report it as their own typed error.
            return null;
        }

        return null;
    }

    /// <summary>
    /// Validates if a job can be executed immediately.
    /// </summary>
    public virtual async Task<(bool CanExecute, string? Reason)> ValidateJobForExecutionAsync(Job job)
    {
        if (job is null)
            return (false, "Job is null");

        if (!job.IsActive)
            return (false, "Job is not active");

        if (job.Status == JobStatus.Suspended)
            return (false, "Job is suspended");

        if (job.Status == JobStatus.Cancelled)
            return (false, "Job is cancelled");

        if (job.Status == JobStatus.FailedPermanently)
            return (false, "Job has failed permanently");

        if (!await _concurrencyManager.CanExecuteAsync(job))
            return (false, "Concurrency limit reached");

        if (string.IsNullOrWhiteSpace(job.HandlerType))
            return (false, "No handler type specified");

        return (true, null);
    }

    /// <summary>
    /// Gets execution statistics for a job.
    /// </summary>
    public virtual async Task<ExecutionStatistics> GetExecutionStatisticsAsync(Guid jobId)
    {
        var executions = await _executionRepository.GetExecutionsByJobAsync(jobId);
        var job = await _jobRepository.GetByIdAsync(jobId);

        if (job is null)
            throw new JobNotFoundException(jobId);

        var successfulExecutions = executions.Where(e => e.Status == ExecutionStatus.Success).ToList();

        return new ExecutionStatistics
        {
            JobId = jobId,
            TotalExecutions = executions.Count(),
            SuccessfulExecutions = successfulExecutions.Count,
            FailedExecutions = executions.Count(e => e.Status == ExecutionStatus.Failed),
            TimedOutExecutions = executions.Count(e => e.Status == ExecutionStatus.TimedOut),
            SkippedExecutions = executions.Count(e => e.Status == ExecutionStatus.Skipped),
            AverageDurationMs = successfulExecutions.Any() ? (long)successfulExecutions.Average(e => e.DurationMilliseconds) : 0,
            SuccessRate = job.GetSuccessRate()
        };
    }
}

/// <summary>
/// Statistics about job execution performance.
/// </summary>
public sealed class ExecutionStatistics
{
    public Guid JobId { get; set; }
    public int TotalExecutions { get; set; }
    public int SuccessfulExecutions { get; set; }
    public int FailedExecutions { get; set; }
    public int TimedOutExecutions { get; set; }
    public int SkippedExecutions { get; set; }
    public long AverageDurationMs { get; set; }
    public double SuccessRate { get; set; }

    /// <summary>
    /// Returns a human-readable summary of the execution counts and rates.
    /// </summary>
    public override string ToString()
    {
        return $"Job {JobId}: {TotalExecutions} total, {SuccessfulExecutions} succeeded, " +
               $"{FailedExecutions} failed, {TimedOutExecutions} timed out, {SkippedExecutions} skipped, " +
               $"avg {AverageDurationMs}ms, success rate {SuccessRate:P1}";
    }
}