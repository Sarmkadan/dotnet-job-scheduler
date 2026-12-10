using Microsoft.Extensions.Logging;

namespace JobScheduler.Core.Logging;

/// <summary>
/// Provides logging methods for the job scheduler.
/// </summary>
public static class SchedulerLog
{
    /// <summary>
    /// Logs that the scheduler has started.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public static void SchedulerStarted(ILogger logger)
    {
        logger.LogInformation("Scheduler started.");
    }

    /// <summary>
    /// Logs the current scheduler statistics.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="totalJobs">The total number of jobs.</param>
    /// <param name="runningExecutions">The number of running executions.</param>
    /// <param name="totalExecutions">The total number of executions.</param>
    /// <param name="averageSuccessRate">The average success rate of executions.</param>
    public static void SchedulerStats(ILogger logger, int totalJobs, int runningExecutions, int totalExecutions, double averageSuccessRate)
    {
        logger.LogInformation("Scheduler stats: Total Jobs={TotalJobs}, Running Executions={RunningExecutions}, Total Executions={TotalExecutions}, Average Success Rate={AverageSuccessRate}%",
            totalJobs, runningExecutions, totalExecutions, averageSuccessRate);
    }

    /// <summary>
    /// Logs that the scheduler loop has failed.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="exception">The exception that caused the failure.</param>
    public static void SchedulerLoopFailed(ILogger logger, Exception exception)
    {
        logger.LogError(exception, "Scheduler loop failed.");
    }

    /// <summary>
    /// Logs that the scheduler is stopping.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public static void SchedulerStopping(ILogger logger)
    {
        logger.LogInformation("Scheduler stopping.");
    }

    /// <summary>
    /// Logs that the graceful shutdown has started.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="timeoutSeconds">The graceful shutdown timeout in seconds.</param>
    public static void GracefulShutdownStarted(ILogger logger, double timeoutSeconds)
    {
        logger.LogInformation("Graceful shutdown started. Timeout: {TimeoutSeconds} seconds.", timeoutSeconds);
    }

    /// <summary>
    /// Logs that the graceful shutdown has completed.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public static void GracefulShutdownCompleted(ILogger logger)
    {
        logger.LogInformation("Graceful shutdown completed.");
    }

    /// <summary>
    /// Logs that the graceful shutdown was cancelled.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public static void GracefulShutdownCancelled(ILogger logger)
    {
        logger.LogInformation("Graceful shutdown cancelled.");
    }

    /// <summary>
    /// Logs that the graceful shutdown has failed.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="exception">The exception that caused the failure.</param>
    public static void GracefulShutdownFailed(ILogger logger, Exception exception)
    {
        logger.LogError(exception, "Graceful shutdown failed.");
    }

    /// <summary>
    /// Logs that a scheduler iteration has failed.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="exception">The exception that caused the failure.</param>
    public static void SchedulerIterationFailed(ILogger logger, Exception exception)
    {
        logger.LogError(exception, "Scheduler iteration failed.");
    }
}
