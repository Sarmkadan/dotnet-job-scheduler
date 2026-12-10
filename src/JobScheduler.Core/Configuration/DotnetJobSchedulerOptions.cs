using Microsoft.Extensions.Options;

/// <summary>
/// Options for the Dotnet Job Scheduler.
/// </summary>
public class DotnetJobSchedulerOptions
{
    private int _maxConcurrentJobs;
    private int _defaultTimeoutSeconds;
    private int _defaultMaxRetries;
    private int _defaultRetryBackoffSeconds;
    private int _queuePollIntervalMs;
    private int _cleanupIntervalMs;

    /// <summary>
    /// The connection string to use for database operations.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// The maximum number of concurrent jobs to run. Must be at least 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is less than 1.</exception>
    public int MaxConcurrentJobs
    {
        get => _maxConcurrentJobs;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(MaxConcurrentJobs));
            _maxConcurrentJobs = value;
        }
    }

    /// <summary>
    /// The default timeout in seconds for job execution. Must be at least 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is less than 1.</exception>
    public int DefaultTimeoutSeconds
    {
        get => _defaultTimeoutSeconds;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(DefaultTimeoutSeconds));
            _defaultTimeoutSeconds = value;
        }
    }

    /// <summary>
    /// The default maximum number of retries for a job. Zero disables retries; must not be negative.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is negative.</exception>
    public int DefaultMaxRetries
    {
        get => _defaultMaxRetries;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(DefaultMaxRetries));
            _defaultMaxRetries = value;
        }
    }

    /// <summary>
    /// The default retry backoff interval in seconds. Must be at least 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is less than 1.</exception>
    public int DefaultRetryBackoffSeconds
    {
        get => _defaultRetryBackoffSeconds;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(DefaultRetryBackoffSeconds));
            _defaultRetryBackoffSeconds = value;
        }
    }

    /// <summary>
    /// The interval in milliseconds to poll the queue for new jobs. Must be at least 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is less than 1.</exception>
    public int QueuePollIntervalMs
    {
        get => _queuePollIntervalMs;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(QueuePollIntervalMs));
            _queuePollIntervalMs = value;
        }
    }

    /// <summary>
    /// Whether to enable cleanup of completed jobs.
    /// </summary>
    public bool EnableCleanup { get; set; }

    /// <summary>
    /// The interval in milliseconds to run the cleanup job. Must not be negative; it is only used when
    /// <see cref="EnableCleanup"/> is true, and must then be at least 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is negative.</exception>
    public int CleanupIntervalMs
    {
        get => _cleanupIntervalMs;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(CleanupIntervalMs));
            _cleanupIntervalMs = value;
        }
    }

    public override string ToString()
    {
        return $"DotnetJobSchedulerOptions {{ ConnectionString = {ConnectionString}, MaxConcurrentJobs = {MaxConcurrentJobs}, DefaultTimeoutSeconds = {DefaultTimeoutSeconds}, DefaultMaxRetries = {DefaultMaxRetries}, DefaultRetryBackoffSeconds = {DefaultRetryBackoffSeconds}, QueuePollIntervalMs = {QueuePollIntervalMs} }}";
    }
}
