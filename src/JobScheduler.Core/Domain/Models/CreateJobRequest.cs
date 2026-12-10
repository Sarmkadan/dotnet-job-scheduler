#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.ComponentModel.DataAnnotations;
using JobScheduler.Core.Constants;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Exceptions;
using Job = JobScheduler.Core.Domain.Entities.Job;

namespace JobScheduler.Core.Domain.Models;

/// <summary>
/// Request model for creating a new scheduled job.
/// Contains validation and job configuration from client requests.
/// </summary>
public sealed class CreateJobRequest
{
    /// <summary>
    /// The name of the job. Required and must be between 3 and 256 characters.
    /// </summary>
    [Required]
    [StringLength(256, MinimumLength = 3)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Optional description of the job. Maximum length 1000 characters.
    /// </summary>
    [StringLength(1000)]
    public string? Description { get; set; }

    /// <summary>
    /// The cron expression that defines the job schedule. Required and must be between 5 and 100 characters.
    /// </summary>
    [Required]
    [StringLength(100, MinimumLength = 5)]
    public string CronExpression { get; set; } = string.Empty;

    /// <summary>
    /// Optional IANA or Windows timezone ID (e.g. "America/New_York", "Eastern Standard Time").
    /// When provided, the cron expression fires at local time in that timezone.
    /// </summary>
    [StringLength(100)]
    public string? TimeZoneId { get; set; }

    /// <summary>
    /// The type of the handler that will process the job. Required and must be between 1 and 512 characters.
    /// </summary>
    [Required]
    [StringLength(512)]
    public string HandlerType { get; set; } = string.Empty;

    /// <summary>
    /// Optional parameters to pass to the handler. JSON string format.
    /// </summary>
    public string? HandlerParameters { get; set; }

    /// <summary>
    /// The priority of the job.
    /// </summary>
    public JobPriority Priority { get; set; } = JobPriority.Normal;

    /// <summary>
    /// The maximum number of concurrent executions allowed for this job. Must be between 1 and 1000.
    /// </summary>
    [Range(1, 1000)]
    public int MaxConcurrentExecutions { get; set; } = 1;

    /// <summary>
    /// The maximum number of retry attempts if the job fails. Must be between 0 and 100.
    /// </summary>
    [Range(0, 100)]
    public int MaxRetries { get; set; } = SchedulerConstants.DefaultMaxRetries;

    /// <summary>
    /// The backoff seconds between retry attempts. Must be between 1 and 3600.
    /// </summary>
    [Range(1, 3600)]
    public int RetryBackoffSeconds { get; set; } = SchedulerConstants.DefaultRetryBackoffSeconds;

    [Range(10, 86400)]
    public int ExecutionTimeoutSeconds { get; set; } = SchedulerConstants.DefaultExecutionTimeoutSeconds;

    /// <summary>
    /// Indicates whether the job is active and should be scheduled. Defaults to true.
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Maximum length, in characters, of <see cref="HandlerParameters"/>. Bounds the payload persisted per job.
    /// </summary>
    public const int MaxHandlerParametersLength = 8192;

    /// <summary>
    /// Determines whether the CreateJobRequest is valid.
    /// </summary>
    /// <returns>True if the request is valid; otherwise, false.</returns>
    public bool IsValid() => FindFirstError() is null;

    /// <summary>
    /// Validates every field of the request and throws on the first violation.
    /// </summary>
    /// <exception cref="JobValidationException">
    /// Thrown when a field is missing, out of bounds, or oversized. <see cref="JobValidationException.PropertyName"/> identifies the offending field.
    /// </exception>
    public void Validate()
    {
        if (FindFirstError() is { } error)
        {
            throw new JobValidationException(error.Message, error.Property);
        }
    }

    /// <summary>
    /// Checks each field against its bounds and returns the first violation found.
    /// </summary>
    /// <returns>The offending property name and message, or <c>null</c> when the request is valid.</returns>
    private (string Property, string Message)? FindFirstError()
    {
        if (string.IsNullOrWhiteSpace(Name))
            return (nameof(Name), "Name is required.");
        if (Name.Length is < 3 or > SchedulerConstants.MaxJobNameLength)
            return (nameof(Name), $"Name must be between 3 and {SchedulerConstants.MaxJobNameLength} characters.");

        if (Description is { Length: > 1000 })
            return (nameof(Description), "Description must be at most 1000 characters.");

        if (string.IsNullOrWhiteSpace(CronExpression))
            return (nameof(CronExpression), "CronExpression is required.");
        if (CronExpression.Length is < 5 or > SchedulerConstants.MaxCronExpressionLength)
            return (nameof(CronExpression), $"CronExpression must be between 5 and {SchedulerConstants.MaxCronExpressionLength} characters.");

        if (TimeZoneId is { Length: > 100 })
            return (nameof(TimeZoneId), "TimeZoneId must be at most 100 characters.");

        if (string.IsNullOrWhiteSpace(HandlerType))
            return (nameof(HandlerType), "HandlerType is required.");
        if (HandlerType.Length > 512)
            return (nameof(HandlerType), "HandlerType must be at most 512 characters.");

        if (HandlerParameters is { Length: > MaxHandlerParametersLength })
            return (nameof(HandlerParameters), $"HandlerParameters must be at most {MaxHandlerParametersLength} characters.");

        if (!Enum.IsDefined(Priority))
            return (nameof(Priority), $"Priority '{Priority}' is not a defined value.");

        if (MaxConcurrentExecutions is < 1 or > 1000)
            return (nameof(MaxConcurrentExecutions), $"MaxConcurrentExecutions must be between 1 and 1000. Current value: {MaxConcurrentExecutions}.");

        if (MaxRetries is < 0 or > 100)
            return (nameof(MaxRetries), $"MaxRetries must be between 0 and 100. Current value: {MaxRetries}.");

        if (RetryBackoffSeconds is < 1 or > 3600)
            return (nameof(RetryBackoffSeconds), $"RetryBackoffSeconds must be between 1 and 3600. Current value: {RetryBackoffSeconds}.");

        if (ExecutionTimeoutSeconds is < 1 or > 86400)
            return (nameof(ExecutionTimeoutSeconds), $"ExecutionTimeoutSeconds must be between 1 and 86400. Current value: {ExecutionTimeoutSeconds}.");

        return null;
    }

    /// <summary>
    /// Converts the CreateJobRequest to a Job entity.
    /// </summary>
    /// <returns>A Job object initialized with the properties of this request.</returns>
    public Job ToJob()
    {
        return new Job
        {
            Name = Name,
            Description = Description ?? string.Empty,
            CronExpression = CronExpression,
            TimeZoneId = TimeZoneId,
            HandlerType = HandlerType,
            HandlerParameters = HandlerParameters,
            Priority = Priority,
            MaxConcurrentExecutions = MaxConcurrentExecutions,
            MaxRetries = MaxRetries,
            RetryBackoffSeconds = RetryBackoffSeconds,
            ExecutionTimeoutSeconds = ExecutionTimeoutSeconds,
            IsActive = IsActive
        };
    }

    /// <summary>
    /// Returns a string representation of the CreateJobRequest object.
    /// </summary>
    /// <returns>A string containing the property values of the CreateJobRequest.</returns>
    public override string ToString()
    {
        return $"CreateJobRequest {{ Name = {Name}, Description = {Description}, CronExpression = {CronExpression}, TimeZoneId = {TimeZoneId}, HandlerType = {HandlerType}, HandlerParameters = {HandlerParameters} }}";
    }
}
