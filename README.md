## Getting Started

The scheduler runs jobs on cron schedules, retries failed runs with a configurable backoff, and persists jobs and executions in SQLite through EF Core. It targets .NET 10.

Add the library to your project with a project reference to `src/JobScheduler.Core/JobScheduler.Core.csproj`, for example `dotnet add reference <path>/src/JobScheduler.Core/JobScheduler.Core.csproj`. The snippets assume a project from `dotnet new console` or `dotnet new web`, with implicit usings and nullable reference types enabled.

Key types:

- `JobSchedulerBuilder` and `AddJobScheduler()` - configuration and DI registration.
- `SchedulerHostedService` - the single polling loop. It checks for due jobs and retries every 5 seconds. Register it with `AddHostedService<SchedulerHostedService>()`.
- `JobSchedulerService` - creates, updates, and queries jobs and executions.
- `ExecutionTracker` - per-job snapshot of the last run and success/failure counts.
- `IJobHandler` - the interface your job code implements.

Job code is an `IJobHandler`. Register each handler with `AddJobHandler<THandler>(name)`, and the scheduler creates it from the DI container, so its constructor can take injected services. The job's `HandlerParameters` string is passed to a `string` constructor parameter when the handler has one. `Job.HandlerType` is the registered name (the full type name when none is given), and the assembly-qualified name is also accepted. See [Registering job handlers](#registering-job-handlers).

### Registering job handlers

```csharp
services.AddJobScheduler(options => options.ConnectionString = "Data Source=scheduler.db");
services.AddSingleton<IReportStore, SqlReportStore>();
services.AddJobHandler<NightlyReportJob>("nightly-report");

// The job's HandlerType is "nightly-report"; HandlerParameters arrives as reportName.
public sealed class NightlyReportJob(IReportStore reports, string reportName) : IJobHandler
{
    public async Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken)
    {
        await reports.GenerateAsync(reportName, cancellationToken);
        return $"Generated {reportName}";
    }
}
```

- Each execution creates the handler in its own DI scope, which is disposed when the execution finishes. The scheduler does not dispose the handler instance itself.
- `JobSchedulerOptions.AllowUnregisteredHandlerTypes` (default `true`) controls handler types that were not registered. While it is `true`, such a type is created by reflection, without constructor injection, and each run logs a warning. Set it to `false` in production: `CreateJobAsync` then rejects an unregistered `HandlerType`, and execution refuses to run one.

```csharp
services.AddJobScheduler(options => options.AllowUnregisteredHandlerTypes = false);
```

### 1. Minimal console app

The library has no delegate-based job registration. The sample uses a small `LambdaJob` adapter: the job's `HandlerParameters` is a key into a dictionary of lambdas.

```csharp
using System.Collections.Concurrent;
using JobScheduler.Core;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Data;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

LambdaJob.Actions["hello"] = async ct =>
{
    Console.WriteLine($"Hello from the scheduler at {DateTime.UtcNow:HH:mm:ss}");
    await Task.Delay(100, ct);
    return "done";
};

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddJobScheduler(new JobSchedulerBuilder()
    .WithStore(new SqliteJobStore("Data Source=scheduler.db"))
    .WithMaxConcurrency(4)
    .Build());
builder.Services.AddHostedService<SchedulerHostedService>();

using var host = builder.Build();

// The repository ships no EF migrations, so create the schema directly.
using (var setup = host.Services.CreateScope())
{
    await setup.ServiceProvider.GetRequiredService<JobSchedulerContext>().Database.EnsureCreatedAsync();
}

using (var scope = host.Services.CreateScope())
{
    var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
    if (await jobs.GetByNameAsync("hello") is null)
    {
        var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();
        await scheduler.CreateJobAsync(new Job
        {
            Name = "hello",
            CronExpression = "* * * * *", // every minute
            HandlerType = typeof(LambdaJob).AssemblyQualifiedName!,
            HandlerParameters = "hello",
        });
    }
}

await host.StartAsync();
Console.WriteLine("Scheduler running. Press Enter to stop.");
Console.ReadLine();
await host.StopAsync();

public sealed class LambdaJob(string key) : IJobHandler
{
    public static readonly ConcurrentDictionary<string, Func<CancellationToken, Task<string>>> Actions = new();

    public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken) =>
        Actions[key](cancellationToken);
}
```

### 2. ASP.NET Core: hosted service and jobs from configuration

`SchedulerHostedService` is registered as an `IHostedService`, so the scheduler starts and stops with the web host. Jobs are read from the `Scheduler:Jobs` section of `appsettings.json` at startup. Jobs whose names already exist are skipped, so restarts do not create duplicates.

`appsettings.json`:

```json
{
  "ConnectionStrings": {
    "Scheduler": "Data Source=scheduler.db"
  },
  "Scheduler": {
    "MaxConcurrency": 4,
    "Jobs": [
      {
        "Name": "nightly-report",
        "CronExpression": "0 2 * * *",
        "HandlerType": "NightlyReportJob",
        "MaxRetries": 3,
        "RetryBackoffSeconds": 10
      }
    ]
  }
}
```

`Program.cs`:

```csharp
using JobScheduler.Core;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Data;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddJobScheduler(new JobSchedulerBuilder()
    .WithStore(new SqliteJobStore(builder.Configuration.GetConnectionString("Scheduler")!))
    .WithMaxConcurrency(builder.Configuration.GetValue("Scheduler:MaxConcurrency", 4))
    .Build());

builder.Services.AddHostedService<SchedulerHostedService>();

var app = builder.Build();

// The repository ships no EF migrations, so create the schema directly.
using (var setup = app.Services.CreateScope())
{
    await setup.ServiceProvider.GetRequiredService<JobSchedulerContext>().Database.EnsureCreatedAsync();
}

using (var scope = app.Services.CreateScope())
{
    var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
    var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();
    var settings = app.Configuration.GetSection("Scheduler:Jobs").Get<List<JobSettings>>() ?? [];

    foreach (var entry in settings)
    {
        if (await jobs.GetByNameAsync(entry.Name) is not null)
        {
            continue;
        }

        await scheduler.CreateJobAsync(new Job
        {
            Name = entry.Name,
            CronExpression = entry.CronExpression,
            HandlerType = entry.HandlerType,
            MaxRetries = entry.MaxRetries,
            RetryBackoffSeconds = entry.RetryBackoffSeconds,
        }, createdBy: "appsettings");
    }
}

app.Run();

public sealed class JobSettings
{
    public string Name { get; set; } = string.Empty;
    public string CronExpression { get; set; } = string.Empty;
    public string HandlerType { get; set; } = string.Empty;
    public int MaxRetries { get; set; }
    public int RetryBackoffSeconds { get; set; } = 5;
}

// Handler types are resolved by name across loaded assemblies, so the plain name in
// appsettings.json ("NightlyReportJob") is enough.
public sealed class NightlyReportJob : IJobHandler
{
    public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken) =>
        Task.FromResult("report written");
}
```

### 3. Retry policy with exponential backoff

A job can carry a `RetryPolicy`. Without one, the job's `MaxRetries` and `RetryBackoffSeconds` are used. The delay before retry is `InitialBackoffSeconds × BackoffMultiplier^(n−1)`, capped at `MaxBackoffSeconds`.

```csharp
using JobScheduler.Core;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Data;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddJobScheduler(new JobSchedulerBuilder()
    .WithStore(new SqliteJobStore("Data Source=scheduler.db"))
    .Build());
builder.Services.AddHostedService<SchedulerHostedService>();

using var host = builder.Build();

// The repository ships no EF migrations, so create the schema directly.
using (var setup = host.Services.CreateScope())
{
    await setup.ServiceProvider.GetRequiredService<JobSchedulerContext>().Database.EnsureCreatedAsync();
}

using (var scope = host.Services.CreateScope())
{
    var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
    if (await jobs.GetByNameAsync("sync-inventory") is null)
    {
        var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();
        await scheduler.CreateJobAsync(new Job
        {
            Name = "sync-inventory",
            CronExpression = "0 * * * *", // hourly, at minute 0
            HandlerType = typeof(SyncInventoryJob).AssemblyQualifiedName!,
            RetryPolicy = new RetryPolicy
            {
                MaxRetries = 5,                       // retries after the first failed attempt
                Strategy = BackoffStrategy.Exponential,
                InitialBackoffSeconds = 10,           // first retry waits 10 s
                BackoffMultiplier = 2.0,              // then 20 s, 40 s, 80 s, ...
                MaxBackoffSeconds = 600,              // never wait longer than 10 min
            },
        });
    }
}

await host.StartAsync();
Console.WriteLine("Scheduler running. Press Enter to stop.");
Console.ReadLine();
await host.StopAsync();

public sealed class SyncInventoryJob : IJobHandler
{
    public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Inventory service unavailable");
}
```

### 4. Querying execution status and history

`ExecutionTracker` is not registered by `AddJobScheduler()`, so the sample registers it. `AddJobSchedulerHealthCheck()` also registers it, plus a health check.

`GetSnapshotAsync()` returns one `JobExecutionSnapshot` per job with the last run's start time and status, success and failure counts, and average duration of successful runs. `GetExecutionHistoryAsync()` returns the most recent executions of one job, newest first.

```csharp
using JobScheduler.Core;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Data;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddJobScheduler(new JobSchedulerBuilder()
    .WithStore(new SqliteJobStore("Data Source=scheduler.db"))
    .Build());
builder.Services.AddScoped<ExecutionTracker>();

using var host = builder.Build();

// The repository ships no EF migrations, so create the schema directly.
using (var setup = host.Services.CreateScope())
{
    await setup.ServiceProvider.GetRequiredService<JobSchedulerContext>().Database.EnsureCreatedAsync();
}

using var scope = host.Services.CreateScope();
var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();
var tracker = scope.ServiceProvider.GetRequiredService<ExecutionTracker>();

var job = await jobs.GetByNameAsync("hello");
if (job is null)
{
    Console.WriteLine("Job 'hello' not found. Run the minimal console app first.");
    return;
}

// Last run status and counters.
var snapshots = await tracker.GetSnapshotAsync();
if (snapshots.TryGetValue(job.Id, out var snapshot))
{
    Console.WriteLine($"{snapshot.JobName}: last run {snapshot.LastRunAt:O} status={snapshot.LastStatus}");
    Console.WriteLine($"  ok={snapshot.SuccessCount} failed={snapshot.FailureCount} " +
                      $"avg={snapshot.AverageDurationMs} ms running={snapshot.CurrentlyRunning}");
}

// The ten most recent executions, newest first.
var history = await scheduler.GetExecutionHistoryAsync(job.Id, limit: 10);
foreach (var execution in history)
{
    Console.WriteLine($"{execution.StartedAt:O} {execution.Status,-8} attempt={execution.AttemptNumber} " +
                      $"{execution.DurationMilliseconds} ms {execution.ErrorMessage}");
}
```

### Cron format

Schedules use five fields separated by spaces. Seconds are not supported.

| Position | Field | Allowed values | Notes |
|---|---|---|---|
| 1 | Minute | `0`-`59` | |
| 2 | Hour | `0`-`23` | |
| 3 | Day of month | `1`-`31` | |
| 4 | Month | `1`-`12` or `JAN`-`DEC` | Names are case-insensitive. |
| 5 | Day of week | `0`-`6` or `SUN`-`SAT` | `0` and `SUN` are Sunday. `7` is rejected. |

Each field accepts `*` (any), lists (`1,3,5`), ranges (`1-5`), and steps (`*/15`, `0-30/10`).

| Expression | Meaning |
|---|---|
| `* * * * *` | Every minute |
| `*/15 * * * *` | Every 15 minutes |
| `0 */2 * * *` | Every two hours, on the hour |
| `0 9 * * 1-5` | 09:00 on weekdays |
| `0 0 * * SUN` | Midnight every Sunday |
| `0 2 1,15 * *` | 02:00 on the 1st and 15th of each month |

Expressions are evaluated in UTC unless the job's `TimeZoneId` is set to an IANA zone such as `America/New_York`.

Not supported: six-field (seconds) expressions, `L`, `W`, and `#`.

## HelloWorldJobHandlerExtensions

`HelloWorldJobHandlerExtensions` offers a collection of extension methods for `JobSchedulerService` that make it easy to work with the built‑in `HelloWorldJobHandler`.  
With these helpers you can create single or batched hello‑world jobs, retrieve active jobs, search by name pattern, validate a job's configuration, format its next execution time, and create recurring jobs using a simple interval.

**Usage example**

```csharp
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;

public class HelloWorldDemo
{
    public static async Task Main()
    {
        // Assume an already configured JobSchedulerService instance
        var scheduler = new JobSchedulerService(/* dependencies */);

        // 1️⃣ Create a single hello‑world job
        var job = await scheduler.CreateHelloWorldJobAsync(
            name: "DemoHello",
            cronExpression: "*/5 * * * *", // every 5 minutes
            priority: JobPriority.Normal,
            isActive: true,
            maxRetries: 2,
            timeoutSeconds: 30,
            createdBy: "demo");

        // 2️⃣ Create a batch of jobs
        var batch = await scheduler.CreateHelloWorldJobsBatchAsync(
            baseName: "BatchJob",
            count: 3,
            startIndex: 1,
            cronExpression: "0 * * * *", // hourly
            createdBy: "demo");

        // 3️⃣ Retrieve all active hello‑world jobs
        IReadOnlyList<Job> activeJobs = await scheduler.GetActiveHelloWorldJobsAsync();

        // 4️⃣ Find jobs whose name contains "Demo"
        IReadOnlyList<Job> found = await scheduler.FindHelloWorldJobsByNameAsync("Demo");

        // 5️⃣ Validate a job configuration
        bool isValid = job.ValidateHelloWorldJobConfiguration();

        // 6️⃣ Get a human‑readable next execution time
        string next = job.GetNextExecutionTime();
        Console.WriteLine($"Next execution: {next}");

        // 7️⃣ Create a recurring hello‑world job that runs every 10 minutes
        var recurring = await scheduler.CreateRecurringHelloWorldJobAsync(
            name: "RecurringHello",
            intervalMinutes: 10,
            createdBy: "demo");

        Console.WriteLine("Demo completed.");
    }
}

## EmailSendingJobHandlerExtensions

`EmailSendingJobHandlerExtensions` provides a set of extension methods for `JobSchedulerService` to simplify the creation and management of email sending jobs. These extensions enable you to create single or batched email sending jobs, retrieve active jobs, find jobs by name pattern, validate job configurations, and get the next execution time in a human-readable format.

**Usage example**

```csharp
using System;
using System.Threading.Tasks;
using JobScheduler.Core.Services;

public class EmailSendingDemo
{
    public static async Task Main()
    {
        // Assume an already configured JobSchedulerService instance
        var scheduler = new JobSchedulerService(/* dependencies */);

        // Create a single email sending job
        var emailJob = await scheduler.CreateEmailSendingJobAsync(
            name: "DemoEmail",
            emailConfig: "{\"to\":\"example@example.com\",\"subject\":\"Hello\"}",
            cronExpression: "*/5 * * * *", // every 5 minutes
            priority: JobPriority.Normal,
            isActive: true,
            maxRetries: 2,
            timeoutSeconds: 30,
            createdBy: "demo");

        // Create a batch of email sending jobs
        var emailBatch = await scheduler.CreateEmailSendingJobsBatchAsync(
            baseName: "BatchEmail",
            emailConfig: "{\"to\":\"example@example.com\",\"subject\":\"Hello\"}",
            cronExpression: "0 * * * *", // hourly
            count: 3,
            startIndex: 1,
            createdBy: "demo");

        // Retrieve all active email sending jobs
        var activeEmailJobs = await scheduler.GetActiveEmailSendingJobsAsync();

        // Find email sending jobs by name pattern
        var foundEmailJobs = await scheduler.FindEmailSendingJobsByNameAsync("Demo");

        // Validate an email job configuration
        bool isValidEmailJob = emailJob.ValidateEmailJobConfiguration();

        // Get the next execution time for an email job
        string nextExecutionTime = emailJob.GetNextExecutionTime();
        Console.WriteLine($"Next execution: {nextExecutionTime}");

        Console.WriteLine("Demo completed.");
    }
}

These extensions streamline common email sending job scenarios while keeping the core scheduler logic untouched.

## JobValidationExceptionTests

The `JobValidationExceptionTests` class verifies the behavior of the `JobValidationException` exception, including constructor overloads and property mutability.

**Usage example**

```csharp
using JobScheduler.Core.Exceptions;

// Creating an exception with only a message
var ex1 = new JobValidationException("Job validation failed");
// ex1.Message == "Job validation failed"
// ex1.PropertyName == null

// Creating an exception with message and property name
var ex2 = new JobValidationException("Invalid priority", "Priority");
// ex2.Message == "Invalid priority"
// ex2.PropertyName == "Priority"

// Creating an exception with message and inner exception
var inner = new InvalidOperationException("Inner failure");
var ex3 = new JobValidationException("Validation error occurred", inner);
// ex3.Message == "Validation error occurred"
// ex3.InnerException == inner

// Modifying the PropertyName after construction
ex1.PropertyName = "JobId";
// ex1.PropertyName == "JobId"
```
```
```

## JobSchedulerExceptionExtensionsTests

The `JobSchedulerExceptionExtensionsTests` class verifies the behavior of the extension methods for `JobSchedulerException`,
including formatting details, checking specific error codes, and generating a summary dictionary.

**Usage example**

```csharp
using JobScheduler.Core.Exceptions;

// Create an exception with an error code
var exception = new JobSchedulerException("Something went wrong", "JOB-123");

// Get formatted details (includes error code)
string details = exception.FormatDetails();
// details == "Something went wrong (Error Code: JOB-123)"

// Check if the exception matches a specific error code
bool isMatch = exception.IsSpecificError("JOB-123");
// isMatch == true

// Get a summary of the exception as a dictionary
var summary = exception.GetSummary();
// summary contains Type, Message, and ErrorCode
```

## JobSchedulerExceptionTests

The `JobSchedulerExceptionTests` class verifies the behavior of the `JobSchedulerException` exception,
including constructor overloads, property behavior, and validation of null arguments.

**Usage example**

```csharp
using JobScheduler.Core.Exceptions;

// Creating an exception with only a message
var ex1 = new JobSchedulerException("Job scheduler failed");
// ex1.Message == "Job scheduler failed"
// ex1.ErrorCode == null

// Creating an exception with message and error code
var ex2 = new JobSchedulerException("Job scheduler failed", "SCH-001");
// ex2.Message == "Job scheduler failed"
// ex2.ErrorCode == "SCH-001"

// Creating an exception with message and inner exception
var inner = new InvalidOperationException("Inner failure");
var ex3 = new JobSchedulerException("Job scheduler failed", inner);
// ex3.Message == "Job scheduler failed"
// ex3.InnerException == inner
```
```

## ConcurrencyExceptionTests

The `ConcurrencyExceptionTests` class verifies the behavior of the `ConcurrencyException` exception,
which is thrown when job execution exceeds concurrency limits. It tests constructor behavior,
message formatting, property mutability, and inheritance from `JobSchedulerException`.

**Usage example**

```csharp
using JobScheduler.Core.Exceptions;

// Creating a concurrency exception with job ID and counts
var jobId = Guid.Parse("12345678-1234-1234-1234-123456789012");
var ex = new ConcurrencyException(jobId, 5, 3);
// ex.Message == "Job 12345678-1234-1234-1234-123456789012 cannot execute: current concurrent executions (5) exceed maximum allowed (3)."
// ex.JobId == jobId
// ex.CurrentConcurrentExecutions == 5
// ex.MaxAllowed == 3
// ex.ErrorCode == "CONCURRENCY_LIMIT_EXCEEDED"

// Properties can be modified after construction
ex.JobId = Guid.NewGuid();
ex.CurrentConcurrentExecutions = 99;
ex.MaxAllowed = 100;
```

## ExecutionExceptionTests

The `ExecutionExceptionTests` class verifies the behavior of the `ExecutionException` exception,
including constructor overloads for setting execution ID, job ID, attempt number, and inner exception,
as well as property mutability and inheritance from `JobSchedulerException`.

**Usage example**

```csharp
using JobScheduler.Core.Exceptions;

// Creating an exception with execution ID and job ID (defaults attempt number to 0)
var executionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
var jobId = Guid.Parse("22222222-2222-2222-2222-222222222222");
var ex1 = new ExecutionException("Job failed", executionId, jobId);
// ex1.ExecutionId == executionId
// ex1.JobId == jobId
// ex1.AttemptNumber == 0

// Creating an exception with attempt number specified
var ex2 = new ExecutionException("Job failed on retry", executionId, jobId, 3);
// ex2.AttemptNumber == 3

// Creating an exception with inner exception
var inner = new InvalidOperationException("Database connection failed");
var ex3 = new ExecutionException("Job execution failed", executionId, jobId, inner);
// ex3.InnerException == inner

// Properties can be modified after construction
ex1.ExecutionId = Guid.NewGuid();
ex1.JobId = Guid.NewGuid();
ex1.AttemptNumber = 5;
```
```

## JobNotFoundExceptionTests

The `JobNotFoundExceptionTests` class verifies the behavior of the `JobNotFoundException` exception, including constructor overloads for GUID and string job identifiers, property mutability, and inheritance from `JobSchedulerException`.

**Usage example**



## CSV export
## CSV export

`CsvExportFormatter` provides CSV serialization for jobs, executions, and execution
statistics, as well as parsing for job CSV data:

- `ExportJobsToCsv(IEnumerable<Job>)` writes one row per job, including scheduling,
  retry, execution, and success-rate information.
- `ExportExecutionsToCsv(IEnumerable<JobExecution>)` writes execution identifiers,
  status, timestamps, duration, error and retry details, and output.
- `ExportStatisticsToCsv(Dictionary<Guid, (int Total, int Successful, long AvgTime)>)`
  writes aggregate totals, successful execution counts, calculated success rates, and
  average execution times for each job.
- `ParseJobsCsv(string)` skips the header and converts valid data rows from the job
  export format into `JobCsvRow` instances. Rows with fewer than 14 fields are ignored.

The header written by `ExportJobsToCsv` contains these columns, in order:

| CSV column | `JobCsvRow` property |
| --- | --- |
| `ID` | `Id` |
| `Name` | `Name` |
| `Description` | `Description` |
| `CronExpression` | `CronExpression` |
| `Priority` | `Priority` |
| `Status` | `Status` |
| `Active` | `IsActive` |
| `HandlerType` | `HandlerType` |
| `MaxRetries` | `MaxRetries` |
| `ExecutionTimeout` | `ExecutionTimeoutSeconds` |
| `NextExecution` | `NextExecution` |
| `LastExecution` | `LastExecution` |
| `TotalExecutions` | `TotalExecutions` |
| `SuccessRate` | `SuccessRate` |

Export jobs to a file with `File.WriteAllText`:

```csharp
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Formatters;

var jobs = new List<Job>
{
    new()
    {
        Name = "Daily report",
        Description = "Generates the daily report",
        CronExpression = "0 8 * * *",
        HandlerType = "DailyReportHandler"
    }
};

var csv = CsvExportFormatter.ExportJobsToCsv(jobs);
File.WriteAllText("jobs.csv", csv);
```

## EventPublisher

`EventPublisher` is the in-memory implementation of `IEventPublisher` in
`src/JobScheduler.Core/Events`. It provides type-safe, asynchronous pub/sub for
scheduler lifecycle events. Published events are queued on a bounded channel and
subscriber handlers run in the background; handler failures are logged without
preventing the other handlers from running.

The main APIs are:

- `PublishAsync<TEvent>(TEvent eventData)` queues an `ISchedulerEvent` for all
  subscribers registered for that exact event type. The returned task represents
  queueing the event, not completion of every subscriber.
- `Subscribe<TEvent>(Func<TEvent, Task> handler)` registers an asynchronous handler
  and returns an `IDisposable` subscription token. Dispose the token to stop receiving
  that event type.
- `Unsubscribe<TEvent>(object subscriptionToken)` explicitly removes the subscription
  represented by a token returned from `Subscribe<TEvent>`.
- `WaitForEventAsync<TEvent>(TimeSpan timeout)` completes when the next event of the
  requested type is published. This is useful for tests and coordination. In the
  current implementation, the `timeout` argument is accepted but is not enforced, so
  callers that require a deadline should apply their own cancellation or timeout.
- `GetActiveEventTypes()` returns the fully qualified names of event types that
  currently have subscribers.
- `GetSubscriberCount<TEvent>()` returns the number of handlers registered for an
  event type.
- `ClearSubscriptions<TEvent>()` removes every handler registered for one event type.
  `ClearAllSubscriptions()` is also available to remove all event subscriptions.

`PublishAsync`, `Subscribe`, `Unsubscribe`, and `WaitForEventAsync` are declared by
`IEventPublisher`. The inspection and clearing APIs are exposed by the concrete
`EventPublisher` class.

All events implement `ISchedulerEvent`, which supplies `EventId`, `JobId`, optional
`ExecutionId`, `OccurredAtUtc`, and the string `EventType` discriminator.
`IEventPublisher.cs` declares `SchedulerEventBase` and these concrete event types:

- `JobCreatedEvent`
- `JobExecutionStartedEvent`
- `JobExecutionCompletedEvent`
- `JobExecutionFailedEvent`
- `JobExecutionExhaustedEvent`
- `JobExecutionTimedOutEvent`
- `JobExecutionInterruptedEvent`
- `JobSuspendedEvent`
- `JobResumedEvent`
- `JobDeletedEvent`
- `SchedulerErrorEvent`

Subscribe and publish an event as follows:

```csharp
using JobScheduler.Core.Events;
using Microsoft.Extensions.Logging.Abstractions;

using var publisher = new EventPublisher(NullLogger<EventPublisher>.Instance);

using var subscription = publisher.Subscribe<JobCreatedEvent>(createdEvent =>
{
    Console.WriteLine($"Created job: {createdEvent.JobName} ({createdEvent.JobId})");
    return Task.CompletedTask;
});

await publisher.PublishAsync(new JobCreatedEvent
{
    JobId = Guid.NewGuid(),
    JobName = "Daily report",
    CreatedBy = "scheduler"
});

// Disposing subscription (automatically at the end of this scope) unsubscribes it.
```

## Health endpoints

The HealthController provides the following endpoints:

- `GET /api/health/live` - Liveness probe. Returns 200 if the service is running.
- `GET /api/health/ready` - Readiness probe. Returns 200 if the service is ready to handle requests (database connected), 503 otherwise.
- `GET /api/health/status` - Detailed health status. Returns 200 with a HealthStatusResponse object containing:
    - Timestamp: Current UTC timestamp
    - Version: Application version (hardcoded to "1.1.0")
    - Status: Overall status ("OK" or "Degraded")
    - Database: Database status (Available, LastChecked, ErrorMessage)
    - Jobs: Job statistics (TotalCount, ActiveCount)
    - Executions: Execution statistics (TotalCount, SuccessRate)
    - Memory: Memory usage (UsageMb, Threshold)
- `GET /api/health/diagnostics` - Detailed diagnostics. Returns 200 with a DiagnosticsResponse object containing:
    - Timestamp: Current UTC timestamp
    - MachineName: Machine name
    - ProcessorCount: Number of processors
    - RuntimeVersion: .NET runtime version
    - Memory: Memory diagnostics (TotalMemoryMb, ManagedHeapSizeMb, Gen0Collections, Gen1Collections, Gen2Collections)
    - SystemStatistics: System statistics (TotalJobs, ActiveJobs, TotalExecutions, AverageSuccessRate, AverageExecutionTimeMs)
    - RecentErrors: List of recent error log entries (Message, Count, LastOccurred)

Example Kubernetes liveness and readiness probe configuration:

```yaml
livenessProbe:
  httpGet:
    path: /api/health/live
    port: 80
  initialDelaySeconds: 30
  periodSeconds: 10
readinessProbe:
  httpGet:
    path: /api/health/ready
    port: 80
  initialDelaySeconds: 5
  periodSeconds: 10
```

## Distributed locking

`DistributedJobLockService` in `src/JobScheduler.Core/Services` provides
database-backed, per-job locking for scheduler deployments with multiple running
instances. Every instance must use the same scheduler database and a unique,
stable instance ID. A unique row for each job and EF Core write concurrency ensure
that only one instance can acquire a valid lock; after a lock expires, another
instance can take it over.

The service exposes these operations:

- `TryAcquireLockAsync(jobId, holderInstanceId, lockDuration)` creates a lock when
  none exists, renews it when the same instance already owns it, or takes over an
  expired lock. It returns `false` when another instance owns a non-expired lock or
  wins a concurrent acquisition race. The holder ID must not be blank and the
  duration must be positive.
- `ReleaseLockAsync(jobId, holderInstanceId)` removes the lock only when it belongs
  to the calling instance. A missing lock or a different holder is a no-op.
- `IsLockedAsync(jobId)` returns `true` only when the job has a non-expired lock.
- `RenewLockAsync(jobId, holderInstanceId, lockDuration)` extends a non-expired lock
  owned by the calling instance and returns whether renewal succeeded.
- `GetActiveLocksAsync()` returns all non-expired locks, ordered by acquisition time.
- `CleanExpiredLocksAsync()` removes expired rows and returns the number removed.
  Run it periodically to prevent old lock records from accumulating.

`DistributedJobLock` stores the persisted lock state:

| Field | Meaning |
| --- | --- |
| `Id` | Unique lock-row identifier, initialized to a new GUID. |
| `JobId` | Identifier of the job protected by the lock. |
| `HolderInstanceId` | Identifier of the scheduler instance that owns the lock. |
| `AcquiredAt` | UTC time at which the current holder acquired the lock. |
| `ExpiresAt` | UTC time at which the lock becomes eligible for takeover. |

The entity's `IsExpired(DateTime? utcNow = null)` helper tests `ExpiresAt` against
the supplied UTC time, or against `DateTime.UtcNow` when no time is supplied.

The following example represents the same job being considered by two scheduler
instances. In an application, each instance should create its own scoped
`JobSchedulerContext`; both contexts must connect to the same database.

```csharp
using JobScheduler.Core.Data;
using JobScheduler.Core.Services;
using Microsoft.EntityFrameworkCore;

var jobId = Guid.Parse("12345678-1234-1234-1234-123456789012");
var lockDuration = TimeSpan.FromMinutes(2);

var options = new DbContextOptionsBuilder<JobSchedulerContext>()
    .UseSqlServer(sharedConnectionString)
    .Options;

await using var nodeAContext = new JobSchedulerContext(options);
await using var nodeBContext = new JobSchedulerContext(options);

var nodeALocks = new DistributedJobLockService(nodeAContext);
var nodeBLocks = new DistributedJobLockService(nodeBContext);

if (await nodeALocks.TryAcquireLockAsync(jobId, "scheduler-node-a", lockDuration))
{
    try
    {
        // A competing instance receives false while node A's lock is valid.
        bool nodeBAcquired = await nodeBLocks.TryAcquireLockAsync(
            jobId,
            "scheduler-node-b",
            lockDuration);

        // Renew before expiry when the protected work can run for longer.
        bool renewed = await nodeALocks.RenewLockAsync(
            jobId,
            "scheduler-node-a",
            lockDuration);

        // Execute the job only while this instance owns a valid lock.
        if (renewed)
        {
            await ExecuteJobAsync(jobId);
        }
    }
    finally
    {
        await nodeALocks.ReleaseLockAsync(jobId, "scheduler-node-a");
    }
}

bool currentlyLocked = await nodeBLocks.IsLockedAsync(jobId);
IReadOnlyList<DistributedJobLock> activeLocks =
    await nodeBLocks.GetActiveLocksAsync();
int expiredLocksRemoved = await nodeBLocks.CleanExpiredLocksAsync();
```

## JobDependencyService

`JobDependencyService` manages prerequisite relationships between jobs while
preserving a directed acyclic graph (DAG). It can be constructed with a
`JobSchedulerContext` (and an optional `ILogger<JobDependencyService>`) or
resolved as `IJobDependencyService` after registering the scheduler services.

- `AddDependencyAsync(jobId, dependsOnJobId, createdBy)` records that `jobId`
  must run after `dependsOnJobId`. Both jobs must already exist. Adding the same
  relationship again is harmless, while self-dependencies are rejected with a
  `JobValidationException`.
- `RemoveDependencyAsync(jobId, dependsOnJobId)` removes that relationship. It
  is a no-op when the relationship does not exist.
- `GetTopologicalOrderAsync()` returns all jobs in execution order, with every
  prerequisite before the jobs that depend on it. If persisted data contains a
  cycle, only the jobs that can be ordered are returned and a warning is logged.
- `ValidateGraphAsync()` checks the complete persisted graph and returns a
  `DependencyGraphValidationResult`. Its `IsValid` property indicates whether
  the graph is a DAG, `CycleNodes` contains the job IDs in a detected cycle, and
  `Message` provides a human-readable summary.

`AddDependencyAsync` throws `CyclicDependencyException` when the proposed
relationship would create a cycle. The exception derives from
`JobSchedulerException`, has the error code `CYCLIC_DEPENDENCY_DETECTED`, and
exposes the attempted dependent and prerequisite IDs through `JobId` and
`DependsOnJobId`.

The following example creates two jobs and makes the report job wait for the
import job:

```csharp
using JobScheduler.Core.Data;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Exceptions;
using JobScheduler.Core.Services;

// Assume context is a configured JobSchedulerContext for the application.
var importJob = new Job
{
    Name = "Import orders",
    CronExpression = "0 * * * *",
    HandlerType = "ImportOrdersJobHandler"
};
var reportJob = new Job
{
    Name = "Build sales report",
    CronExpression = "5 * * * *",
    HandlerType = "BuildSalesReportJobHandler"
};

context.Jobs.AddRange(importJob, reportJob);
await context.SaveChangesAsync();

IJobDependencyService dependencies = new JobDependencyService(context);

// reportJob is the dependent; importJob is its prerequisite.
await dependencies.AddDependencyAsync(
    reportJob.Id,
    importJob.Id,
    createdBy: "sales-pipeline");

DependencyGraphValidationResult validation =
    await dependencies.ValidateGraphAsync();

if (!validation.IsValid)
{
    Console.WriteLine(validation.Message);
}

IReadOnlyList<Job> executionOrder =
    await dependencies.GetTopologicalOrderAsync();
// importJob appears before reportJob in executionOrder.

try
{
    // Reversing an existing edge would close a cycle and throw.
    await dependencies.AddDependencyAsync(importJob.Id, reportJob.Id);
}
catch (CyclicDependencyException ex)
{
    Console.WriteLine($"Rejected dependency {ex.JobId} -> {ex.DependsOnJobId}");
}

// Remove the relationship when the report no longer requires the import.
await dependencies.RemoveDependencyAsync(reportJob.Id, importJob.Id);
```

## ConcurrencyManager

`ConcurrencyManager` enforces global and per-job execution limits using the
current execution state from an `IExecutionRepository`. It also maintains local
in-memory counters that callers can update as executions start and finish.

Construct it with an execution repository to use
`SchedulerConstants.DefaultMaxConcurrentJobs` as the global limit and no
logger. The other constructor accepts an explicit `maxGlobalConcurrency` and
an optional `ILogger<ConcurrencyManager>`; its global-limit argument also
defaults to `SchedulerConstants.DefaultMaxConcurrentJobs`.

- `CanExecuteAsync(job)` returns `false` when the repository's global running
  count has reached the configured global limit, when a job marked
  `DisallowConcurrentExecution` already has a running instance, or when the
  job's `MaxConcurrentExecutions` limit has been reached. Otherwise it returns
  `true`.
- `EnsureCanExecuteAsync(job)` performs the same check and throws a
  `ConcurrencyException` when execution is not allowed.
- `IncrementConcurrencyCount(jobId)` and
  `DecrementConcurrencyCount(jobId)` update the local per-job and global
  counters. Counts are prevented from going below zero.
- `GetJobConcurrencyCount(jobId)` returns the cached count for one job, or zero
  if the job has no cached count. `GetGlobalConcurrencyCount()` returns the
  local global count.
- `SynchronizeWithDatabaseAsync()` rebuilds the per-job cache from running
  executions in the repository and replaces the local global count with the
  repository's authoritative concurrent-running count. Call it during startup
  and periodically when other scheduler nodes can start executions.
- `GetConcurrencyStats()` returns a dictionary containing `GlobalRunning`,
  `GlobalLimit`, `JobsWithExecutions`, and `TotalCachedJobs`.

The admission methods query persisted execution state; incrementing and
decrementing the local counters does not itself create or update an execution
record in the repository.

**Usage example**

```csharp
using System.Collections.Generic;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Exceptions;
using JobScheduler.Core.Services;

// Assume executionRepository is the application's configured repository.
IExecutionRepository executionRepository = /* resolve from dependency injection */;

// Uses SchedulerConstants.DefaultMaxConcurrentJobs as the global limit.
var concurrency = new ConcurrencyManager(executionRepository);

// An explicit limit and optional ILogger<ConcurrencyManager> can also be supplied:
// var concurrency = new ConcurrencyManager(executionRepository, 20, logger);

var job = new Job
{
    Name = "Import orders",
    CronExpression = "*/5 * * * *",
    HandlerType = "ImportOrdersJobHandler",
    MaxConcurrentExecutions = 2
};

await concurrency.SynchronizeWithDatabaseAsync();

if (await concurrency.CanExecuteAsync(job))
{
    bool incremented = false;
    try
    {
        // Rechecks the limits and throws ConcurrencyException if capacity was lost.
        await concurrency.EnsureCanExecuteAsync(job);
        concurrency.IncrementConcurrencyCount(job.Id);
        incremented = true;

        // Run the job and persist its execution state here.
    }
    catch (ConcurrencyException ex)
    {
        Console.WriteLine(ex.Message);
    }
    finally
    {
        if (incremented)
            concurrency.DecrementConcurrencyCount(job.Id);
    }
}

int jobCount = concurrency.GetJobConcurrencyCount(job.Id);
int globalCount = concurrency.GetGlobalConcurrencyCount();
Dictionary<string, int> stats = concurrency.GetConcurrencyStats();
```

## RetryService

`RetryService` evaluates failed executions, calculates retry timing, creates the
next execution record, and reports retry activity from an `IExecutionRepository`.

- `ShouldRetryAsync(job, execution)` returns `false` when either argument is
  `null`, when `execution.AttemptNumber` is greater than `job.MaxRetries`, or
  when `execution.IsRetryable` is `false`. Otherwise it returns `true`.
- `CalculateNextRetryTime(job, failedExecution)` adds the delay from
  `CalculateBackoffDelay` to `failedExecution.CompletedAt`. If `CompletedAt` is
  `null`, it uses the current UTC time. A `null` argument causes an
  `ArgumentNullException`.
- `CalculateBackoffDelay(job, attemptNumber)` calculates exponential backoff as
  `RetryBackoffSeconds * 2^(attemptNumber - 1)`. Attempts 0 and 1 both use the
  base delay. A base delay of zero or less becomes one second, and the result is
  clamped from one second through `max(1, ExecutionTimeoutSeconds)`. A `null`
  job or negative attempt number causes an exception.
- `CreateRetryExecution(job, failedExecution)` creates a new running execution
  with a new ID, the job ID, the current UTC start time, the failed execution's
  executor name, `IsRetryable` set to `true`, and its attempt number incremented
  by one. It throws `ArgumentNullException` if either argument is `null`.
- `IsRetryBudgetExceededAsync(jobId, retryBudgetCount, timeWindowMinutes)`
  queries executions between the current UTC time minus the window and the
  current UTC time. It returns `true` only when the number of failed executions
  for the specified job is greater than the budget. The defaults are five
  failures in five minutes.
- `GetRetryStatisticsAsync(jobId)` reports total executions, failed executions,
  total retries (the sum of `AttemptNumber - 1` for failures), average retries
  per failure, the latest failure completion time, and the percentage of
  executions started within the last hour that failed. Counts and rates that
  have no matching failures or recent executions are zero; the last failure
  time is `null` when there are no failures.
- `CalculateRetryDelay(attemptNumber, strategy, baseDelaySeconds)` returns a
  `TimeSpan` using a zero-based attempt index. `Exponential` uses
  `baseDelaySeconds * 2^attemptNumber`, `Linear` uses
  `baseDelaySeconds * (attemptNumber + 1)`, and `Fixed` always uses the base
  delay. An unrecognized enum value also uses the base delay. The default base
  delay is five seconds.

`JobRetryBackoffStrategy` has these values:

- `Exponential`: doubles the delay for each successive attempt.
- `Linear`: adds one base-delay unit for each successive attempt.
- `Fixed`: keeps the delay equal to the base delay.

**Usage example**

```csharp
using System;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;

// Assume both repositories are configured application services.
IJobRepository jobRepository = /* resolve from dependency injection */;
IExecutionRepository executionRepository = /* resolve from dependency injection */;
var retries = new RetryService(jobRepository, executionRepository);

var job = new Job
{
    MaxRetries = 3,
    RetryBackoffSeconds = 5,
    ExecutionTimeoutSeconds = 60
};

var failedExecution = new JobExecution
{
    JobId = job.Id,
    Status = JobScheduler.Core.Constants.ExecutionStatus.Failed,
    CompletedAt = DateTime.UtcNow,
    AttemptNumber = 1,
    ExecutorName = "worker-1",
    IsRetryable = true
};

if (await retries.ShouldRetryAsync(job, failedExecution) &&
    !await retries.IsRetryBudgetExceededAsync(job.Id))
{
    DateTime retryAt = retries.CalculateNextRetryTime(job, failedExecution);
    JobExecution nextExecution = retries.CreateRetryExecution(job, failedExecution);
    Console.WriteLine($"Attempt {nextExecution.AttemptNumber} at {retryAt:O}");
}

TimeSpan preview = retries.CalculateRetryDelay(
    attemptNumber: 2,
    strategy: JobRetryBackoffStrategy.Exponential,
    baseDelaySeconds: 5); // 20 seconds

RetryStatistics statistics = await retries.GetRetryStatisticsAsync(job.Id);
Console.WriteLine($"Failure rate: {statistics.RecentFailureRate:F1}%");
```

## Retries and failure handling

This section covers how a job's `RetryPolicy` shapes retries, how to get alerted when
attempts fail, how to bound a job's run time, and how to read failure history. The
examples start from the same setup. `AddJobSchedulerHealthCheck()` registers
`ExecutionTracker`, which the last example needs.

```csharp
using JobScheduler.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var services = new ServiceCollection()
    .AddLogging()
    .AddJobScheduler(o => o.ConnectionString = "Data Source=scheduler.db")
    .AddJobSchedulerHealthCheck()
    .BuildServiceProvider();
```

### Configuring a RetryPolicy

`RetryPolicy` is attached to a job through `Job.RetryPolicy`. Its fields are:

- `MaxRetries`: retries after the first attempt (default 3).
- `InitialBackoffSeconds`: the base delay (default 5).
- `MaxBackoffSeconds`: the cap on any single delay (`MaxDelay`, default 300).
- `BackoffMultiplier`: the growth factor for exponential backoff (default 2.0).
- `Strategy`: `BackoffStrategy.Fixed`, `Linear`, or `Exponential`.
- `RetryOnTimeout` (default `true`) and `RetryOnCancellation` (default `false`).
- `RetryableExceptions`: a comma-separated list of exception type names. Leave it empty to retry every exception.

`CalculateBackoffDelay(n)` gives the wait before retry `n`, and the result is always
capped at `MaxBackoffSeconds`:

| Strategy | Formula | Example with `InitialBackoffSeconds = 5`, `MaxBackoffSeconds = 60` |
|---|---|---|
| `Fixed` | `Initial` | 5s, 5s, 5s, ... |
| `Linear` | `Initial * n` | 5s, 10s, 15s, 20s, ... |
| `Exponential` | `Initial * Multiplier^(n-1)` | 5s, 10s, 20s, 40s, 60s (capped) |

There is no jitter option. Delays are deterministic, so `MaxBackoffSeconds` is the
only upper bound.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var services = new ServiceCollection()
    .AddLogging()
    .AddJobScheduler(o => o.ConnectionString = "Data Source=scheduler.db")
    .AddJobSchedulerHealthCheck()
    .BuildServiceProvider();

// Fixed: every retry waits 10 seconds.
var fixedPolicy = new RetryPolicy
{
    Strategy = BackoffStrategy.Fixed,
    MaxRetries = 3,
    InitialBackoffSeconds = 10,
    MaxBackoffSeconds = 10
};

// Exponential: waits 5s, 10s, 20s, 40s, then 60s (capped by MaxBackoffSeconds).
var exponentialPolicy = new RetryPolicy
{
    Strategy = BackoffStrategy.Exponential,
    MaxRetries = 5,
    InitialBackoffSeconds = 5,
    BackoffMultiplier = 2.0,
    MaxBackoffSeconds = 60
};

// Linear: waits 5s, 10s, 15s, ... capped at 60s.
var linearPolicy = new RetryPolicy
{
    Strategy = BackoffStrategy.Linear,
    MaxRetries = 5,
    InitialBackoffSeconds = 5,
    MaxBackoffSeconds = 60
};

exponentialPolicy.EnsureValid(); // throws JobValidationException for invalid values

var job = new Job
{
    Name = "invoice-sync",
    CronExpression = "*/15 * * * *",
    HandlerType = typeof(InvoiceSyncHandler).AssemblyQualifiedName!,
    RetryPolicy = exponentialPolicy
};

using var scope = services.CreateScope();
var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();
Job created = await scheduler.CreateJobAsync(job, "ops-team");
Console.WriteLine($"Created {created.Name} with {created.RetryPolicy}");

public sealed class InvoiceSyncHandler : IJobHandler
{
    public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken) => Task.FromResult("ok");
}
```

`EnsureValid()` requires `MaxRetries >= 0`, `InitialBackoffSeconds` and `MaxBackoffSeconds`
to be non-negative with `Initial <= Max`, and `BackoffMultiplier >= 1`.

### Alerting on failures

`IEventPublisher` is registered as a singleton. Subscribe to the event types you care
about and dispose the returned tokens to stop receiving them. Handlers run in the
background, and a handler that throws is logged without blocking the other handlers.

- `JobExecutionFailedEvent`: fires for each failed attempt. Check `WillRetry` to tell a
  transient failure from a final one.
- `JobExecutionTimedOutEvent`: fires for each timed-out attempt. A timeout also publishes
  a `JobExecutionFailedEvent`, so subscribe to only one of them per alert to avoid
  duplicate alerts.
- `JobExecutionExhaustedEvent`: fires once, when the last attempt fails and no retries
  remain. It carries `TotalAttempts` and `MaxRetries`.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var services = new ServiceCollection()
    .AddLogging()
    .AddJobScheduler(o => o.ConnectionString = "Data Source=scheduler.db")
    .AddJobSchedulerHealthCheck()
    .BuildServiceProvider();

// IEventPublisher is registered as a singleton, so subscriptions live for the app's lifetime.
var events = services.GetRequiredService<IEventPublisher>();
var logger = services.GetRequiredService<ILogger<JobFailureAlerts>>();
using var alerts = new JobFailureAlerts(events, logger);

public sealed class JobFailureAlerts : IDisposable
{
    private readonly IDisposable _failed;
    private readonly IDisposable _timedOut;
    private readonly IDisposable _exhausted;

    public JobFailureAlerts(IEventPublisher events, ILogger<JobFailureAlerts> logger)
    {
        // Fires for every failed attempt, including attempts that will be retried.
        _failed = events.Subscribe<JobExecutionFailedEvent>(e =>
        {
            logger.LogWarning(
                "Job {JobName} attempt {Attempt} failed: {Error} (will retry: {WillRetry})",
                e.JobName, e.RetryAttempt, e.ErrorMessage, e.WillRetry);
            return Task.CompletedTask;
        });

        // Timeouts are also published as JobExecutionFailedEvent, so this handler is for timeout-specific routing only.
        _timedOut = events.Subscribe<JobExecutionTimedOutEvent>(e =>
        {
            logger.LogWarning("Job {JobName} timed out after {Seconds}s", e.JobName, e.TimeoutSeconds);
            return Task.CompletedTask;
        });

        // Fires once, after the last attempt failed and no retries remain.
        _exhausted = events.Subscribe<JobExecutionExhaustedEvent>(async e =>
        {
            logger.LogError(
                "Job {JobName} failed permanently after {Attempts} attempts (max retries {MaxRetries}): {Error}",
                e.JobName, e.TotalAttempts, e.MaxRetries, e.ErrorMessage);
            await Task.Delay(TimeSpan.Zero); // replace with a real notification call, e.g. an HTTP alert
        });
    }

    public void Dispose()
    {
        _failed.Dispose();
        _timedOut.Dispose();
        _exhausted.Dispose();
    }
}
```

### Per-job timeout

`Job.ExecutionTimeoutSeconds` sets the limit for a single attempt. The default is 300
seconds. The executor cancels the handler's `CancellationToken` when the limit is reached,
so the handler must pass that token to the work it awaits. A handler that ignores the
token keeps running after the timeout.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var services = new ServiceCollection()
    .AddLogging()
    .AddJobScheduler(o => o.ConnectionString = "Data Source=scheduler.db")
    .AddJobSchedulerHealthCheck()
    .BuildServiceProvider();

var job = new Job
{
    Name = "nightly-export",
    CronExpression = "0 2 * * *",
    HandlerType = typeof(NightlyExportHandler).AssemblyQualifiedName!,
    ExecutionTimeoutSeconds = 900 // 15 minutes; the default is 300
};

job.EnsureValid(); // throws JobValidationException if the timeout is <= 0

public sealed class NightlyExportHandler : IJobHandler
{
    public async Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken)
    {
        // Pass the token to every awaited call so the timeout can stop the work.
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        return "exported 1204 rows";
    }
}
```

### Reading failure history

`ExecutionTracker` returns per-job counters (`SuccessCount`, `FailureCount`,
`LastStatus`, `CurrentlyRunning`) through `GetSnapshotAsync()`. It does not return
individual attempts. To see the failed attempts themselves, use
`JobSchedulerService.GetRecentFailedExecutionsAsync` across all jobs, or
`GetExecutionHistoryAsync` for one job. Both return `JobExecution` rows with
`AttemptNumber`, `ErrorMessage`, and `StartedAt`.

```csharp
using System;
using System.Linq;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var services = new ServiceCollection()
    .AddLogging()
    .AddJobScheduler(o => o.ConnectionString = "Data Source=scheduler.db")
    .AddJobSchedulerHealthCheck() // registers ExecutionTracker
    .BuildServiceProvider();

using var scope = services.CreateScope();
var tracker = scope.ServiceProvider.GetRequiredService<ExecutionTracker>();
var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();

// Per-job counters: failures, last status, and running count.
var snapshots = await tracker.GetSnapshotAsync();
foreach (var snapshot in snapshots.Values.Where(s => s.FailureCount > 0))
{
    Console.WriteLine($"{snapshot.JobName}: {snapshot.FailureCount} failed, last status {snapshot.LastStatus}");
}

// ExecutionTracker returns counts only. For the individual failed attempts, query the scheduler.
var recentFailures = await scheduler.GetRecentFailedExecutionsAsync(DateTime.UtcNow.AddHours(-24), limit: 20);
foreach (var failure in recentFailures)
{
    Console.WriteLine($"{failure.StartedAt:O} job={failure.JobId} attempt={failure.AttemptNumber} error={failure.ErrorMessage}");
}
```

### What happens when a job throws

For a job run through `JobExecutorService`, each attempt follows these steps:

1. The executor saves a new `JobExecution` for the attempt with status `Running` and
   `AttemptNumber` set to the attempt number, then publishes `JobExecutionStartedEvent`.
2. The handler runs with a token that is cancelled after `ExecutionTimeoutSeconds`, or
   when the caller cancels.
3. If the handler throws, the attempt is marked `Failed` with the exception message and
   stack trace. `JobExecutionFailedEvent` is published with `WillRetry` set to `true`
   only if the exception type matches `RetryableExceptions` (or the list is empty) and
   `AttemptNumber <= MaxRetries`.
4. If `WillRetry` is `true`, the executor waits `CalculateBackoffDelay(attempt)` and
   runs the next attempt. A job therefore runs at most `MaxRetries + 1` times in one
   execution.
5. When the last attempt fails and the retry budget is spent, `JobExecutionExhaustedEvent`
   is published once. A non-retryable exception ends the run as `Failed` without this
   event.

Timeouts and cancellations follow different rules:

- **Timeout**: the attempt is marked `TimedOut`, and both `JobExecutionTimedOutEvent`
  and `JobExecutionFailedEvent` are published. The attempt is retried when
  `RetryOnTimeout` is `true` (the default). Timed-out retries run without the backoff
  delay. `JobExecutionExhaustedEvent` is not published for timeouts.
- **Cancellation** (for example, graceful shutdown): the attempt is marked `Cancelled`
  and retried only when `RetryOnCancellation` is `true`. No exhausted event is published.

Two further notes:

- Retries happen only when the executor has an `IEventPublisher`. Resolving the executor
  from the DI container always provides one. A manually constructed executor without a
  publisher makes one attempt per run.
- `JobSchedulerService.ProcessRetriesAsync`, which the host runs on its polling loop, also picks
  up failed executions marked retryable. It can queue attempts beyond `RetryPolicy.MaxRetries`
  for a job that already used its inline retries, so do not rely on `MaxRetries` alone as the
  hard upper bound in production until this is resolved.

## DashboardController REST API

`DashboardController` exposes monitoring data under the `/api/Dashboard` route.
All endpoints use `GET` and return `200 OK` with the response described below.

| Action | Route | Response |
| --- | --- | --- |
| `GetOverview` | `/api/Dashboard/overview` | `DashboardOverview` |
| `GetQueueStatus` | `/api/Dashboard/queue-status` | `QueueStatusResponse` |
| `GetPriorityDistribution` | `/api/Dashboard/priority-distribution` | `PriorityDistributionResponse` |
| `GetPerformanceTimeline` | `/api/Dashboard/performance-timeline?hours={hours}` | A list of `PerformanceTimelinePoint` objects. `hours` is optional and defaults to `24`. |
| `GetSlowestJobs` | `/api/Dashboard/slowest-jobs` | A list of `SlowestJobResponse` objects for the ten slowest jobs. |
| `GetMostFailingJobs` | `/api/Dashboard/most-failing-jobs` | A list of `FailingJobResponse` objects for the ten most frequently failing jobs. |
| `GetHealthReport` | `/api/Dashboard/health-report` | `HealthReportResponse` |

### Response DTO fields

- `DashboardOverview`: `TotalJobs` (`int`), `ActiveJobs` (`int`),
  `RunningExecutions` (`int`), `FailedJobsLast24Hours` (`int`),
  `AverageSuccessRate` (`double`), `TotalExecutions` (`int`),
  `SuccessfulExecutions` (`int`), `AverageExecutionTimeMs` (`long`), and
  `LastUpdatedAt` (`DateTime`).
- `QueueStatusResponse`: `PendingJobs` (`int`), `RunningJobs` (`int`),
  `FailedJobs` (`int`), `CompletedJobs` (`int`), `SuspendedJobs` (`int`),
  `TotalQueued` (`int`), `QueueUtilization` (`double`), and
  `EstimatedTimeToEmpty` (`TimeSpan?`).
- `PriorityDistributionResponse`: `CriticalJobs` (`int`), `HighJobs` (`int`),
  `NormalJobs` (`int`), `LowJobs` (`int`), and `TotalJobs` (`int`).
- `PerformanceTimelinePoint`: `Timestamp` (`DateTime`), `ExecutionCount` (`int`),
  `SuccessCount` (`int`), `FailureCount` (`int`), and
  `AverageExecutionTimeMs` (`long`).
- `SlowestJobResponse`: `JobId` (`Guid`), `JobName` (`string`),
  `AverageExecutionTimeMs` (`long`), `MaxExecutionTimeMs` (`long`), and
  `ExecutionCount` (`int`).
- `FailingJobResponse`: `JobId` (`Guid`), `JobName` (`string`),
  `FailureRate` (`double`), `FailedCount` (`int`), and `SuccessRate` (`double`).
- `HealthReportResponse`: `Timestamp` (`DateTime`), `DatabaseConnected` (`bool`),
  `MemoryUsageMb` (`long`), `ProcessorUtilization` (`double`), `Warnings`
  (`List<HealthWarning>`), and `IsHealthy` (`bool`).
- `HealthWarning`: `Severity` (`string`) and `Message` (`string`).

## HistoryController REST API

`HistoryController` exposes read-only execution history and aggregate statistics
under the `/api/History` route. All endpoints use `GET`.

| Action | Route | Query parameters | Response |
| --- | --- | --- | --- |
| `GetJobHistory` | `/api/History/jobs/{jobId}` | `status` (optional `ExecutionStatus`), `from` and `to` (optional `DateTime` bounds), `pageNumber` (default `1`), `pageSize` (default `20`) | `200 OK` with `PagedResult<ExecutionResponse>`; `404 Not Found` when the job does not exist |
| `GetJobSummary` | `/api/History/jobs/{jobId}/summary` | `from` and `to` (optional `DateTime` bounds) | `200 OK` with `JobExecutionSummary`; `404 Not Found` when the job does not exist |
| `GetSystemHistory` | `/api/History` | `status` (optional `ExecutionStatus`), `from` and `to` (optional `DateTime` bounds), `pageNumber` (default `1`), `pageSize` (default `20`) | `200 OK` with `PagedResult<ExecutionResponse>` |
| `GetSystemSummary` | `/api/History/summary` | `from` and `to` (optional `DateTime` bounds) | `200 OK` with `JobExecutionSummary` |

`jobId` must be a GUID. Date filters are supplied as date-time query-string
values; ISO 8601 values are recommended. `status` accepts an `ExecutionStatus`
value such as `Running`, `Success`, `Failed`, `Cancelled`, `TimedOut`, or
`Skipped`.

### Response shapes

- `PagedResult<ExecutionResponse>` contains `Items` (`IReadOnlyList<ExecutionResponse>`),
  `TotalCount` (`int`), `PageNumber` (`int`, 1-based), `PageSize` (`int`),
  `TotalPages` (`int`), `HasPreviousPage` (`bool`), and `HasNextPage` (`bool`).
- Each `ExecutionResponse` contains `Id` (`Guid`), `JobId` (`Guid`), `Status`
  (`string`), `StartedAt` (`DateTime`), `CompletedAt` (`DateTime?`),
  `DurationMilliseconds` (`long`), `AttemptNumber` (`int`), `ExecutionTimeMs`
  (`long`), `RetryAttempt` (`int`), `ErrorMessage` (`string?`), `ExecutorName`
  (`string`), `IsRetryable` (`bool`), and `CreatedAt` (`DateTime`).
- `JobExecutionSummary` contains `JobId` (`Guid?`; null for a system summary),
  `JobName` (`string?`), `TotalExecutions` (`int`), `SuccessCount` (`int`),
  `FailureCount` (`int`), `TimedOutCount` (`int`), `CancelledCount` (`int`),
  `SuccessRate` (`double`, percentage from 0 to 100), `AverageDurationMs`
  (`long`), `MinDurationMs` (`long`), `MaxDurationMs` (`long`),
  `LastExecutedAt` (`DateTime?`), and `LastStatus` (`ExecutionStatus?`).

### Curl example

```bash
curl --get "http://localhost:5000/api/History/jobs/12345678-1234-1234-1234-123456789012" \
  --data-urlencode "status=Success" \
  --data-urlencode "from=2025-01-01T00:00:00Z" \
  --data-urlencode "to=2025-01-31T23:59:59Z" \
  --data-urlencode "pageNumber=1" \
  --data-urlencode "pageSize=20"
```

## MetricsController REST API

`MetricsController` exposes scheduler metrics in OpenMetrics (Prometheus) text format
under the `/metrics` route. The endpoint uses `GET` and returns `200 OK` with plain
text metrics or `500 Internal Server Error` on failure.

| Action | Route | Response |
| --- | --- | --- |
| `GetMetrics` | `/metrics` | `200 OK` with OpenMetrics text format; `500 Internal Server Error` on error |

### Response format

Returns metrics in OpenMetrics text format (version 0.0.4) with content type
`text/plain; version=0.0.4; charset=utf-8`. Exposes the following metric families:

- `job_scheduler_jobs_total` — gauge: total jobs by status (labels: `state` with values `all`, `active`, `suspended`, `failed`)
- `job_scheduler_executions_total` — counter: executions by outcome (labels: `outcome` with values `total`, `success`, `failure`)
- `job_scheduler_queue_depth` — gauge: pending jobs per priority level (labels: `priority` with values `critical`, `high`, `normal`, `low`)
- `job_scheduler_running_executions` — gauge: currently running executions
- `job_scheduler_execution_duration_ms` — gauge: average execution duration in milliseconds
- `job_scheduler_scheduler_lag_seconds` — gauge: average lag between scheduled and actual start in seconds
- `job_scheduler_success_rate_percent` — gauge: overall success rate percentage (0-100)
- `job_scheduler_memory_bytes` — gauge: process memory usage in bytes

### Curl example

```bash
curl --get "http://localhost:5000/metrics"
```

## PipelinesController REST API

The `PipelinesController` exposes endpoints for managing job pipelines under the `/api/Pipelines` route.

| Action | Route | Description |
| --- | --- | --- |
| `CreatePipeline` | `POST /api/Pipelines` | Creates a new pipeline from an ordered list of job IDs. |
| `GetPipeline` | `GET /api/Pipelines/{id:guid}` | Returns a specific pipeline by ID with all steps and job details. |
| `ListPipelines` | `GET /api/Pipelines` | Returns all pipelines ordered by creation date (newest first). |
| `DeletePipeline` | `DELETE /api/Pipelines/{id:guid}` | Deletes a pipeline and removes its inter-step dependency edges. |
| `GetPipelineStatus` | `GET /api/Pipelines/{id:guid}/status` | Returns the current execution status of each step in the pipeline. |

### Request Models

#### CreatePipelineRequest
- `Name` (string, required): Human-readable name for the pipeline (max 256 chars).
- `Description` (string, optional): Optional description of the pipeline's purpose.
- `Steps` (List<PipelineStepRequest>, required): Ordered list of job IDs that form the pipeline.

#### PipelineStepRequest
- `JobId` (Guid, required): The job to execute at this step.
- `StopOnFailure` (bool, optional): When true the pipeline stops if this step fails. Defaults to true.

### Response Models

#### PipelineResponse
- `Id` (Guid): The pipeline identifier.
- `Name` (string): Human-readable name for the pipeline.
- `Description` (string): Description of the pipeline's purpose.
- `IsActive` (bool): Whether the pipeline is active.
- `CreatedAt` (DateTime): The date and time the pipeline was created.
- `CreatedBy` (string?): The user who created the pipeline.
- `Steps` (List<PipelineStepResponse>): The steps in the pipeline.

#### PipelineStepResponse
- `StepId` (Guid): The step identifier.
- `JobId` (Guid): The job identifier for this step.
- `JobName` (string?): The name of the job (if available).
- `StepOrder` (int): The order of the step in the pipeline (0-based).
- `StopOnFailure` (bool): Whether the pipeline stops if this step fails.

#### PipelineStatusResponse
- `PipelineId` (Guid): The pipeline identifier.
- `PipelineName` (string): The name of the pipeline.
- `StepStatuses` (List<PipelineStepStatus>): The status of each step in the pipeline.

#### PipelineStepStatus
- `StepOrder` (int): The order of the step in the pipeline.
- `JobId` (Guid): The job identifier for this step.
- `JobName` (string?): The name of the job (if available).
- `Status` (string): The current status of the step (e.g., "Pending", "Running", "Success", "Failed").
- `LastExecutedAt` (DateTime?): The date and time the step was last executed.
- `IsReady` (bool): Whether the step is ready to run (i.e., all previous steps have succeeded).

### Curl Example

Create a pipeline with two steps:

```bash
curl -X POST "http://localhost:5000/api/Pipelines" \
  -H "Content-Type: application/json" \
  -d '{
    "Name": "Data Processing Pipeline",
    "Description": "Processes incoming data and generates a report",
    "Steps": [
      {
        "JobId": "11111111-1111-1111-1111-111111111111",
        "StopOnFailure": true
      },
      {
        "JobId": "22222222-2222-2222-2222-222222222222",
        "StopOnFailure": true
      }
    ]
  }'
```

Note: Replace the JobId values with actual job IDs from your system.

## JobPipelineService

The `JobPipelineService` manages job pipelines — ordered chains of jobs where each step is triggered only after the previous step succeeds. Pipeline step ordering is enforced through `JobDependency` edges in the dependency graph.

## CacheService

The `CacheService` provides in-memory caching for frequently accessed scheduler data, reducing database queries and improving response times for hot data. It uses `IMemoryCache` underneath with proactive cleanup of expired entries.

### Public API

- `GetAsync<T>(string key)` - Retrieves a value from cache if exists and not expired
- `SetAsync<T>(string key, T value, TimeSpan? expiration = null)` - Stores a value in cache with optional expiration (defaults to 1 hour)
- `RemoveAsync(string key)` - Removes a specific key from cache
- `InvalidatePatternAsync(string keyPattern)` - Removes all cache entries matching a pattern
- `GetOrSetAsync<T>(string key, Func<Task<T?>> factory, TimeSpan? expiration = null)` - Gets value from cache or creates it using a factory function
- `ClearAllAsync()` - Removes all cache entries
- `GetStatistics()` - Returns current cache statistics
- `RemoveExpiredEntriesAsync()` - Proactively removes expired entries to prevent memory leaks

### CacheStatistics

The `CacheStatistics` class provides a snapshot of cache state:

- `TotalKeys` - Number of tracked cache keys
- `Timestamp` - Time at which the statistics were captured

### Usage example

```csharp
using System;
using System.Threading.Tasks;
using JobScheduler.Core.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

public class CacheDemo
{
    public static async Task Main()
    {
        // Setup cache service (typically done via dependency injection)
        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var logger = NullLogger<CacheService>.Instance;
        var cacheService = new CacheService(memoryCache, logger);

        // 1️⃣ Set a value in cache with default expiration (1 hour)
        var jobData = new { Id = 1, Name = "Test Job", Status = "Active" };
        await cacheService.SetAsync("job:1", jobData);

        // 2️⃣ Retrieve the value from cache
        var cachedData = await cacheService.GetAsync<dynamic>("job:1");
        Console.WriteLine($"Retrieved job: {cachedData?.Name}");

        // 3️⃣ Use GetOrSet for lazy cache population
        var stats = await cacheService.GetOrSetAsync(
            "system:stats",
            async () =>
            {
                // Expensive operation to compute stats
                await Task.Delay(100); // Simulate work
                return new { TotalJobs = 42, ActiveJobs = 5 };
            },
            TimeSpan.FromMinutes(10)); // Cache for 10 minutes

        Console.WriteLine($"Stats: {stats?.TotalJobs} total jobs");

        // 4️⃣ Check cache statistics
        var statsInfo = cacheService.GetStatistics();
        Console.WriteLine($"Cache contains {statsInfo.TotalKeys} keys as of {statsInfo.Timestamp}");

        // 5️⃣ Invalidate cache entries by pattern
        await cacheService.InvalidatePatternAsync("job:");
        Console.WriteLine("Invalidated all job-related cache entries");

        // 6️⃣ Clean up
        cacheService.Dispose();
    }
}
```

## AuditLogger

The `AuditLogger` service provides comprehensive audit logging capabilities for compliance and security purposes. It tracks all important scheduler operations and API calls, storing them in memory with automatic trimming to maintain performance.

### Key Shapes

#### AuditLogEntry
Represents a single audit log entry with the following properties:
- `EventId`: Unique identifier for the audit log entry
- `EventType`: Type of the audited event (e.g., API_CALL, JOB_CREATED)
- `Timestamp`: When the audited event occurred
- `UserId`: Identifier of the user who performed the action
- `EntityId`: Identifier of the entity associated with the audited event
- `EntityType`: Type of the entity associated with the audited event
- `Details`: Additional details about the audited event
- `Severity`: Severity level of the audited event (Debug, Info, Warning, Error, Critical)

#### ApiCallAudit
Represents API call audit data:
- `Method`: HTTP method of the API call
- `Path`: Path/endpoint of the API call
- `StatusCode`: HTTP status code returned by the API call
- `ExecutionTimeMs`: Execution time of the API call in milliseconds
- `UserId`: Identifier of the user who made the API call
- `Timestamp`: When the API call was made

#### AuditStatistics
Provides aggregated audit log statistics:
- `TotalLogs`: Total number of audit logs
- `LogsByEventType`: Count of audit logs grouped by event type
- `LogsBySeverity`: Count of audit logs grouped by severity level
- `OldestLog`: Timestamp of the oldest audit log entry
- `NewestLog`: Timestamp of the newest audit log entry

#### AuditSeverity
Enum defining severity levels:
- `Debug` = 0
- `Info` = 1
- `Warning` = 2
- `Error` = 3
- `Critical` = 4

### Public Methods

- `LogApiCallAsync(ApiCallAudit audit)`: Logs API call with method, endpoint, and status
- `LogJobCreationAsync(Guid jobId, string jobName, string? createdBy)`: Logs job creation event
- `LogJobModificationAsync(Guid jobId, string jobName, string field, object? oldValue, object? newValue, string? modifiedBy)`: Logs job modification event
- `LogJobDeletionAsync(Guid jobId, string jobName, string? deletedBy)`: Logs job deletion event
- `LogSecurityEventAsync(string eventType, string? userId, string message, int severity = 2)`: Logs security-related event
- `LogExecutionEventAsync(Guid jobId, Guid executionId, string eventType, string status, long executionTimeMs)`: Logs execution event (start, complete, fail)
- `GetAuditLogs(DateTime? from = null, DateTime? to = null, string? userId = null, string? eventType = null)`: Retrieves audit logs with optional filtering
- `ClearOldLogsAsync(int daysOld = 90)`: Clears audit logs older than specified days (retention policy)
- `GetStatistics()`: Gets audit log statistics

### Usage Example

```csharp
using System;
using System.Threading.Tasks;
using JobScheduler.Core.Services;

// Assume dependencies are resolved via DI or manually instantiated
var loggerFactory = LoggerFactory.Create(builder => 
    builder.AddConsole()
           .SetMinimumLevel(LogLevel.Information));
var auditLogger = new AuditLogger(loggerFactory.CreateLogger<AuditLogger>());

// Log an API call
await auditLogger.LogApiCallAsync(new ApiCallAudit
{
    Method = "GET",
    Path = "/api/jobs/123",
    StatusCode = 200,
    ExecutionTimeMs = 45,
    UserId = "user-123",
    Timestamp = DateTime.UtcNow
});

// Log job creation
await auditLogger.LogJobCreationAsync(
    jobId: Guid.NewGuid(),
    jobName: "DailyReportJob",
    createdBy: "system");

// Log a security event
await auditLogger.LogSecurityEventAsync(
    eventType: "UNAUTHORIZED_ACCESS",
    userId: "unknown-user",
    message: "Attempted access to restricted endpoint",
    severity: 2); // Warning level

// Retrieve audit logs from the last 24 hours
var recentLogs = auditLogger.GetAuditLogs(
    from: DateTime.UtcNow.AddHours(-24));

// Get audit statistics
var stats = auditLogger.GetStatistics();
Console.WriteLine($"Total audit logs: {stats.TotalLogs}");
```

### Key Features

- **Pipeline Creation**: Creates pipelines from ordered job steps with automatic dependency registration
- **Step Ordering**: Ensures steps execute in sequence through dependency graph management
- **StopOnFailure Semantics**: Individual steps can be configured to halt pipeline execution on failure
- **Status Tracking**: Provides real-time status of each pipeline step based on job execution history
- **Validation**: Automatically validates pipeline dependency graphs to prevent cycles
- **Extension Methods**: Additional convenience methods via `JobPipelineServiceExtensions`

### Core Responsibilities

1. **Creating Pipelines**: The `CreatePipelineAsync` method validates job existence, creates pipeline entities, registers sequential dependencies, and validates the resulting dependency graph
2. **Retrieving Pipelines**: Methods like `GetPipelineAsync` and `GetAllPipelinesAsync` fetch pipelines with their associated steps and job details
3. **Managing Pipelines**: `DeletePipelineAsync` removes pipelines and cleans up their dependency edges
4. **Status Monitoring**: `GetPipelineStatusAsync` examines latest execution records for each step to determine current pipeline state
5. **Dependency Management**: Works with `IJobDependencyService` to maintain proper step ordering through graph edges

### StopOnFailure Behavior

Each pipeline step can be configured with `StopOnFailure = true` (default) or `false`:
- When `true`: Pipeline execution stops if this step fails, preventing subsequent steps from running
- When `false`: Pipeline continues to next step even if this step fails (though the step itself is marked as failed)

### Pipeline Status Response

The service returns a `PipelineStatusResponse` containing:
- Pipeline identification and name
- List of `PipelineStepStatus` objects showing:
  - Step order and associated job details
  - Current execution status (NotStarted, Pending, Running, Success, Failed, etc.)
  - Last execution timestamp
  - Readiness status (whether previous steps succeeded)

### Extension Methods

`JobPipelineServiceExtensions` provides additional functionality:
- `ExistsAsync`: Check if a pipeline exists by ID
- `GetPipelineByNameAsync`: Find pipeline by name (case-insensitive)
- `GetActivePipelinesAsync`: Retrieve only active pipelines
- `GetPipelineStatusWithStatsAsync`: Get status with execution statistics (success/failure counts, average durations)
- `GetDbContext`: Access underlying DbContext for advanced queries

### Usage Example

```csharp
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;

// Assume dependencies are resolved via DI or manually instantiated
var context = new JobSchedulerContext(/* options */);
var dependencyService = new JobDependencyService(context);
var logger = /* logger instance */;
var pipelineService = new JobPipelineService(context, dependencyService, logger);

// Define pipeline steps (must have at least 2 steps)
var steps = new List<CreatePipelineRequest.PipelineStepRequest>
{
    new() { JobId = Guid.Parse("11111111-1111-1111-1111-111111111111"), StopOnFailure = true },
    new() { JobId = Guid.Parse("22222222-2222-2222-2222-222222222222"), StopOnFailure = true },
    new() { JobId = Guid.Parse("33333333-3333-3333-3333-333333333333"), StopOnFailure = false }
};

var request = new CreatePipelineRequest
{
    Name = "Data Processing Pipeline",
    Description = "Ingest, process, and archive daily data",
    Steps = steps
};

// Create the pipeline
var pipeline = await pipelineService.CreatePipelineAsync(request, createdBy: "system");

// Check pipeline status
var status = await pipelineService.GetPipelineStatusAsync(pipeline.Id);
if (status != null)
{
    Console.WriteLine($"Pipeline '{status.PipelineName}' status:");
    foreach (var stepStatus in status.StepStatuses)
    {
        Console.WriteLine($"  Step {stepStatus.StepOrder}: {stepStatus.JobName} - {stepStatus.Status} " +
                         $"(Ready: {stepStatus.IsReady})");
    }
}

// Get extended status with statistics
var stats = await pipelineService.GetPipelineStatusWithStatsAsync(pipeline.Id);
if (stats != null)
{
    Console.WriteLine($"Pipeline execution statistics:");
    foreach (var stepStat in stats.ExecutionStats)
    {
        Console.WriteLine($"  Step {stepStat.StepOrder}: {stepStat.SuccessCount} successes, " +
                         $"{stepStat.FailureCount} failures, avg duration: {stepStat.AverageDuration}");
    }
}
```

## ExecutionsController REST API

The `ExecutionsController` provides access to job execution history, logs, and detailed execution metrics under the `/api/Executions` route.

| Action | Route | Description |
| --- | --- | --- |
| `GetJobExecutions` | `GET /api/Executions/job/{jobId}` | Retrieves paginated execution history for a specific job. |
| `GetExecution` | `GET /api/Executions/{id}` | Retrieves a single execution by ID with complete details. |
| `GetJobStatistics` | `GET /api/Executions/job/{jobId}/stats` | Gets execution statistics for a specific job including success rates and performance metrics. |
| `GetRecentFailures` | `GET /api/Executions/recent-failures` | Retrieves recent failed executions across all jobs for quick failure tracking. |
| `GetJobPerformance` | `GET /api/Executions/job/{jobId}/performance` | Retrieves execution performance analysis including slowest and fastest runs. |
| `CleanupOldExecutions` | `DELETE /api/Executions/cleanup` | Clears old execution records based on retention policy. |

### Request Parameters

#### GetJobExecutions
- `jobId` (Guid, required): The unique identifier of the job.
- `pageNumber` (int, optional, default=1): The page number for pagination.
- `pageSize` (int, optional, default=20): The number of items per page.

#### GetExecution
- `id` (Guid, required): The unique identifier of the execution.

#### GetJobStatistics
- `jobId` (Guid, required): The unique identifier of the job.

#### GetRecentFailures
- `days` (int, optional, default=7): Number of days to look back for failures.
- `limit` (int, optional, default=50): Maximum number of failures to return.

#### GetJobPerformance
- `jobId` (Guid, required): The unique identifier of the job.

#### CleanupOldExecutions
- `olderThanDays` (int, optional, default=90): Delete executions older than this many days.

### Response Types

#### GetJobExecutions
- Returns `200 OK` with `PaginatedResponse<ExecutionResponse>` containing:
  - `Data` (List<ExecutionResponse>): List of execution responses
  - `TotalCount` (int): Total number of executions
  - `PageNumber` (int): Current page number
  - `PageSize` (int): Page size
- Returns `404 Not Found` if job not found
- Returns `500 Internal Server Error` on failure

#### GetExecution
- Returns `200 OK` with `ExecutionDetailsResponse` containing:
  - `Id` (Guid): Execution ID
  - `JobId` (Guid): Job ID
  - `JobName` (string): Name of the job
  - `Status` (string): Execution status
  - `StartedAt` (DateTime?): Start timestamp
  - `CompletedAt` (DateTime?): Completion timestamp
  - `ExecutionTimeMs` (long): Execution time in milliseconds
  - `ErrorMessage` (string?): Error message if failed
  - `RetryAttempt` (int): Current retry attempt
  - `MaxRetries` (int): Maximum retry attempts allowed
  - `Output` (string?): Execution output/logs
- Returns `404 Not Found` if execution not found
- Returns `500 Internal Server Error` on failure

#### GetJobStatistics
- Returns `200 OK` with `ExecutionStatsResponse` containing:
  - `JobId` (Guid): Job ID
  - `TotalExecutions` (int): Total number of executions
  - `SuccessfulExecutions` (int): Number of successful executions
  - `FailedExecutions` (int): Number of failed executions
  - `SuccessRate` (double): Success rate percentage
  - `AverageExecutionTimeMs` (long): Average execution time
  - `MinExecutionTimeMs` (long): Minimum execution time
  - `MaxExecutionTimeMs` (long): Maximum execution time
  - `LastExecutionAt` (DateTime?): Timestamp of last execution
- Returns `404 Not Found` if job not found
- Returns `500 Internal Server Error` on failure

#### GetRecentFailures
- Returns `200 OK` with `List<ExecutionResponse>` containing:
  - `Id` (Guid): Execution ID
  - `JobId` (Guid): Job ID
  - `Status` (string): Execution status
  - `StartedAt` (DateTime?): Start timestamp
  - `CompletedAt` (DateTime?): Completion timestamp
  - `ExecutionTimeMs` (long): Execution time in milliseconds
  - `ErrorMessage` (string?): Error message if failed
  - `RetryAttempt` (int): Retry attempt count
- Returns `500 Internal Server Error` on failure

#### GetJobPerformance
- Returns `200 OK` with `PerformanceAnalysisResponse` containing:
  - `JobId` (Guid): Job ID
  - `AverageExecutionTimeMs` (long): Average execution time
  - `MedianExecutionTimeMs` (long): Median execution time
  - `P95ExecutionTimeMs` (long): 95th percentile execution time
  - `P99ExecutionTimeMs` (long): 99th percentile execution time
  - `SlowestExecutionTimeMs` (long): Slowest execution time
  - `FastestExecutionTimeMs` (long): Fastest execution time
  - `SlowestExecutionAt` (DateTime?): Timestamp of slowest execution
  - `FastestExecutionAt` (DateTime?): Timestamp of fastest execution
- Returns `404 Not Found` if job not found
- Returns `500 Internal Server Error` on failure

#### CleanupOldExecutions
- Returns `200 OK` with `CleanupResponse` containing:
  - `DeletedCount` (int): Number of records deleted
  - `CutoffDate` (DateTime): Date used as cutoff for deletion
  - `Message` (string): Status message
- Returns `500 Internal Server Error` on failure

### Curl Examples

Get paginated executions for a job:

```bash
curl --get "http://localhost:5000/api/Executions/job/12345678-1234-1234-1234-123456789012" \
  --data-urlencode "pageNumber=1" \
  --data-urlencode "pageSize=20"
```

Get a specific execution by ID:

```bash
curl --get "http://localhost:5000/api/Executions/11111111-1111-1111-1111-111111111111"
```

Get job statistics:

```bash
curl --get "http://localhost:5000/api/Executions/job/12345678-1234-1234-1234-123456789012/stats"
```

Get recent failures (last 7 days, limit 50):

```bash
curl --get "http://localhost:5000/api/Executions/recent-failures"
```

Get recent failures with custom parameters:

```bash
curl --get "http://localhost:5000/api/Executions/recent-failures" \
  --data-urlencode "days=30" \
  --data-urlencode "limit=100"
```

Get job performance analysis:

```bash
curl --get "http://localhost:5000/api/Executions/job/12345678-1234-1234-1234-123456789012/performance"
```

Cleanup old executions (older than 90 days):

```bash
curl -X DELETE "http://localhost:5000/api/Executions/cleanup"
```

Cleanup with custom retention period:

```bash
curl -X DELETE "http://localhost:5000/api/Executions/cleanup" \
  --data-urlencode "olderThanDays=30"
```

## JobsController REST API

The `JobsController` manages scheduled jobs under the `/api/Jobs` route.

## Load Balancing

The scheduler does not include its own HTTP load balancer. To spread REST API traffic across several instances, run the service behind an external load balancer (nginx, HAProxy, a cloud LB, or a Kubernetes Service). Scheduled job execution is coordinated separately, so adding instances does not cause duplicate runs.

### Health checks for the load balancer

Point the load balancer's health probe at the liveness endpoint:

- `GET /api/health/live` - returns 200 while the process is running. Use it for "is this instance alive" checks.
- `GET /api/health/ready` - returns 200 only when the database is reachable, otherwise 503. Use it to pull instances out of rotation while they cannot reach the database.

Example (Kubernetes):

```yaml
readinessProbe:
  httpGet:
    path: /api/health/ready
    port: 5000
  periodSeconds: 5
  failureThreshold: 3
livenessProbe:
  httpGet:
    path: /api/health/live
    port: 5000
  periodSeconds: 10
```

### Requirements for multiple instances

- All instances must share the same scheduler database (`JobSchedulerContext`, SQLite file or a shared server database).
- Each instance needs a unique, stable instance ID. Leader election defaults to the machine name, so set it explicitly when instances share a host or run in containers that get new hostnames.
- Only the leader fires scheduled jobs (see [Leader election](#leader-election)). Individual jobs are additionally guarded by the database-backed locks described in [Distributed locking](#distributed-locking).
- Keep SQLite-based deployments on a single host. SQLite file locking does not work across machines, so use a server database for multi-host setups.

### Sticky sessions

The REST API is stateless, so round-robin distribution is fine. Sticky sessions are not required.

## Leader election

The job scheduler supports distributed leader election to ensure only one scheduler node fires jobs at each scheduled interval in a multi-instance deployment.

### How it works

The leader election is backed by a database table `SchedulerLeaderLock` (represented by the `SchedulerLeaderLock` entity). 
This table contains a single row (identified by `LockName = 'scheduler-leader'`) that stores:
- `LeaderInstanceId`: the instance ID of the current leader.
- `LeaseExpiresAt`: the UTC time when the current lease expires.
- `AcquiredAt`: the UTC time when the lock was acquired by the current leader.

### Lease and renewal

The `DatabaseLeaderElectionService` implements the `ILeaderElectionService` interface and provides the following behavior:

- When `TryAcquireLeadershipAsync` is called:
  1. If no lock row exists, it creates one with the current instance as the leader and sets the lease to expire in `_leaseDuration` seconds (default 30).
  2. If the lock row exists and the current instance is already the leader, it renews the lease by updating `LeaseExpiresAt`.
  3. If the lock row exists and is held by another instance but the lease has not expired, it returns false (not the leader).
  4. If the lock row exists and the lease has expired, the current instance takes over by updating the row with its instance ID and a new lease expiration.

- The service can be called periodically (e.g., every 15 seconds) to renew the lease. If the service fails to renew the lease within the lease duration, another instance may take over.

- The `ReleaseLeadershipAsync` method expires the lease immediately (by setting `LeaseExpiresAt` to a time in the past) so that another node can take over.

### Configuration

The `DatabaseLeaderElectionService` is configured via its constructor:

- `context`: The `JobSchedulerContext` (EF Core) used to access the lock table.
- `instanceId` (optional): A unique identifier for this scheduler node. Defaults to the machine name.
- `leaseDurationSeconds` (optional): The lease duration in seconds. Defaults to 30.
- `logger` (optional): An `ILogger<DatabaseLeaderElectionService>` for logging.

### Usage example

Here's an example of how to use the leader election service in a background service:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using JobScheduler.Core.Data;
using JobScheduler.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public class LeaderElectionBackgroundService : BackgroundService
{
    private readonly ILeaderElectionService _leaderElectionService;
    private readonly ILogger<LeaderElectionBackgroundService> _logger;
    private readonly TimeSpan _checkInterval = TimeSpan.FromSeconds(15);

    public LeaderElectionBackgroundService(
        JobSchedulerContext context,
        ILogger<LeaderElectionBackgroundService> logger,
        string? instanceId = null,
        int leaseDurationSeconds = 30)
    {
        _leaderElectionService = new DatabaseLeaderElectionService(
            context,
            instanceId,
            leaseDurationSeconds,
            logger: logger); // Note: we are passing the same logger for the election service, but you can use a different one.

        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Leader election background service started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var isLeader = await _leaderElectionService.TryAcquireLeadershipAsync(stoppingToken);
                if (isLeader)
                {
                    _logger.LogInformation("This instance is the leader. Performing leader tasks...");
                    // Perform leader-only tasks here (e.g., schedule jobs, run pending tasks).
                }
                else
                {
                    _logger.LogDebug("This instance is not the leader.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in leader election loop.");
            }

            await Task.Delay(_checkInterval, stoppingToken);
        }

        // Ensure we release leadership on shutdown.
        await _leaderElectionService.ReleaseLeadershipAsync(stoppingToken);
        _logger.LogInformation("Leader election background service stopping.");
    }
}
```

Then, register the service in your host:

```csharp
var host = Host.CreateDefaultBuilder(args)
    .ConfigureServices((hostContext, services) =>
    {
        // Add the JobSchedulerContext (replace with your actual connection string)
        services.AddDbContext<JobSchedulerContext>(options =>
            options.UseSqlServer(hostContext.Configuration.GetConnectionString("JobSchedulerDb")));

        // Add the leader election background service
        services.AddHostedService<LeaderElectionBackgroundService>();
    })
    .Build();

await host.RunAsync();
```

Note: The leader election service is designed to be lightweight and can be used in any background service that requires leader election.

## Extension methods

### StringExtensions
| Method | Purpose |
|--------|---------|
| ToSha256 | Computes SHA256 hash of the string for secure hashing |
| Truncate | Truncates string to specified length with optional ellipsis |
| ToSlug | Converts string to slug format (lowercase with hyphens) |
| JsonEscape | Safely encodes string for JSON to prevent injection |
| IsValidGuid | Determines if string is a valid GUID |
| IsValidEmail | Determines if string is a valid email address |
| Repeat | Repeats a string N times |
| Mask | Masks sensitive parts of string (e.g., API keys, passwords) |
| ToList | Converts delimited string to list |
| IsAlphanumericWithUnderscore | Checks if string contains only alphanumeric characters and underscores |

### DateTimeExtensions
| Method | Purpose |
|--------|---------|
| IsInThePast | Checks if a DateTime is in the past |
| IsInTheFuture | Checks if a DateTime is in the future |
| TimeUntil | Gets the time remaining until a DateTime |
| TimeSince | Gets the time elapsed since a DateTime |
| IsSameDay | Checks if two DateTime values are on the same day (UTC) |
| RoundToNearestMinute | Rounds a DateTime to the nearest minute |
| RoundToNearestHour | Rounds a DateTime to the nearest hour |
| StartOfDay | Gets the start of the day (midnight) |
| EndOfDay | Gets the end of the day (23:59:59) |
| StartOfWeek | Gets the start of the week (Monday) |
| StartOfMonth | Gets the start of the month |
| EndOfMonth | Gets the end of the month |

### CollectionExtensions
| Method | Purpose |
|--------|---------|
| Batch | Batches enumerable into chunks of specified size |
| SafeGetAt | Safely gets item at index or returns default if index is out of bounds |
| IsEmpty | Checks if collection is empty without throwing |
| HasItems | Checks if collection is not empty |
| ForEachWhere | Applies action to each item if condition is met |
| Random | Gets specified number of random items from collection |
| Chunk | Groups items into fixed-size groups maintaining order |
| DistinctBy | Groups items into chunks, preserving first occurrence of each key |
| SafeCast | Safely casts collection without throwing on type mismatch |
| TakeWhile | Returns items from start until predicate becomes false |
| ToPage | Converts list to page based on page number and size |

### HttpContextExtensions
| Method | Purpose |
|--------|---------|
| GetUserId | Gets the authenticated user ID from claims |
| GetClaimValue | Gets a specific claim value |
| HasClaim | Checks if user has a specific claim value |
| GetClientIpAddress | Gets the client IP address (handles proxy headers) |
| SetCacheControl | Sets a response header for caching control |
| SetNoCache | Sets a response header to prevent caching |
| SetSecurityHeaders | Sets security headers to prevent common web attacks |
| GetCorrelationId | Gets the request correlation ID (for tracing) |
| GetQueryParameter | Gets a query parameter with type conversion |
| AcceptsJson | Checks if the request accepts JSON response |
| IsHttps | Checks if the request is HTTPS |
| GetRequestScheme | Gets the request scheme (http or https) |
| GetFullRequestUrl | Gets the full request URL |

## Enums and policies

### JobStatus

Represents the status of a scheduled job in the system.

| Member | Value | Description |
|--------|-------|-------------|
| Pending | 0 | Job has been created but not yet scheduled |
| Scheduled | 1 | Job is currently scheduled and waiting for execution |
| Running | 2 | Job is currently executing |
| Completed | 3 | Job execution completed successfully |
| Failed | 4 | Job failed and is awaiting retry |
| Suspended | 5 | Job was suspended by user or system |
| Cancelled | 6 | Job has been cancelled |
| FailedPermanently | 7 | Job failed permanently after all retries exhausted |

**Extension methods:**
- `IsFinal()`: Returns `true` if the status is `Completed`, `Cancelled`, or `FailedPermanently`; otherwise `false`.

### ExecutionStatus

Represents the result status of a single job execution attempt.

| Member | Value | Description |
|--------|-------|-------------|
| Running | 0 | Execution is currently in progress |
| Success | 1 | Execution completed successfully |
| Failed | 2 | Execution failed with an error |
| Cancelled | 3 | Execution was cancelled before completion |
| TimedOut | 4 | Execution timed out |
| Skipped | 5 | Execution was skipped due to concurrency control |

**Extension methods:**
- `IsTerminal()`: Returns `true` if the status is `Success`, `Failed`, `Cancelled`, `TimedOut`, or `Skipped`; otherwise `false`.

### JobPriority

Defines priority levels for job execution in the scheduler queue. Higher values indicate higher priority and execute first.

| Member | Value | Description |
|--------|-------|-------------|
| Low | 0 | Lowest priority - executes last |
| Normal | 1 | Normal priority - default for most jobs |
| High | 2 | High priority - executes before normal priority jobs |
| Critical | 3 | Critical priority - executes before all other jobs |

### MisfirePolicy

Defines the policy for handling misfired jobs (jobs that were scheduled to run but the scheduler was not running at the scheduled time).

| Member | Value | Description |
|--------|-------|-------------|
| FireOnceNow | 0 | Fire the job once immediately when the scheduler restarts after a misfire. This can cause a "thundering herd" problem if many jobs have missed their execution windows. |
| SkipToNext | 1 | Skip the missed execution and schedule the next execution based on the cron expression. This is the safest default for recurring jobs. |
| FireAll | 2 | Fire all missed executions immediately when the scheduler restarts. This can cause performance issues if many executions were missed. |

## Examples

The repository includes various example files demonstrating different aspects of the job scheduler:

- **01-BasicConsoleApp.cs** - Basic Console Application example showing integration into a simple console app
- **02-AspNetCoreIntegration.cs** - ASP.NET Core Integration example with background service for job execution
- **03-RetryAndErrorHandling.cs** - Demonstrates retry strategies and error handling patterns including exponential backoff
- **04-MetricsAndMonitoring.cs** - Shows how to collect, analyze, and report on job execution metrics
- **05-ConcurrencyAndPriority.cs** - Demonstrates concurrency control and job priority execution
- **06-RealWorldScenario.cs** - Real-world business scenario: e-commerce system with daily reporting, inventory sync, and customer notifications
- **07-DataExportAndReporting.cs** - Demonstrates exporting job execution data and generating reports
- **08-MultiDatabaseSupport.cs** - Shows how to work with multiple database connections
- **AdvancedUsage.cs** - Demonstrates custom configuration, priority settings, retry policies, and error handling
- **BasicUsage.cs** - Absolute minimum setup required to use the dotnet-job-scheduler library
- **DailySalesReportJobHandlerJsonExtensions.cs** - JSON serialization extensions for DailySalesReportJobHandler
- **DataExportJobHandlerJsonExtensions.cs** - JSON serialization extensions for DataExportJobHandler
- **IntegrationExample.cs** - Shows integration into ASP.NET Core using HostedService
- **HelloWorldJobHandlerExtensions.cs** - Extension methods for creating and managing hello world jobs
- **EmailSendingJobHandlerExtensions.cs** - Extension methods for creating and managing email sending jobs
- **HelloWorldJobHandlerJsonExtensions.cs** - JSON serialization extensions for HelloWorldJobHandler
- **v2-basic-usage/Program.cs** - Demonstrates basic usage of dotnet-job-scheduler v2.0 features

## Configuration

The job scheduler uses a strongly-typed configuration system based on the `JobSchedulerSettings` class and its nested configuration objects. This approach provides type safety, IntelliSense support, and centralized configuration management.

### JobSchedulerSettings

The main configuration class that encapsulates all scheduler settings:

```csharp
public sealed class JobSchedulerSettings
{
    // Core settings
    public string? ConnectionString { get; set; }
    public int MaxConcurrentJobs { get; set; } = 10;
    public int DefaultTimeoutSeconds { get; set; } = 300;
    public int DefaultMaxRetries { get; set; } = 3;
    public int DefaultRetryBackoffSeconds { get; set; } = 5;
    public int QueuePollIntervalMs { get; set; } = 5000;
    public bool EnableCleanup { get; set; } = true;
    public int CleanupIntervalMs { get; set; } = 300000;
    public int MaxJobNameLength { get; set; } = 255;
    public int MaxCronExpressionLength { get; set; } = 255;
}
```

#### Nested Configuration Classes

##### NotificationSettings
Configures notification services (webhooks, Slack, email):

```csharp
public sealed class NotificationSettings
{
    public bool EnableWebhooks { get; set; } = false;
    public bool EnableSlack { get; set; } = false;
    public bool EnableEmail { get; set; } = false;
    public string? SlackWebhookUrl { get; set; }
    public string? SmtpServer { get; set; }
    public int SmtpPort { get; set; } = 587;
    public string? SmtpUsername { get; set; }
    public string? SmtpPassword { get; set; }
    public string? SmtpFromEmail { get; set; }
    public List<string> AlertEmails { get; set; } = new();
}
```

##### CachingSettings
Configures caching behavior:

```csharp
public sealed class CachingSettings
{
    public bool EnableCache { get; set; } = true;
    public int DefaultCacheDurationMinutes { get; set; } = 60;
    public int MaxCacheEntries { get; set; } = 10000;
    public bool EnableDistributedCache { get; set; } = false;
    public string? RedisConnectionString { get; set; }
}
```

##### SecuritySettings
Configures security and authentication:

```csharp
public sealed class SecuritySettings
{
    public bool EnableApiKeyAuth { get; set; } = false;
    public List<ApiKeyConfig> ApiKeys { get; set; } = new();
    public bool RequireHttps { get; set; } = true;
    public bool EnableCors { get; set; } = false;
    public List<string> CorsOrigins { get; set; } = new();
}
```

##### ApiKeyConfig
Individual API key configuration:

```csharp
public sealed class ApiKeyConfig
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Active { get; set; } = true;
    public DateTime? ExpiresAt { get; set; }
}
```

##### LoggingSettings
Configures logging and monitoring:

```csharp
public sealed class LoggingSettings
{
    public string LogLevel { get; set; } = "Information";
    public bool EnableDetailedLogging { get; set; } = false;
    public bool EnableAuditLogging { get; set; } = true;
    public int AuditLogRetentionDays { get; set; } = 90;
    public string? LogFilePath { get; set; }
    public bool EnableStructuredLogging { get; set; } = false;
}
```

##### PerformanceSettings
Configures performance monitoring:

```csharp
public sealed class PerformanceSettings
{
    public bool EnablePerformanceMonitoring { get; set; } = true;
    public int MetricsRetentionMinutes { get; set; } = 1440; // 24 hours
    public bool EnableSlowQueryLogging { get; set; } = true;
    public int SlowQueryThresholdMs { get; set; } = 1000;
    public bool EnablePercentileTracking { get; set; } = true;
}
```

##### PersistenceSettings
Configures database and persistence:

```csharp
public sealed class PersistenceSettings
{
    public string? DatabaseProvider { get; set; } = "SqlServer";
    public int CommandTimeoutSeconds { get; set; } = 30;
    public bool EnableAutoMigration { get; set; } = true;
    public int MaxConnectionPoolSize { get; set; } = 100;
    public bool EnableQueryLogging { get; set; } = false;
}
```

##### DistributedSettings
Configures distributed scheduler features:

```csharp
public sealed class DistributedSettings
{
    public bool EnableDistributed { get; set; } = false;
    public string? ServiceName { get; set; }
    public string? ServiceInstanceId { get; set; }
    public bool EnableServiceDiscovery { get; set; } = false;
    public string? ServiceRegistryUrl { get; set; }
    public int HeartbeatIntervalSeconds { get; set; } = 30;
    public bool EnableLeaderElection { get; set; } = false;
    public int LeaderElectionLeaseDurationSeconds { get; set; } = 30;
}
```

##### FeatureFlags
Feature flags for A/B testing and gradual rollouts:

```csharp
public sealed class FeatureFlags
{
    public bool EnableAdvancedScheduling { get; set; } = false;
    public bool EnableJobChaining { get; set; } = false;
    public bool EnableWorkflows { get; set; } = false;
    public bool EnableDistributedLocking { get; set; } = false;
}
```

### DotnetJobSchedulerOptions

Used for binding configuration via the Options pattern in ASP.NET Core:

```csharp
public class DotnetJobSchedulerOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public int MaxConcurrentJobs { get; set; }
    public int DefaultTimeoutSeconds { get; set; }
    public int DefaultMaxRetries { get; set; }
    public int DefaultRetryBackoffSeconds { get; set; }
    public int QueuePollIntervalMs { get; set; }
    public bool EnableCleanup { get; set; }
    public int CleanupIntervalMs { get; set; }
}
```

### appsettings.json Example

Here's an example `appsettings.json` configuration:

```json
{
  "JobSchedulerSettings": {
    "ConnectionString": "Server=localhost;Database=JobScheduler;Trusted_Connection=True;",
    "MaxConcurrentJobs": 10,
    "DefaultTimeoutSeconds": 300,
    "DefaultMaxRetries": 3,
    "DefaultRetryBackoffSeconds": 5,
    "QueuePollIntervalMs": 5000,
    "EnableCleanup": true,
    "CleanupIntervalMs": 300000,
    "MaxJobNameLength": 255,
    "MaxCronExpressionLength": 255,
    "NotificationSettings": {
      "EnableWebhooks": false,
      "EnableSlack": false,
      "EnableEmail": false,
      "SlackWebhookUrl": "",
      "SmtpServer": "smtp.example.com",
      "SmtpPort": 587,
      "SmtpUsername": "scheduler@example.com",
      "SmtpPassword": "your-password",
      "SmtpFromEmail": "scheduler@example.com",
      "AlertEmails": [
        "admin@example.com",
        "ops@example.com"
      ]
    },
    "CachingSettings": {
      "EnableCache": true,
      "DefaultCacheDurationMinutes": 60,
      "MaxCacheEntries": 10000,
      "EnableDistributedCache": false,
      "RedisConnectionString": "localhost:6379"
    },
    "SecuritySettings": {
      "EnableApiKeyAuth": false,
      "ApiKeys": [
        {
          "Key": "your-api-key-here",
          "Name": "production-key",
          "Active": true,
          "ExpiresAt": "2027-01-01T00:00:00Z"
        }
      ],
      "RequireHttps": true,
      "EnableCors": false,
      "CorsOrigins": [
        "https://example.com",
        "https://admin.example.com"
      ]
    },
    "LoggingSettings": {
      "LogLevel": "Information",
      "EnableDetailedLogging": false,
      "EnableAuditLogging": true,
      "AuditLogRetentionDays": 90,
      "LogFilePath": "logs/scheduler.log",
      "EnableStructuredLogging": false
    },
    "PerformanceSettings": {
      "EnablePerformanceMonitoring": true,
      "MetricsRetentionMinutes": 1440,
      "EnableSlowQueryLogging": true,
      "SlowQueryThresholdMs": 1000,
      "EnablePercentileTracking": true
    },
    "PersistenceSettings": {
      "DatabaseProvider": "SqlServer",
      "CommandTimeoutSeconds": 30,
      "EnableAutoMigration": true,
      "MaxConnectionPoolSize": 100,
      "EnableQueryLogging": false
    },
    "DistributedSettings": {
      "EnableDistributed": false,
      "ServiceName": "job-scheduler",
      "ServiceInstanceId": "instance-1",
      "EnableServiceDiscovery": false,
      "ServiceRegistryUrl": "http://consul:8500",
      "HeartbeatIntervalSeconds": 30,
      "EnableLeaderElection": false,
      "LeaderElectionLeaseDurationSeconds": 30
    },
    "FeatureFlags": {
      "EnableAdvancedScheduling": false,
      "EnableJobChaining": false,
      "EnableWorkflows": false,
      "EnableDistributedLocking": false
    }
  }
}
```

### Key Settings Reference

| Setting | Type | Default | Description |
|---------|------|---------|-------------|
| ConnectionString | string | null | Database connection string |
| MaxConcurrentJobs | int | 10 | Maximum number of jobs that may run concurrently |
| DefaultTimeoutSeconds | int | 300 | Default job timeout in seconds |
| DefaultMaxRetries | int | 3 | Default maximum number of retry attempts |
| DefaultRetryBackoffSeconds | int | 5 | Default retry backoff in seconds |
| QueuePollIntervalMs | int | 5000 | Queue polling interval in milliseconds |
| EnableCleanup | bool | true | Whether automatic cleanup is enabled |
| CleanupIntervalMs | int | 300000 | Cleanup interval in milliseconds (5 minutes) |
| MaxJobNameLength | int | 255 | Maximum job name length |
| MaxCronExpressionLength | int | 255 | Maximum cron expression length |
| NotificationSettings.EnableWebhooks | bool | false | Enable webhook notifications |
| NotificationSettings.EnableSlack | bool | false | Enable Slack notifications |
| NotificationSettings.EnableEmail | bool | false | Enable email notifications |
| NotificationSettings.SmtpPort | int | 587 | SMTP server port |
| CachingSettings.EnableCache | bool | true | Whether caching is enabled |
| CachingSettings.DefaultCacheDurationMinutes | int | 60 | Default cache duration in minutes |
| CachingSettings.MaxCacheEntries | int | 10000 | Maximum number of cache entries |
| SecuritySettings.EnableApiKeyAuth | bool | false | Whether API key authentication is enabled |
| SecuritySettings.RequireHttps | bool | true | Whether HTTPS is required |
| LoggingSettings.LogLevel | string | "Information" | Minimum logging level |
| LoggingSettings.EnableAuditLogging | bool | true | Whether audit logging is enabled |
| LoggingSettings.AuditLogRetentionDays | int | 90 | Audit log retention period in days |
| PerformanceSettings.EnablePerformanceMonitoring | bool | true | Whether performance monitoring is enabled |
| PerformanceSettings.MetricsRetentionMinutes | int | 1440 | Metrics retention period in minutes (24 hours) |
| PerformanceSettings.EnableSlowQueryLogging | bool | true | Whether slow query logging is enabled |
| PerformanceSettings.SlowQueryThresholdMs | int | 1000 | Slow query threshold in milliseconds |
| PersistenceSettings.DatabaseProvider | string | "SqlServer" | Database provider (SqlServer, PostgreSQL, SQLite, etc.) |
| PersistenceSettings.CommandTimeoutSeconds | int | 30 | Database command timeout in seconds |
| PersistenceSettings.EnableAutoMigration | bool | true | Whether automatic database migration is enabled |
| PersistenceSettings.MaxConnectionPoolSize | int | 100 | Maximum database connection pool size |
| DistributedSettings.EnableDistributed | bool | false | Whether distributed scheduling is enabled |
| DistributedSettings.HeartbeatIntervalSeconds | int | 30 | Heartbeat interval in seconds |
| DistributedSettings.EnableLeaderElection | bool | false | Whether leader election is enabled |
| DistributedSettings.LeaderElectionLeaseDurationSeconds | int | 30 | Leader election lease duration in seconds |
| FeatureFlags.EnableAdvancedScheduling | bool | false | Whether advanced scheduling is enabled |
| FeatureFlags.EnableJobChaining | bool | false | Whether job chaining is enabled |
| FeatureFlags.EnableWorkflows | bool | false | Whether workflows are enabled |
| FeatureFlags.EnableDistributedLocking | bool | false | Whether distributed locking is enabled |

### DotnetJobSchedulerOptions Reference

| Property | Type | Description |
|----------|------|-------------|
| ConnectionString | string | The connection string to use for database operations |
| MaxConcurrentJobs | int | The maximum number of concurrent jobs to run |
| DefaultTimeoutSeconds | int | The default timeout in seconds for job execution |
| DefaultMaxRetries | int | The default maximum number of retries for a job |
| DefaultRetryBackoffSeconds | int | The default retry backoff interval in seconds |
| QueuePollIntervalMs | int | The interval in milliseconds to poll the queue for new jobs |
| EnableCleanup | bool | Whether to enable cleanup of completed jobs |
| CleanupIntervalMs | int | The interval in milliseconds to run the cleanup job |

## Utilities

## Cron expressions

The job scheduler uses the NCronTab library for parsing and evaluating cron expressions. The `CronExpressionService` provides validation, parsing, and next-execution-time calculation for cron expressions.

### Supported format

Cron expressions can have either 5 fields (standard) or 6 fields (with seconds):

```
# 5-field (minute hour day month day-of-week)
* * * * *

# 6-field (second minute hour day month day-of-week)
* * * * * *
```

### Field ranges

| Field | Allowed values |
|-------|----------------|
| Second (optional) | 0-59 |
| Minute | 0-59 |
| Hour | 0-23 |
| Day of month | 1-31 |
| Month | 1-12 or JAN-DEC |
| Day of week | 0-7 or SUN-SAT (where both 0 and 7 represent Sunday) |

### Special characters

| Character | Description | Example |
|-----------|-------------|---------|
| `*` | All values | `*` in minute field means every minute |
| `/` | Step values | `*/15` in minute field means every 15 minutes |
| `-` | Range | `1-5` in day-of-week field means Monday through Friday |
| `,` | List | `1,3,5` in hour field means 1 AM, 3 AM, and 5 AM |
| `L` | **Not supported** | Last day of month/week |
| `W` | **Not supported** | Nearest weekday to given day |
| `#` | **Not supported** | Nth day of week in month |

### Named months and days

Months and days can be specified using names (case-insensitive):

- Months: JAN, FEB, MAR, APR, MAY, JUN, JUL, AUG, SEP, OCT, NOV, DEC
- Days: SUN, MON, TUE, WED, THU, FRI, SAT

### Timezone handling

The scheduler supports timezone-aware cron expression evaluation through the `GetNextExecutionTimeInZone` method. When a timezone is specified:

- The cron expression is evaluated as if the clock were in that timezone
- Daylight Saving Time transitions are handled correctly
- The returned DateTime is always in UTC
- If a time falls in a DST gap (non-existent time), the scheduler advances by one minute to find a valid time

Examples:
- `"0 9 * * *"` with timezone `"America/New_York"` fires at 09:00 EST/EDT daily
- The result is converted to UTC for internal processing

### Real-world examples

| Cron expression | Description |
|-----------------|-------------|
| `0 0 * * *` | Daily at midnight |
| `0 9 * * 1-5` | Every weekday at 09:00 |
| `0 0 1 * *` | First day of month at midnight |
| `*/30 * * * * *` | Every 30 seconds (6-field expression) |
| `0 */2 * * *` | Every two hours |
| `0 0 * * 0` | Every Sunday at midnight |
| `0 0 * * SUN` | Every Sunday at midnight using name |
| `0 0 1,15 * *` | At midnight on the 1st and 15th of each month |
| `0 0 1-15 * *` | At midnight every day from the 1st to the 15th |
| `0 0 */3 * *` | At midnight every three days |

### Validation examples

The following expressions are **not supported** and will be rejected:
- `0 0 * * *L` (L for last day of month)
- `0 0 * * *W` (W for nearest weekday)
- `0 0 * * *#2` (# for second Friday of month)


## Middleware

The `src/JobScheduler.Core/Middleware` namespace contains middleware components that handle cross-cutting concerns in the ASP.NET Core pipeline.

### GlobalExceptionMiddleware

The `GlobalExceptionMiddleware` catches all unhandled exceptions and ensures consistent error responses while preventing sensitive information leakage.

**Key Features:**
- Maps specific exception types to appropriate HTTP status codes:
  - `JobValidationException` and `CronExpressionException` → 400 Bad Request
  - `JobNotFoundException` → 404 Not Found
  - `ConcurrencyException` → 409 Conflict
  - `ExecutionException` and other unhandled exceptions → 500 Internal Server Error
- Logs all exceptions for audit and debugging purposes
- Returns standardized `ErrorResponse` JSON format:
  ```json
  {
    "message": "Error message",
    "timestamp": "2023-01-01T00:00:00Z",
    "exceptionType": "Exception.Type.Name",
    "stackTrace": "Detailed stack trace (development only)"
  }
  ```
- In development environments, includes exception details (stack trace and exception type) for debugging
- In production environments, returns only message and timestamp to prevent information leakage

**Usage:**
The middleware is automatically registered in the ASP.NET Core pipeline during application startup.

### LoggingMiddleware

The `LoggingMiddleware` tracks all HTTP requests and responses, recording details including headers, body, and execution time for debugging and audit purposes.

**Key Features:**
- Captures request details: method, path, query string, headers, and body (for non-GET requests)
- Captures response details: status code, headers, and body (truncated if >1000 characters)
- Measures execution time using `Stopwatch`
- Logs request/response information with appropriate log levels:
  - Error level for 5xx status codes
  - Warning level for 4xx status codes
  - Information level for 2xx/3xx status codes
- Excludes sensitive headers (Authorization, X-API-Key, Cookie, Password) from logs
- Skips logging for health check endpoints (`/health`, `/live`, `/ready`)
- Integrates with `AuditLogger` service to store API call audit records for non-health endpoints
- Automatically resets request/response streams after capturing to ensure normal pipeline processing

**Usage:**
The middleware is automatically registered in the ASP.NET Core pipeline during application startup.

### RateLimitMiddleware

The `RateLimitMiddleware` enforces rate limiting based on client identifier (IP address or user ID) using a sliding window algorithm to prevent abuse and ensure fair resource allocation.

**Key Features:**
- Uses sliding window algorithm for accurate rate limiting
- Identifies clients by authenticated user ID (preferred) or IP address
- Automatically skips rate limiting for health check endpoints
- Thread-safe implementation using `ConcurrentDictionary` for bucket storage
- Automatic bucket expiration to prevent memory leaks (buckets expire after 2× window size)
- Returns 429 Too Many Requests status code when limit is exceeded
- Includes `Retry-After` header indicating when client can retry
- Provides JSON error response with limit details:
  ```json
  {
    "error": "Rate limit exceeded",
    "retryAfter": 60,
    "message": "Maximum 1000 requests per 60 seconds"
  }
  ```

**RateLimitSettings Configuration:**
- `RequestsPerWindow`: Maximum requests allowed in the window (default: 1000)
- `WindowSizeSeconds`: Size of the sliding window in seconds (default: 60)

**Usage:**
The middleware is automatically registered in the ASP.NET Core pipeline during application startup. Custom settings can be provided via dependency injection.

## Benchmarks

### CryptoUtility

Provides cryptographic operations for securing sensitive data and generating secure tokens.

- `GenerateSecureRandomString(int length = 32)` - Generates a cryptographically secure random string
- `GenerateTimestampedToken()` - Generates a GUID-based token with timestamp embedded
- `ComputeSha256(string input)` - Computes SHA-256 hash of input string
- `ComputeHmacSha256(string message, string secret)` - Computes HMAC-SHA256 for message authentication
- `VerifyHmacSha256(string message, string signature, string secret)` - Verifies HMAC-SHA256 signature
- `EncryptAes256(string plaintext, string key)` - Encrypts string using AES-256-CBC
- `DecryptAes256(string ciphertext, string key, string iv)` - Decrypts AES-256-CBC ciphertext
- `CompareStringsSecurely(string a, string b)` - Performs constant-time string comparison
- `ComputeFileHash(Stream stream)` - Generates cryptographic hash for file integrity verification
- `GeneratePasswordHash(string password, int iterations = 10000)` - Generates a password hash using PBKDF2
- `VerifyPasswordHash(string password, string hash, string salt, int iterations = 10000)` - Verifies password against stored hash

**Usage example:**
```csharp
// Generate a secure random token for job authentication
string token = CryptoUtility.GenerateSecureRandomString();

// Hash sensitive data for storage
string hashedData = CryptoUtility.ComputeSha256("sensitive-job-data");

// Verify webhook signature
bool isValid = CryptoUtility.VerifyHmacSha256(payload, signature, secret);
```

### TimeUtility

Provides consistent time and date operations with proper timezone handling.

- `GetUtcNow()` - Gets current UTC time
- `FromUnixTimestamp(long unixTimestamp)` - Converts Unix timestamp to DateTime
- `ToUnixTimestamp(DateTime dateTime)` - Converts DateTime to Unix timestamp
- `ToIso8601(DateTime dateTime)` - Converts DateTime to ISO 8601 string format
- `ParseIso8601(string? isoString)` - Parses ISO 8601 string to DateTime
- `RoundDown(DateTime dateTime, TimeSpan interval)` - Rounds time down to nearest interval
- `RoundUp(DateTime dateTime, TimeSpan interval)` - Rounds time up to nearest interval
- `GetAge(DateTime birthDate, DateTime? referenceDate = null)` - Gets age in specified unit
- `IsBetweenTimes(DateTime time, TimeSpan startTime, TimeSpan endTime)` - Checks if a time falls within a time range
- `IsBetweenDates(DateTime date, DateTime startDate, DateTime endDate)` - Checks if a date falls within a date range
- `GetBusinessDaysBetween(DateTime startDate, DateTime endDate)` - Gets the number of business days between two dates
- `GetNextBusinessDay(DateTime date)` - Gets the next business day
- `GetPreviousBusinessDay(DateTime date)` - Gets the previous business day
- `GetStartOfWeek(DateTime date)` - Gets the start of the week (Monday)
- `GetEndOfWeek(DateTime date)` - Gets the end of the week (Sunday)
- `GetStartOfMonth(DateTime date)` - Gets the start of the month
- `GetEndOfMonth(DateTime date)` - Gets the end of the month
- `FormatDuration(TimeSpan duration)` - Formats duration in human-readable format
- `IsLeapYear(int year)` - Checks if a year is a leap year

**Usage example:**
```csharp
// Convert Unix timestamp to DateTime
DateTime time = TimeUtility.FromUnixTimestamp(1640995200);

// Format a duration for display
string durationText = TimeUtility.FormatDuration(TimeSpan.FromSeconds(90)); // "1 minute 30 seconds"

// Check if current time is within business hours
bool isWorkHours = TimeUtility.IsBetweenTimes(DateTime.UtcNow, new TimeSpan(9, 0, 0), new TimeSpan(17, 0, 0));
```

### ParseUtility

Provides safe parsing and type conversion operations with consistent error handling.

- `ParseInt(string? value, int defaultValue = 0)` - Safely parses integer from string
- `ParseLong(string? value, long defaultValue = 0)` - Safely parses long from string
- `ParseDouble(string? value, double defaultValue = 0.0)` - Safely parses double from string
- `ParseBool(string? value, bool defaultValue = false)` - Safely parses boolean from string
- `ParseDateTime(string? value, DateTime? defaultValue = null)` - Safely parses DateTime from string
- `ParseGuid(string? value)` - Safely parses Guid from string
- `ParseEnum<T>(string? value, T defaultValue)` - Safely parses enum from string
- `ParseJson<T>(string? json)` - Safely parses JSON string into typed object
- `ParseTimeSpan(string? value, TimeSpan? defaultValue = null)` - Safely parses TimeSpan from string
- `ParsePriority(string? priority)` - Parses priority string to numeric priority level (1-4)
- `FormatFileSize(long bytes)` - Formats bytes as human-readable file size
- `FormatDuration(long milliseconds)` - Formats milliseconds as human-readable duration
- `FormatPercentage(double value, int decimals = 2)` - Formats percentage value
- `ParseCsvLine(string line)` - Parses CSV line handling quoted fields with commas
- `EscapeCsvField(string field)` - Escapes CSV field for safe writing

**Usage example:**
```csharp
// Safely parse configuration values
int retryCount = ParseUtility.ParseInt(config["MaxRetries"], 3);
bool isEnabled = ParseUtility.ParseBool(config["IsEnabled"], false);
DateTime startTime = ParseUtility.ParseDateTime(config["StartTime"]);

// Parse CSV data
List<string> columns = ParseUtility.ParseCsvLine("value1,\"value, with comma\",value3");

// Format file size for display
string sizeText = ParseUtility.FormatFileSize(1024 * 1024 * 5); // "5.00 MB"
```

### ValidationUtility

Provides centralized validation logic for job scheduler operations.

- `ValidateJobName(string? name)` - Validates job name format and constraints
- `ValidateCronExpression(string? expression)` - Validates cron expression format
- `ValidateHandlerType(string? handlerType)` - Validates handler type format
- `ValidateJobConfiguration(Job job)` - Validates job configuration parameters
- `ValidateJsonParameters(string? jsonParams)` - Validates JSON parameter string format
- `ValidatePagination(int pageNumber, int pageSize)` - Validates page number and size parameters
- `ValidateRetryStrategy(string? strategy)` - Validates retry backoff strategy type

**Usage example:**
```csharp
// Validate job name before creation
ValidationResult nameResult = ValidationUtility.ValidateJobName("my-job_123");
if (!nameResult.IsValid)
{
    Console.WriteLine($"Invalid job name: {nameResult.Message}");
}

// Validate cron expression
ValidationResult cronResult = ValidationUtility.ValidateCronExpression("0 0 * * *");
if (cronResult.IsValid)
{
    // Proceed with job creation
}

// Validate job configuration
ValidationResult configResult = ValidationUtility.ValidateJobConfiguration(job);
if (!configResult.IsValid)
{
    throw new JobValidationException(configResult.Message);
}
```

### JobHelper

Provides helper methods for job operations and data handling.

- `SerializeParameters(object? parameters)` - Serializes job handler parameters to JSON
- `DeserializeParameters<T>(string? jsonParameters)` - Deserializes job handler parameters from JSON
- `GetJobStatusDescription(Job job)` - Gets a human-readable status description for a job
- `IsValidHandlerType(string? handlerType)` - Validates handler type format
- `GetExecutionFrequencyDescription(string cronExpression)` - Gets execution frequency description based on cron expression
- `CalculateReliabilityScore(Job job)` - Calculates the job reliability score (0-100) based on execution history
- `GetRecommendedAction(Job job)` - Gets recommended action based on job's current state
- `FormatDuration(long milliseconds)` - Formats duration in milliseconds to human-readable format
- `IsConcerning(Job job)` - Determines if a job should be marked as having concerning behavior

**Usage example:**
```csharp
// Get human-readable job status
string statusDesc = JobHelper.GetJobStatusDescription(job);
Console.WriteLine($"Job status: {statusDesc}");

// Get reliability score for monitoring
int reliabilityScore = JobHelper.CalculateReliabilityScore(job);
if (reliabilityScore < 50)
{
    Console.WriteLine($"Job reliability is low: {reliabilityScore}%");
}

// Get recommended action based on job state
string recommendation = JobHelper.GetRecommendedAction(job);
Console.WriteLine($"Recommendation: {recommendation}");

// Serialize job parameters for storage
string jsonParams = JobHelper.SerializeParameters(new { ReportType = "Summary", Format = "PDF" });
```

## Benchmarks

The `benchmarks/dotnet-job-scheduler.Benchmarks` project contains performance benchmarks for core scheduler components using BenchmarkDotNet. To run the benchmarks:

```bash
dotnet run -c Release
```

### Benchmark Classes

- **CacheServiceBenchmarks** - Measures in-memory caching operations for cron expressions, job metadata, performance metrics, and distributed lock leases
- **ConcurrencyManagerBenchmarks** - Measures global and per-job concurrency limit enforcement, execution slot acquisition/release
- **CronExpressionBenchmarks** - Measures cron expression parsing, schedule evaluation, and next execution time calculation throughput
- **CsvProcessingBenchmarks** - Measures CSV parsing and escaping used by export formatters and audit log serializers
- **JobExecutorServiceBenchmarks** - Measures actual job execution handling including timeout, error handling, retry logic, and metrics collection
- **JobManagementBenchmarks** - Measures job management operations: slug generation, JSON escaping, truncation, and credential masking
- **JobPipelineServiceBenchmarks** - Measures job pipeline operations: creation, validation, execution flow control, dependency resolution, and status tracking
- **JobSchedulerServiceBenchmarks** - Measures core scheduler operations: job creation/validation, schedule evaluation, and bulk job processing
- **RetryServiceBenchmarks** - Measures retry logic operations: delay calculation (exponential/linear/fixed backoff), policy validation, and attempt tracking
- **StringProcessingBenchmarks** - Measures string manipulation: slug generation, JSON escaping, truncation, and credential masking
- **JobDependencyBenchmarks** - Measures job dependency graph operations: adding/removing dependencies, topological ordering, and cycle detection
- **JobPipelineBenchmarks** - Measures job pipeline execution and status tracking performance
- **Exception Benchmarks** (JobSchedulerExceptionBenchmarks, CyclicDependencyExceptionBenchmarks) - Measures exception creation and ToString() performance

## Running tests

To run the tests, use the `dotnet test` command.

### Test projects

1. **JobScheduler.Core.Tests** (located in `tests/JobScheduler.Core.Tests`)
   - Contains unit tests for the core job scheduler functionality.
   - Run all tests: `dotnet test tests/JobScheduler.Core.Tests/JobScheduler.Core.Tests.csproj`
   - Run tests for a specific class: `dotnet test tests/JobScheduler.Core.Tests/JobScheduler.Core.Tests.csproj --filter "FullyQualifiedName~<ClassName>"`

2. **dotnet-job-scheduler.Tests** (located in `tests/dotnet-job-scheduler.Tests`)
   - Contains integration and end-to-end tests for the job scheduler application.
   - Run all tests: `dotnet test tests/dotnet-job-scheduler.Tests/dotnet-job-scheduler.Tests.csproj`
   - Run tests for a specific class: `dotnet test tests/dotnet-job-scheduler.Tests/dotnet-job-scheduler.Tests.csproj --filter "FullyQualifiedName~<ClassName>"`

Note: The third test project `src/JobScheduler.Core.Tests` does not exist in this repository.

## Performance monitoring

The job scheduler includes built-in performance monitoring capabilities through the `PerformanceMonitor` and `ExecutionStatisticsService` services. These services collect, analyze, and report on job execution metrics to help identify bottlenecks, track performance trends, and detect anomalies.

### PerformanceMonitor

The `PerformanceMonitor` service (`src/JobScheduler.Core/Services/PerformanceMonitor.cs`) provides real-time monitoring of scheduler performance metrics including execution times, throughput, and resource usage.

#### Key features

- **Execution time tracking**: Records execution time for individual jobs with success/failure status
- **Metrics aggregation**: Computes average, minimum, and maximum execution times
- **Throughput measurement**: Calculates executions per minute for the scheduler
- **Success rate calculation**: Tracks percentage of successful executions
- **Percentile analysis**: Supports percentile calculations (P95, P99) for SLA monitoring
- **Resource monitoring**: Provides CPU utilization and memory usage measurements
- **Timeline data**: Generates hourly aggregated performance data for dashboard visualization
- **Metrics summary**: Provides comprehensive statistics summary including total executions, success rates, and resource usage

#### Core classes

- `PerformanceMonitor`: Main service for recording and retrieving performance metrics
- `PerformanceMetric`: Individual performance metric record containing job ID, name, execution time, success status, and timestamp
- `MetricsSummary`: Summary statistics including total executions, successful/failed executions, average/min/max execution times, and memory usage
- `PerformanceTimelinePoint`: Hourly aggregated data point showing execution counts, success/failure counts, and average execution time

#### Usage example

```csharp
using JobScheduler.Core.Services;
using Microsoft.Extensions.Logging;

// Assume logger is available from dependency injection
var performanceMonitor = new PerformanceMonitor(logger);

// Record a job execution
performanceMonitor.RecordExecutionTime(
    jobId: Guid.NewGuid(),
    jobName: "ReportGenerationJob",
    elapsedMs: 1542,
    success: true);

// Get average execution time for a specific job
var avgTime = performanceMonitor.GetAverageExecutionTime(jobId);

// Get overall scheduler throughput (executions per minute)
var throughput = performanceMonitor.GetThroughputPerMinute();

// Get success rate percentage
var successRate = performanceMonitor.GetSuccessRate();

// Get P95 execution time for SLA monitoring
var p95Time = performanceMonitor.GetPercentileExecutionTime(jobId, 95);

// Get comprehensive metrics summary
var summary = performanceMonitor.GetSummary();
Console.WriteLine($"Total executions: {summary.TotalExecutions}");
Console.WriteLine($"Average execution time: {summary.AverageExecutionTimeMs}ms");
Console.WriteLine($"Success rate: {summary.SuccessRate:F2}%");
```

### ExecutionStatisticsService

The `ExecutionStatisticsService` (`src/JobScheduler.Core/Services/ExecutionStatisticsService.cs`) computes advanced execution statistics and analytics for jobs, providing detailed performance analysis including percentiles, trends, and anomaly detection.

#### Key features

- **Comprehensive job statistics**: Success rates, execution time metrics, and last execution timestamp
- **Performance analysis**: Percentile-based analysis (median, P95, P99) with slowest/fastest execution timestamps
- **Trend analysis**: Daily performance trends showing execution counts, average execution times, and success rates over time
- **Anomaly detection**: Identifies anomalous execution times using standard deviation (executions >2σ from mean)
- **Historical analysis**: Works with historical execution data from the repository

#### Core classes

- `ExecutionStatsResponse`: Basic job statistics including total executions, successful/failed executions, success rate, average/min/max execution times, and last execution timestamp
- `PerformanceAnalysisResponse`: Detailed performance metrics including average, median, P95, P99 execution times, slowest/fastest execution times and timestamps
- `PerformanceTrendPoint`: Daily trend data point showing date, execution count, average execution time, success rate, and maximum execution time
- `ExecutionAnomalyReport`: Anomaly detection result showing execution ID, timestamp, actual/expected execution times, deviation factor, and anomaly type (SlowExecution/FastExecution)

#### Usage example

```csharp
using JobScheduler.Core.Services;
using Microsoft.Extensions.Logging;

// Assume repositories are available from dependency injection
var executionStatisticsService = new ExecutionStatisticsService(
    executionRepository,
    jobRepository,
    logger);

// Get comprehensive statistics for a job
var stats = await executionStatisticsService.GetJobExecutionStatsAsync(jobId);
if (stats != null)
{
    Console.WriteLine($"Job {stats.JobId} statistics:");
    Console.WriteLine($"  Total executions: {stats.TotalExecutions}");
    Console.WriteLine($"  Success rate: {stats.SuccessRate:F2}%");
    Console.WriteLine($"  Average execution time: {stats.AverageExecutionTimeMs}ms");
}

// Get detailed performance analysis including percentiles
var analysis = await executionStatisticsService.GetJobPerformanceAnalysisAsync(jobId);
if (analysis != null)
{
    Console.WriteLine($"Performance analysis for job {analysis.JobId}:");
    Console.WriteLine($"  Average execution time: {analysis.AverageExecutionTimeMs}ms");
    Console.WriteLine($"  Median execution time: {analysis.MedianExecutionTimeMs}ms");
    Console.WriteLine($"  P95 execution time: {analysis.P95ExecutionTimeMs}ms");
    Console.WriteLine($"  P99 execution time: {analysis.P99ExecutionTimeMs}ms");
    Console.WriteLine($"  Slowest execution: {analysis.SlowestExecutionTimeMs}ms at {analysis.SlowestExecutionAt}");
    Console.WriteLine($"  Fastest execution: {analysis.FastestExecutionTimeMs}ms at {analysis.FastestExecutionAt}");
}

// Get performance trend over the last 7 days
var trend = await executionStatisticsService.GetPerformanceTrendAsync(jobId, days: 7);
foreach (var point in trend)
{
    Console.WriteLine($"{point.Date:yyyy-MM-dd}: {point.ExecutionCount} executions, " +
                     $"avg {point.AverageExecutionTimeMs}ms, success rate {point.SuccessRate:F1}%");
}

// Detect execution anomalies
var anomalies = await executionStatisticsService.DetectExecutionAnomaliesAsync(jobId);
foreach (var anomaly in anomalies)
{
    Console.WriteLine($"{anomaly.AnomalyType} on {anomaly.Timestamp:yyyy-MM-dd HH:mm:ss}: " +
                     $"{anomaly.ExecutionTimeMs}ms (expected {anomaly.ExpectedTimeMs}ms, " +
                     $"deviation factor {anomaly.DeviationFactor:F2})");
}
```

### Integration with controllers

Performance monitoring data is exposed through REST API endpoints:

- **DashboardController**: 
  - `GET /api/Dashboard/performance-timeline?hours={hours}` - Returns hourly performance timeline data
  - `GET /api/Dashboard/overview` - Includes average execution time and success rate in overview

- **ExecutionsController**:
  - `GET /api/Executions/job/{jobId}/stats` - Returns execution statistics for a specific job
  - `GET /api/Executions/job/{jobId}/performance` - Returns performance analysis including percentiles

- **HistoryController**:
  - `GET /api/History/jobs/{jobId}/summary` - Returns job execution summary with success rates and average duration

These services work together to provide comprehensive performance monitoring capabilities, enabling operators to track job scheduler health, identify performance bottlenecks, and make data-driven decisions for optimization and capacity planning.

## Notifications

The job scheduler includes notification services for alerting external systems about job events. Notification services can be enabled and configured through the `NotificationSettings` class.

### Notification Settings

Notification services are configured via the `NotificationSettings` class, which controls whether each notification type is enabled and provides service-specific configuration.

#### Configuration Properties

- `EnableWebhooks` (bool): Whether webhook notifications are enabled (default: false)
- `EnableSlack` (bool): Whether Slack notifications are enabled (default: false)
- `EnableEmail` (bool): Whether email notifications are enabled (default: false)
- `SlackWebhookUrl` (string): The Slack webhook URL for Slack notifications
- `SmtpServer` (string): SMTP server host name for email notifications
- `SmtpPort` (int): SMTP server port (default: 587)
- `SmtpUsername` (string): SMTP user name
- `SmtpPassword` (string): SMTP password
- `SmtpFromEmail` (string): Sender email address for SMTP messages
- `AlertEmails` (List<string>): Email addresses that receive alerts (default: empty list)

These settings are typically configured through dependency injection or the application's configuration system.

### SlackNotificationService

The `SlackNotificationService` sends notifications to Slack channels via webhooks for job execution events and scheduler alerts.

#### Public API

- `SendJobFailureNotificationAsync(Job job, JobExecution execution, string webhookUrl)` - Sends job execution failure notification with error message and retry information
- `SendJobSuccessNotificationAsync(Job job, JobExecution execution, string webhookUrl)` - Sends job execution success notification with execution time and performance metrics
- `SendSchedulerAlertAsync(string title, string message, string severity, string webhookUrl)` - Sends alert for critical scheduler events with severity-based coloring

#### Configuration

Requires a Slack webhook URL. The service uses different attachment colors based on event type:
- Warning color for job failures that can still be retried
- Danger color for job failures that have exhausted retries
- Good color for successful job executions
- Configurable colors for scheduler alerts based on severity

#### Payload Shape

Notifications use Slack's attachment format with fields containing:
- Job name and status
- Execution time
- Retry attempt information (for failures)
- Success rate (for successes)
- Severity and timestamp (for scheduler alerts)

#### Usage Example

```csharp
using System;
using System.Threading.Tasks;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

// Setup Slack notification service (typically done via dependency injection)
var httpClient = new HttpClient();
var logger = NullLogger<SlackNotificationService>.Instance;
var slackService = new SlackNotificationService(httpClient, logger);

// Example: Send job failure notification
var job = new Job { Id = Guid.NewGuid(), Name = "ReportJob", MaxRetries = 3 };
var execution = new JobExecution 
{ 
    Id = Guid.NewGuid(), 
    ExecutionTimeMs = 1500, 
    RetryAttempt = 1, 
    ErrorMessage = "Database timeout" 
};

await slackService.SendJobFailureNotificationAsync(
    job, 
    execution, 
    "<your-slack-webhook-url>"
);

// Example: Send scheduler alert
await slackService.SendSchedulerAlertAsync(
    "Scheduler Maintenance",
    "The scheduler will be restarted in 5 minutes for maintenance",
    "Warning",
    "<your-slack-webhook-url>"
);
```

### WebhookNotificationService

The `WebhookNotificationService` sends HTTP webhook notifications for job execution events with delivery retry and signature verification.

#### Public API

- `SendExecutionNotificationAsync(Job job, JobExecution execution, WebhookConfig config)` - Sends webhook notification for job execution completion
- `RegisterWebhookAsync(Guid jobId, string webhookUrl, string? secret = null)` - Registers a webhook endpoint for job events
- `UnregisterWebhookAsync(Guid jobId)` - Unregisters a webhook for a job
- `GetWebhookConfigAsync(Guid jobId)` - Retrieves webhook configuration for a job
- `TestWebhookAsync(string webhookUrl, string? secret = null)` - Tests webhook connectivity and response

#### Configuration

Webhook configuration is stored in the `WebhookConfig` class:
- `JobId`: Associated job identifier
- `WebhookUrl`: Target webhook URL (HTTP or HTTPS)
- `Secret`: Optional secret for HMAC-SHA256 signature verification
- `IsActive`: Whether the webhook is active
- `CreatedAt`: Configuration creation timestamp
- `MaxRetries`: Maximum delivery retry attempts (default: 5)

#### Payload Shape

Webhook payloads (`WebhookPayload`) include:
- `EventType`: Type of webhook event (e.g., "job.execution.completed")
- `Timestamp`: When the event occurred
- `JobId` and `JobName`: Associated job information
- `ExecutionId`: Job execution identifier (if applicable)
- `Status`: Execution status (Success, Failed, etc.)
- `ExecutionTimeMs`: Execution time in milliseconds
- `ErrorMessage`: Error message if execution failed
- `RetryAttempt`: Current retry attempt for webhook delivery

#### Features

- **Delivery Retry**: Exponential backoff retry strategy (starting at 1 second, max 30 seconds)
- **Signature Verification**: HMAC-SHA256 signature validation when secret is configured
- **Event Filtering**: Sends notifications only for job execution completed events
- **Timeout Handling**: Configurable request timeout (default: 10 seconds)
- **Caching**: Webhook configurations are cached for performance

#### Usage Example

```csharp
using System;
using System.Threading.Tasks;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

// Setup webhook notification service (typically done via dependency injection)
var httpClient = new HttpClient();
var logger = NullLogger<WebhookNotificationService>.Instance;
var cacheService = new CacheService(new MemoryCache(new MemoryCacheOptions()), logger);
var webhookService = new WebhookNotificationService(httpClient, logger, cacheService);

// Example: Register a webhook for a job
var jobId = Guid.NewGuid();
await webhookService.RegisterWebhookAsync(
    jobId,
    "https://example.com/webhooks/job-events",
    "my-secret-key"  // Optional secret for signature verification
);

// Example: Send execution notification (typically called internally by the scheduler)
var job = new Job { Id = jobId, Name = "DataProcessingJob" };
var execution = new JobExecution 
{ 
    Id = Guid.NewGuid(), 
    Status = JobScheduler.Core.Constants.ExecutionStatus.Success,
    ExecutionTimeMs = 2500 
};

// Get the webhook config and send notification
var config = await webhookService.GetWebhookConfigAsync(jobId);
if (config != null)
{
    await webhookService.SendExecutionNotificationAsync(job, execution, config);
}

// Example: Test webhook connectivity
var testResult = await webhookService.TestWebhookAsync(
    "https://example.com/webhooks/job-events",
    "my-secret-key"
);

if (testResult.Success)
{
    Console.WriteLine("Webhook is reachable and configured correctly");
}
else
{
    Console.WriteLine($"Webhook test failed: {testResult.Message}");
}
```
| `CreateJob` | `POST /api/Jobs` | JSON `CreateJobRequest` body | `201 Created`, `400 Bad Request` |
| `GetJob` | `GET /api/Jobs/{id}` | `id` (Guid) | `200 OK`, `404 Not Found` |
| `ListJobs` | `GET /api/Jobs` | Optional query parameters: `status`, `pageNumber` (default `1`), and `pageSize` (default `10`) | `200 OK` |
| `UpdateJob` | `PUT /api/Jobs/{id}` | `id` (Guid) and JSON `CreateJobRequest` body | `200 OK`, `400 Bad Request`, `404 Not Found` |
| `DeleteJob` | `DELETE /api/Jobs/{id}` | `id` (Guid) | `204 No Content`, `404 Not Found` |
| `SuspendJob` | `POST /api/Jobs/{id}/suspend` | `id` (Guid) and optional JSON `SuspendJobRequest` body containing `reason` | `200 OK`, `404 Not Found` |
| `ResumeJob` | `POST /api/Jobs/{id}/resume` | `id` (Guid) | `200 OK`, `404 Not Found` |
| `TriggerJobExecution` | `POST /api/Jobs/{id}/execute` | `id` (Guid) | `200 OK`, `404 Not Found`, `409 Conflict` |
| `GetJobExecutionHistory` | `GET /api/Jobs/{id}/history` | `id` (Guid) and optional `limit` query parameter (default `20`) | `200 OK`, `404 Not Found` |

Create a job with a `CreateJobRequest` body:

```bash
curl -X POST "http://localhost:5000/api/Jobs" \
  -H "Content-Type: application/json" \
  -d '{
    "name": "Nightly report",
    "description": "Generate the nightly reporting dataset",
    "cronExpression": "0 2 * * *",
    "timeZoneId": "UTC",
    "handlerType": "JobScheduler.Handlers.NightlyReportHandler",
    "handlerParameters": "{\"reportType\":\"summary\"}",
    "priority": 1,
    "maxConcurrentExecutions": 1,
    "maxRetries": 3,
    "retryBackoffSeconds": 60,
    "executionTimeoutSeconds": 300,
    "isActive": true
  }'
```
