#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Core.Services;

/// <summary>
/// Source-generated, allocation-free log messages for the scheduler.
/// Every message uses a constant template so that its placeholders become structured
/// properties (JobId, ExecutionId, Attempt, DurationMs, ...) instead of interpolated text.
/// Event ids are grouped by area: 1000s scheduler lifecycle, 1100s job management and
/// scheduling decisions, 1200s execution lifecycle.
/// </summary>
internal static partial class SchedulerLog
{
    // ---------------------------------------------------------------------
    // Scheduler lifecycle (hosted service)
    // ---------------------------------------------------------------------

    /// <summary>Logs that the scheduler polling loop has started.</summary>
    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Scheduler hosted service started")]
    public static partial void SchedulerStarted(ILogger logger);

    /// <summary>Logs that the scheduler is stopping and graceful shutdown is starting.</summary>
    [LoggerMessage(EventId = 1002, Level = LogLevel.Information, Message = "Scheduler hosted service stopping - initiating graceful shutdown")]
    public static partial void SchedulerStopping(ILogger logger);

    /// <summary>Logs the start of the bounded graceful shutdown window.</summary>
    [LoggerMessage(EventId = 1003, Level = LogLevel.Information, Message = "Graceful shutdown initiated - allowing in-flight jobs to complete within {TimeoutSeconds} seconds")]
    public static partial void GracefulShutdownStarted(ILogger logger, double TimeoutSeconds);

    /// <summary>Logs that the graceful shutdown window elapsed.</summary>
    [LoggerMessage(EventId = 1004, Level = LogLevel.Information, Message = "Graceful shutdown period completed - all in-flight jobs should have finished")]
    public static partial void GracefulShutdownCompleted(ILogger logger);

    /// <summary>Logs that the graceful shutdown wait was cancelled before the timeout.</summary>
    [LoggerMessage(EventId = 1005, Level = LogLevel.Debug, Message = "Graceful shutdown cancelled before timeout")]
    public static partial void GracefulShutdownCancelled(ILogger logger);

    /// <summary>Logs an unexpected failure during graceful shutdown.</summary>
    [LoggerMessage(EventId = 1006, Level = LogLevel.Error, Message = "Error during graceful shutdown")]
    public static partial void GracefulShutdownFailed(ILogger logger, Exception exception);

    /// <summary>Logs an unexpected failure that escaped the polling loop.</summary>
    [LoggerMessage(EventId = 1007, Level = LogLevel.Error, Message = "Error in scheduler hosted service")]
    public static partial void SchedulerLoopFailed(ILogger logger, Exception exception);

    /// <summary>Logs periodic scheduler statistics.</summary>
    [LoggerMessage(EventId = 1008, Level = LogLevel.Debug, Message = "Scheduler stats - Jobs: {TotalJobs}, Running: {Running}, Total Executions: {Total}, Success Rate: {SuccessRate:F1}%")]
    public static partial void SchedulerStats(ILogger logger, int TotalJobs, int Running, int Total, double SuccessRate);

    // ---------------------------------------------------------------------
    // Job management and scheduling decisions
    // ---------------------------------------------------------------------

    /// <summary>Logs that a job was created and its next execution was computed.</summary>
    [LoggerMessage(EventId = 1101, Level = LogLevel.Information, Message = "Job {JobId} ({JobName}) scheduled, next execution at {NextExecution}")]
    public static partial void JobScheduled(ILogger logger, Guid JobId, string JobName, DateTime? NextExecution);

    /// <summary>Logs that a due job was skipped because its concurrency limit is reached.</summary>
    [LoggerMessage(EventId = 1102, Level = LogLevel.Debug, Message = "Job {JobId} skipped: concurrency limit reached")]
    public static partial void JobSkippedConcurrencyLimit(ILogger logger, Guid JobId);

    /// <summary>Logs that a due job was skipped because its state prevents execution.</summary>
    [LoggerMessage(EventId = 1103, Level = LogLevel.Debug, Message = "Job {JobId} skipped: job state prevents execution (active: {IsActive}, suspended: {IsSuspended}, current concurrent: {CurrentCount})")]
    public static partial void JobSkippedStateConstraint(ILogger logger, Guid JobId, bool IsActive, bool IsSuspended, int CurrentCount);

    /// <summary>Logs that another scheduler instance claimed the job first.</summary>
    [LoggerMessage(EventId = 1104, Level = LogLevel.Debug, Message = "Job {JobId} skipped: another scheduler instance claimed the job")]
    public static partial void JobSkippedClaimedElsewhere(ILogger logger, Exception exception, Guid JobId);

    /// <summary>Logs an unexpected failure while executing a due job.</summary>
    [LoggerMessage(EventId = 1105, Level = LogLevel.Error, Message = "Error executing job {JobId}")]
    public static partial void JobDueFailed(ILogger logger, Exception exception, Guid JobId);

    /// <summary>Logs a misfired job executed once immediately (FireOnceNow).</summary>
    [LoggerMessage(EventId = 1106, Level = LogLevel.Information, Message = "Job {JobId} ({JobName}) misfired but will execute once now (MisfirePolicy.FireOnceNow)")]
    public static partial void JobMisfiredFireOnceNow(ILogger logger, Guid JobId, string JobName);

    /// <summary>Logs a misfired job whose missed occurrence is skipped (SkipToNext).</summary>
    [LoggerMessage(EventId = 1107, Level = LogLevel.Information, Message = "Job {JobId} ({JobName}) misfired - skipping to next execution (MisfirePolicy.SkipToNext)")]
    public static partial void JobMisfiredSkipToNext(ILogger logger, Guid JobId, string JobName);

    /// <summary>Logs a misfired job that executes all missed occurrences (FireAll).</summary>
    [LoggerMessage(EventId = 1108, Level = LogLevel.Information, Message = "Job {JobId} ({JobName}) misfired - will execute all missed occurrences (MisfirePolicy.FireAll)")]
    public static partial void JobMisfiredFireAll(ILogger logger, Guid JobId, string JobName);

    /// <summary>Logs an unexpected failure while handling a misfired job.</summary>
    [LoggerMessage(EventId = 1109, Level = LogLevel.Error, Message = "Error handling misfired job {JobId}")]
    public static partial void MisfiredJobFailed(ILogger logger, Exception exception, Guid JobId);

    /// <summary>Logs that a job's cron schedule was changed.</summary>
    [LoggerMessage(EventId = 1110, Level = LogLevel.Information, Message = "Job {JobId} schedule updated from '{OldCron}' to '{NewCron}'")]
    public static partial void JobScheduleUpdated(ILogger logger, Guid JobId, string OldCron, string NewCron);

    /// <summary>Logs that a job was suspended.</summary>
    [LoggerMessage(EventId = 1111, Level = LogLevel.Information, Message = "Job {JobId} suspended (reason: {Reason})")]
    public static partial void JobSuspended(ILogger logger, Guid JobId, string Reason);

    /// <summary>Logs that a job was resumed.</summary>
    [LoggerMessage(EventId = 1112, Level = LogLevel.Information, Message = "Job {JobId} resumed")]
    public static partial void JobResumed(ILogger logger, Guid JobId);

    /// <summary>Logs that a job was deleted.</summary>
    [LoggerMessage(EventId = 1113, Level = LogLevel.Information, Message = "Job {JobId} deleted")]
    public static partial void JobDeleted(ILogger logger, Guid JobId);

    /// <summary>Logs that a job definition was updated.</summary>
    [LoggerMessage(EventId = 1114, Level = LogLevel.Information, Message = "Job {JobId} updated")]
    public static partial void JobUpdated(ILogger logger, Guid JobId);

    /// <summary>Logs that a job was deleted, naming the actor.</summary>
    [LoggerMessage(EventId = 1115, Level = LogLevel.Information, Message = "Job {JobId} deleted by {DeletedBy}")]
    public static partial void JobDeletedBy(ILogger logger, Guid JobId, string DeletedBy);

    // ---------------------------------------------------------------------
    // Execution lifecycle
    // ---------------------------------------------------------------------

    /// <summary>Logs that an execution attempt has started.</summary>
    [LoggerMessage(EventId = 1201, Level = LogLevel.Information, Message = "Starting execution {ExecutionId} for job {JobId} ({JobName}) - Attempt {Attempt}")]
    public static partial void ExecutionStarted(ILogger logger, Guid ExecutionId, Guid JobId, string JobName, int Attempt);

    /// <summary>Logs that an execution attempt completed successfully.</summary>
    [LoggerMessage(EventId = 1202, Level = LogLevel.Information, Message = "Job {JobId} execution {ExecutionId} completed successfully in {DurationMs}ms (attempt {Attempt})")]
    public static partial void ExecutionCompleted(ILogger logger, Guid JobId, Guid ExecutionId, long DurationMs, int Attempt);

    /// <summary>Logs that an execution attempt was cancelled by the caller.</summary>
    [LoggerMessage(EventId = 1203, Level = LogLevel.Warning, Message = "Job {JobId} execution {ExecutionId} was cancelled after {DurationMs}ms (attempt {Attempt})")]
    public static partial void ExecutionCancelled(ILogger logger, Exception exception, Guid JobId, Guid ExecutionId, long DurationMs, int Attempt);

    /// <summary>Logs that an execution attempt exceeded its timeout.</summary>
    [LoggerMessage(EventId = 1204, Level = LogLevel.Warning, Message = "Job {JobId} execution {ExecutionId} timed out after {DurationMs}ms (attempt {Attempt})")]
    public static partial void ExecutionTimedOut(ILogger logger, Exception exception, Guid JobId, Guid ExecutionId, long DurationMs, int Attempt);

    /// <summary>Logs that an execution attempt failed with an error.</summary>
    [LoggerMessage(EventId = 1205, Level = LogLevel.Error, Message = "Job {JobId} execution {ExecutionId} failed after {DurationMs}ms (attempt {Attempt}): {ErrorMessage}")]
    public static partial void ExecutionFailed(ILogger logger, Exception exception, Guid JobId, Guid ExecutionId, long DurationMs, int Attempt, string ErrorMessage);

    /// <summary>Logs that a failed attempt will be retried after a backoff delay.</summary>
    [LoggerMessage(EventId = 1206, Level = LogLevel.Information, Message = "Job {JobId} will retry in {BackoffSeconds}s (attempt {Attempt}/{MaxAttempts})")]
    public static partial void ExecutionRetryScheduled(ILogger logger, Guid JobId, int BackoffSeconds, int Attempt, int MaxAttempts);
}
