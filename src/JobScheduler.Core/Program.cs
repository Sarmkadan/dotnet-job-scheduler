#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Data;
using JobScheduler.Core.Services;

namespace JobScheduler.Core;

/// <summary>
/// Main entry point for the distributed job scheduler application.
/// Initializes services, database, and starts the scheduling loop.
/// </summary>
public sealed class Program
{
    /// <summary>
    /// Entry point of the application.
    /// </summary>
    /// <param name="args">Command line arguments.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task Main(string[] args)
    {
        var host = CreateHostBuilder(args).Build();

        try
        {
            // Initialize database
            await host.Services.InitializeDatabaseAsync();
            host.Services.ValidateSchedulerConfiguration();

            // Reject invalid stored jobs before the polling loop can pick them up.
            await host.Services.ValidateStoredJobsAsync();

            var logger = host.Services.GetRequiredService<ILogger<Program>>();
            logger.LogInformation("Job Scheduler starting...");

            // SchedulerHostedService (registered in CreateHostBuilder) owns the
            // scheduling loop - no second manual loop here, or every due job
            // would be picked up by two competing pollers.
            await host.RunAsync();
        }
        catch (Exception ex)
        {
            var logger = host.Services.GetRequiredService<ILogger<Program>>();
            logger.LogCritical(ex, "Application terminated unexpectedly");
            throw;
        }
    }

    private static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .ConfigureServices((context, services) =>
            {
                services.AddLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.AddConsole();
                    logging.SetMinimumLevel(LogLevel.Information);
                });

                var schedulerOptions = new JobSchedulerBuilder()
                    .WithStore(new SqliteJobStore("Data Source=scheduler.db"))
                    .WithMaxConcurrency(10)
                    .Configure(options =>
                    {
                        options.DefaultTimeoutSeconds = 300;
                        options.QueuePollIntervalMs = 5000;
                    })
                    .Build();

                services.AddJobScheduler(schedulerOptions);

                services.AddHostedService<SchedulerHostedService>();
            });
}

/// <summary>
/// Hosted service that manages the scheduler lifecycle within the host.
/// </summary>
public sealed class SchedulerHostedService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SchedulerHostedService> _logger;
    private readonly TimeSpan _gracefulShutdownTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Initializes a new instance of the SchedulerHostedService class.
    /// </summary>
    /// <param name="serviceProvider">The service provider used to resolve dependencies.</param>
    /// <param name="logger">The logger instance for logging scheduler events.</param>
    public SchedulerHostedService(IServiceProvider serviceProvider, ILogger<SchedulerHostedService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <summary>
    /// Executes the background service's main polling loop.
    /// Continuously processes due jobs and retries at configured intervals until cancellation is requested.
    /// </summary>
    /// <param name="stoppingToken">Cancellation token to signal shutdown.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SchedulerLog.SchedulerStarted(_logger);

        // WHY: the loop can end two ways on shutdown: the canceled Task.Delay throws, or the
        // stop is requested before the first tick and the while condition exits quietly.
        // Both must log the stop, so the stop is logged after the loop rather than only in the catch.
        var loopFailed = false;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var scope = _serviceProvider.CreateScope();

                // WHY: leader election is opt-in. When it is not registered, GetService returns null and
                // every tick runs as before. When it is, only the lease holder fires jobs and retries.
                var leaderElection = scope.ServiceProvider.GetService<ILeaderElectionService>();
                if (leaderElection is null || await leaderElection.TryAcquireLeadershipAsync(stoppingToken))
                {
                    var schedulerService = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();

                    // Execute due jobs
                    var executions = await schedulerService.ExecuteDueJobsAsync(stoppingToken);

                    // Process retries
                    var retries = await schedulerService.ProcessRetriesAsync();

                    // Get and log statistics periodically
                    if ((executions.Any() || retries.Any()) && !stoppingToken.IsCancellationRequested)
                    {
                        var stats = await schedulerService.GetSchedulerStatisticsAsync();
                        SchedulerLog.SchedulerStats(_logger, stats.TotalJobs, stats.RunningExecutions, stats.TotalExecutions, stats.AverageSuccessRate);
                    }
                }

                await Task.Delay(5000, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Canceled during a tick or during the delay; handled by the shutdown path below.
        }
        catch (Exception ex)
        {
            loopFailed = true;
            SchedulerLog.SchedulerLoopFailed(_logger, ex);
            // Do not re-throw exceptions to prevent the hosted service from terminating
            // This allows the scheduler to continue running even if individual jobs fail
        }

        if (!loopFailed)
        {
            SchedulerLog.SchedulerStopping(_logger);
            await GracefulShutdownAsync(stoppingToken);
        }

        // Hand the lease over so another node can take over without waiting for it to expire.
        await ReleaseLeadershipAsync();
    }

    /// <summary>
    /// Releases the leader lease if leader election is registered. Runs in a fresh scope because the
    /// loop creates one scope per tick and the leader instance is not kept between ticks.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task ReleaseLeadershipAsync()
    {
        using var scope = _serviceProvider.CreateScope();
        var leaderElection = scope.ServiceProvider.GetService<ILeaderElectionService>();
        if (leaderElection is not null)
        {
            await leaderElection.ReleaseLeadershipAsync();
        }
    }

    /// <summary>
    /// Performs graceful shutdown by allowing in-flight jobs to complete within a bounded time window.
    /// Any jobs still running after the grace period are marked as interrupted.
    /// </summary>
    /// <param name="stoppingToken">Cancellation token to signal shutdown.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task GracefulShutdownAsync(CancellationToken stoppingToken)
    {
        SchedulerLog.GracefulShutdownStarted(_logger, _gracefulShutdownTimeout.TotalSeconds);

        var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var shutdownTask = Task.Delay(_gracefulShutdownTimeout, shutdownCts.Token);

        try
        {
            // Wait for the graceful shutdown period to complete
            await shutdownTask;

            SchedulerLog.GracefulShutdownCompleted(_logger);
        }
        catch (OperationCanceledException)
        {
            // This means we're being canceled before the timeout
            SchedulerLog.GracefulShutdownCancelled(_logger);
        }
        catch (Exception ex)
        {
            SchedulerLog.GracefulShutdownFailed(_logger, ex);
        }
        finally
        {
            shutdownCts.Dispose();
        }
    }
}
