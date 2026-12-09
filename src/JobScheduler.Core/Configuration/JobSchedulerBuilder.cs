#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using JobScheduler.Core.Abstractions;

namespace JobScheduler.Core.Configuration;

/// <summary>
/// Fluent builder that composes the job scheduler's configuration and validates it in <see cref="Build"/>.
/// Use <see cref="Build"/> to obtain a <see cref="JobSchedulerOptions"/> and register it with
/// <c>services.AddJobScheduler(options)</c>.
/// </summary>
/// <example>
/// <code>
/// var options = new JobSchedulerBuilder()
///     .WithStore(new SqliteJobStore("Data Source=scheduler.db"))
///     .WithRetryPolicy(maxRetries: 5, initialBackoffSeconds: 10)
///     .WithMaxConcurrency(8)
///     .Build();
/// services.AddJobScheduler(options);
/// </code>
/// </example>
public sealed class JobSchedulerBuilder
{
    private readonly JobSchedulerOptions _options = new();

    /// <summary>
    /// Sets the persistence store. Required: <see cref="Build"/> fails without it.
    /// </summary>
    /// <param name="store">The store that provides the scheduler's database configuration.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is <see langword="null"/>.</exception>
    public JobSchedulerBuilder WithStore(IJobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _options.Store = store;
        return this;
    }

    /// <summary>
    /// Sets the default retry behaviour applied to jobs that do not declare their own policy.
    /// </summary>
    /// <param name="maxRetries">The default maximum number of retry attempts. Must be zero or greater.</param>
    /// <param name="initialBackoffSeconds">The default initial backoff, in seconds. Must be zero or greater.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is negative.</exception>
    public JobSchedulerBuilder WithRetryPolicy(int maxRetries, int initialBackoffSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        ArgumentOutOfRangeException.ThrowIfNegative(initialBackoffSeconds);

        _options.DefaultMaxRetries = maxRetries;
        _options.DefaultRetryBackoffSeconds = initialBackoffSeconds;
        return this;
    }

    /// <summary>
    /// Sets the notification channel settings.
    /// </summary>
    /// <param name="settings">The notification settings.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    public JobSchedulerBuilder WithNotifications(NotificationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _options.Notifications = settings;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of job executions that may run concurrently.
    /// </summary>
    /// <param name="maxConcurrency">The concurrency limit. Must be at least 1.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConcurrency"/> is less than 1.</exception>
    public JobSchedulerBuilder WithMaxConcurrency(int maxConcurrency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        _options.MaxConcurrentJobs = maxConcurrency;
        return this;
    }

    /// <summary>
    /// Sets the clock used for scheduling decisions. Defaults to the system clock when not set.
    /// </summary>
    /// <param name="clock">The clock implementation, e.g. a <see cref="TestTimeProvider"/> in tests.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="clock"/> is <see langword="null"/>.</exception>
    public JobSchedulerBuilder WithClock(ITimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _options.Clock = clock;
        return this;
    }

    /// <summary>
    /// Applies an arbitrary change to the underlying <see cref="JobSchedulerOptions"/> for settings
    /// that have no dedicated method (timeouts, poll interval, cleanup, leader election).
    /// </summary>
    /// <param name="configure">The configuration action.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public JobSchedulerBuilder Configure(Action<JobSchedulerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_options);
        return this;
    }

    /// <summary>
    /// Validates the configuration and returns an independent <see cref="JobSchedulerOptions"/> snapshot.
    /// Later calls on this builder do not modify previously built options.
    /// </summary>
    /// <returns>The validated scheduler options.</returns>
    /// <exception cref="InvalidOperationException">
    /// A required component is missing or a value is invalid. The message lists every problem found.
    /// </exception>
    public JobSchedulerOptions Build()
    {
        var errors = new List<string>();

        if (_options.Store is null)
        {
            errors.Add("A job store is required. Call WithStore(IJobStore) before Build().");
        }

        if (_options.MaxConcurrentJobs < 1)
        {
            errors.Add($"MaxConcurrentJobs must be at least 1. Current value: {_options.MaxConcurrentJobs}.");
        }

        if (_options.DefaultMaxRetries < 0)
        {
            errors.Add($"DefaultMaxRetries must be zero or greater. Current value: {_options.DefaultMaxRetries}.");
        }

        if (_options.DefaultRetryBackoffSeconds < 0)
        {
            errors.Add($"DefaultRetryBackoffSeconds must be zero or greater. Current value: {_options.DefaultRetryBackoffSeconds}.");
        }

        if (_options.Clock is null)
        {
            errors.Add("Clock must not be null.");
        }

        if (_options.Notifications is null)
        {
            errors.Add("Notifications must not be null.");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "JobSchedulerBuilder configuration is invalid: " + string.Join(" ", errors));
        }

        return _options.Snapshot();
    }
}
