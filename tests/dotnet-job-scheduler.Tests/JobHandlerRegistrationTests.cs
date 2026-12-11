#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using JobScheduler.Core.Abstractions;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Constants;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using JobScheduler.Core.Exceptions;
using JobScheduler.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DotnetJobScheduler.Tests;

/// <summary>
/// Tests the job handler registry: registered handlers are created from the container with constructor injection,
/// and unregistered handler types are rejected or reflected according to <see cref="JobSchedulerOptions.AllowUnregisteredHandlerTypes"/>.
/// </summary>
public sealed class JobHandlerRegistrationTests
{
    /// <summary>
    /// Creates a service provider backed by an isolated in-memory database, with the handlers that the test registers.
    /// </summary>
    private static ServiceProvider BuildProvider(
        Action<JobSchedulerOptions> configure,
        Action<IServiceCollection> register,
        ILogger<JobExecutorService>? executorLogger = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        if (executorLogger is not null)
        {
            services.AddSingleton(executorLogger);
        }

        services.AddJobScheduler(options =>
        {
            options.Store = new InMemoryJobStore();
            configure(options);
        });

        register(services);

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Builds a valid job that runs the given handler type with no retries, so failing runs finish immediately.
    /// </summary>
    private static Job CreateJob(string name, string handlerType, string? handlerParameters = null) => new()
    {
        Name = name,
        CronExpression = "0 9 * * *",
        HandlerType = handlerType,
        HandlerParameters = handlerParameters,
        MaxRetries = 0
    };

    /// <summary>
    /// Registered handler with a constructor-injected dependency and a string constructor parameter runs and receives both.
    /// </summary>
    [Fact]
    public async Task RegisteredHandler_RunsWithInjectedDependency_AndHandlerParameters()
    {
        await using var provider = BuildProvider(
            _ => { },
            services =>
            {
                services.AddSingleton<IGreetingSource, FixedGreetingSource>();
                services.AddJobHandler<GreetingHandler>("greeting");
            });
        using var scope = provider.CreateScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();
        var executor = scope.ServiceProvider.GetRequiredService<JobExecutorService>();

        var job = CreateJob("greeting-job", "greeting", handlerParameters: "world");
        await scheduler.CreateJobAsync(job);

        var execution = await executor.ExecuteJobAsync(job);

        execution.Status.Should().Be(ExecutionStatus.Success);
        execution.Output.Should().Be("Hello world");
    }

    /// <summary>
    /// A registered handler with only a parameterless constructor still runs when the job carries handler parameters.
    /// </summary>
    [Fact]
    public async Task RegisteredHandler_WithoutStringConstructor_RunsWhenJobHasParameters()
    {
        await using var provider = BuildProvider(
            _ => { },
            services => services.AddJobHandler<ParameterlessHandler>("parameterless"));
        using var scope = provider.CreateScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();
        var executor = scope.ServiceProvider.GetRequiredService<JobExecutorService>();

        var job = CreateJob("parameterless-job", "parameterless", handlerParameters: "ignored");
        await scheduler.CreateJobAsync(job);

        var execution = await executor.ExecuteJobAsync(job);

        execution.Status.Should().Be(ExecutionStatus.Success);
        execution.Output.Should().Be("ok");
    }

    /// <summary>
    /// With unregistered types disallowed, a job naming an unregistered handler type is rejected when it is created.
    /// </summary>
    [Fact]
    public async Task CreateJobAsync_RejectsUnregisteredHandlerType_WhenUnregisteredTypesDisallowed()
    {
        await using var provider = BuildProvider(
            options => options.AllowUnregisteredHandlerTypes = false,
            services => services.AddJobHandler<ParameterlessHandler>("parameterless"));
        using var scope = provider.CreateScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();

        var job = CreateJob("reflected-job", typeof(ReflectedHandler).AssemblyQualifiedName!);

        var act = () => scheduler.CreateJobAsync(job);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    /// <summary>
    /// With unregistered types disallowed, a registered handler is accepted both by its registered name and by its assembly-qualified name.
    /// </summary>
    [Fact]
    public async Task CreateJobAsync_AcceptsRegisteredHandler_ByNameOrAssemblyQualifiedName_WhenUnregisteredTypesDisallowed()
    {
        await using var provider = BuildProvider(
            options => options.AllowUnregisteredHandlerTypes = false,
            services => services.AddJobHandler<ParameterlessHandler>("parameterless"));
        using var scope = provider.CreateScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();

        var byName = await scheduler.CreateJobAsync(CreateJob("by-name-job", "parameterless"));
        var byAssemblyQualifiedName = await scheduler.CreateJobAsync(
            CreateJob("by-aqn-job", typeof(ParameterlessHandler).AssemblyQualifiedName!));

        byName.Id.Should().NotBe(Guid.Empty);
        byAssemblyQualifiedName.Id.Should().NotBe(Guid.Empty);
    }

    /// <summary>
    /// With unregistered types disallowed, the executor refuses to run a stored job whose handler type is not registered.
    /// </summary>
    [Fact]
    public async Task ExecuteJobAsync_DoesNotRunUnregisteredHandler_WhenUnregisteredTypesDisallowed()
    {
        NeverRunHandler.Invocations = 0;
        await using var provider = BuildProvider(
            options => options.AllowUnregisteredHandlerTypes = false,
            services => services.AddJobHandler<ParameterlessHandler>("parameterless"));
        using var scope = provider.CreateScope();
        var jobRepository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var executor = scope.ServiceProvider.GetRequiredService<JobExecutorService>();

        // Stored directly, bypassing CreateJobAsync, to exercise the executor-side check.
        var job = CreateJob("stored-job", typeof(NeverRunHandler).AssemblyQualifiedName!);
        await jobRepository.AddAsync(job);
        await jobRepository.SaveChangesAsync();

        var execution = await executor.ExecuteJobAsync(job);

        execution.Status.Should().Be(ExecutionStatus.Failed);
        execution.ErrorMessage.Should().Contain("not registered");
        NeverRunHandler.Invocations.Should().Be(0);
    }

    /// <summary>
    /// By default, an unregistered handler type still runs by reflection, and the executor logs a warning.
    /// </summary>
    [Fact]
    public async Task ExecuteJobAsync_RunsUnregisteredHandler_AndLogsWarning_WhenAllowedByDefault()
    {
        var logger = new TestLogger<JobExecutorService>();
        await using var provider = BuildProvider(
            _ => { },
            _ => { },
            logger);
        using var scope = provider.CreateScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<JobSchedulerService>();
        var executor = scope.ServiceProvider.GetRequiredService<JobExecutorService>();

        var job = CreateJob("reflected-job", typeof(ReflectedHandler).AssemblyQualifiedName!);
        await scheduler.CreateJobAsync(job);

        var execution = await executor.ExecuteJobAsync(job);

        execution.Status.Should().Be(ExecutionStatus.Success);
        execution.Output.Should().Be("reflected");
        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning);
    }

    /// <summary>
    /// Registering two different types under the same name is rejected, so a name always maps to one handler.
    /// </summary>
    [Fact]
    public void Register_SameNameForDifferentTypes_Throws()
    {
        var registry = new JobHandlerRegistry();
        registry.Register(typeof(ParameterlessHandler), "shared");

        var act = () => registry.Register(typeof(ReflectedHandler), "shared");

        act.Should().Throw<InvalidOperationException>();
    }

    /// <summary>
    /// In-memory store that gives each test its own database.
    /// </summary>
    private sealed class InMemoryJobStore : IJobStore
    {
        private readonly string _databaseName = Guid.NewGuid().ToString();

        /// <inheritdoc />
        public void Configure(DbContextOptionsBuilder optionsBuilder) => optionsBuilder.UseInMemoryDatabase(_databaseName);
    }

    /// <summary>
    /// Dependency supplied by the container to <see cref="GreetingHandler"/>.
    /// </summary>
    public interface IGreetingSource
    {
        /// <summary>The greeting word.</summary>
        string Greeting { get; }
    }

    /// <summary>
    /// Greeting source with a fixed word.
    /// </summary>
    public sealed class FixedGreetingSource : IGreetingSource
    {
        /// <inheritdoc />
        public string Greeting => "Hello";
    }

    /// <summary>
    /// Registered handler that takes an injected service and the job's handler parameters.
    /// </summary>
    public sealed class GreetingHandler(IGreetingSource source, string name) : IJobHandler
    {
        /// <inheritdoc />
        public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken) =>
            Task.FromResult($"{source.Greeting} {name}");
    }

    /// <summary>
    /// Registered handler with only a parameterless constructor.
    /// </summary>
    public sealed class ParameterlessHandler : IJobHandler
    {
        /// <inheritdoc />
        public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken) => Task.FromResult("ok");
    }

    /// <summary>
    /// Unregistered handler used to check reflection fallback.
    /// </summary>
    public sealed class ReflectedHandler : IJobHandler
    {
        /// <inheritdoc />
        public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken) => Task.FromResult("reflected");
    }

    /// <summary>
    /// Unregistered handler that counts its invocations, so a test can prove it never ran.
    /// </summary>
    public sealed class NeverRunHandler : IJobHandler
    {
        /// <summary>Number of times this handler ran. Only the disallowed-types test reads or writes it.</summary>
        public static int Invocations;

        /// <inheritdoc />
        public Task<string> ExecuteAsync(Job job, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Invocations);
            return Task.FromResult("ran");
        }
    }
}
