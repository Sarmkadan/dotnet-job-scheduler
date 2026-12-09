#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using JobScheduler.Core.Abstractions;
using JobScheduler.Core.Configuration;
using JobScheduler.Core.Constants;
using JobScheduler.Core.Data;
using JobScheduler.Core.Services;

namespace JobScheduler.Core.Tests;

/// <summary>
/// Unit and composition tests for <see cref="JobSchedulerBuilder"/>.
/// Covers fluent configuration, validation at <see cref="JobSchedulerBuilder.Build"/>,
/// and registration of the built options into the DI container.
/// </summary>
public sealed class JobSchedulerBuilderTests
{
    private static string NewInMemoryConnectionString() =>
        $"Data Source=file:{Guid.NewGuid():N}?mode=memory&cache=shared";

    /// <summary>
    /// Minimal store used to verify that the builder keeps the instance it is given.
    /// </summary>
    private sealed class FakeJobStore : IJobStore
    {
        /// <summary>Number of times <see cref="Configure"/> was invoked.</summary>
        public int ConfigureCalls { get; private set; }

        /// <inheritdoc />
        public void Configure(Microsoft.EntityFrameworkCore.DbContextOptionsBuilder optionsBuilder)
        {
            ConfigureCalls++;
        }
    }

    [Fact]
    public void Build_WithoutStore_ThrowsInvalidOperationExceptionNamingWithStore()
    {
        // Arrange
        var builder = new JobSchedulerBuilder();

        // Act & Assert
        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("WithStore", ex.Message);
    }

    [Fact]
    public void Build_WithStoreOnly_AppliesDefaults()
    {
        // Arrange
        var store = new FakeJobStore();

        // Act
        var options = new JobSchedulerBuilder().WithStore(store).Build();

        // Assert
        Assert.Same(store, options.Store);
        Assert.Same(SystemTimeProvider.Instance, options.Clock);
        Assert.NotNull(options.Notifications);
        Assert.False(options.Notifications.EnableWebhooks);
        Assert.Equal(SchedulerConstants.DefaultMaxConcurrentJobs, options.MaxConcurrentJobs);
        Assert.Equal(SchedulerConstants.DefaultMaxRetries, options.DefaultMaxRetries);
        Assert.Equal(SchedulerConstants.DefaultRetryBackoffSeconds, options.DefaultRetryBackoffSeconds);
    }

    [Fact]
    public void WithMaxConcurrency_SetsLimit()
    {
        // Act
        var options = new JobSchedulerBuilder()
            .WithStore(new FakeJobStore())
            .WithMaxConcurrency(7)
            .Build();

        // Assert
        Assert.Equal(7, options.MaxConcurrentJobs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void WithMaxConcurrency_BelowOne_ThrowsArgumentOutOfRangeException(int value)
    {
        // Arrange
        var builder = new JobSchedulerBuilder();

        // Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithMaxConcurrency(value));
    }

    [Fact]
    public void WithRetryPolicy_SetsDefaultRetryValues()
    {
        // Act
        var options = new JobSchedulerBuilder()
            .WithStore(new FakeJobStore())
            .WithRetryPolicy(maxRetries: 5, initialBackoffSeconds: 10)
            .Build();

        // Assert
        Assert.Equal(5, options.DefaultMaxRetries);
        Assert.Equal(10, options.DefaultRetryBackoffSeconds);
    }

    [Fact]
    public void WithRetryPolicy_NegativeValues_ThrowArgumentOutOfRangeException()
    {
        // Arrange
        var builder = new JobSchedulerBuilder();

        // Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithRetryPolicy(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithRetryPolicy(0, -1));
    }

    [Fact]
    public void WithNotifications_StoresSettings()
    {
        // Arrange
        var settings = new NotificationSettings { EnableSlack = true, SlackWebhookUrl = "https://hooks.example.test/x" };

        // Act
        var options = new JobSchedulerBuilder()
            .WithStore(new FakeJobStore())
            .WithNotifications(settings)
            .Build();

        // Assert
        Assert.Same(settings, options.Notifications);
    }

    [Fact]
    public void WithNotifications_Null_ThrowsArgumentNullException()
    {
        // Arrange
        var builder = new JobSchedulerBuilder();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => builder.WithNotifications(null!));
    }

    [Fact]
    public void WithClock_StoresClock()
    {
        // Arrange
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));

        // Act
        var options = new JobSchedulerBuilder()
            .WithStore(new FakeJobStore())
            .WithClock(clock)
            .Build();

        // Assert
        Assert.Same(clock, options.Clock);
    }

    [Fact]
    public void WithClock_Null_ThrowsArgumentNullException()
    {
        // Arrange
        var builder = new JobSchedulerBuilder();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => builder.WithClock(null!));
    }

    [Fact]
    public void WithStore_Null_ThrowsArgumentNullException()
    {
        // Arrange
        var builder = new JobSchedulerBuilder();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => builder.WithStore(null!));
    }

    [Fact]
    public void Configure_AppliesActionToOptions()
    {
        // Act
        var options = new JobSchedulerBuilder()
            .WithStore(new FakeJobStore())
            .Configure(o => o.QueuePollIntervalMs = 1234)
            .Build();

        // Assert
        Assert.Equal(1234, options.QueuePollIntervalMs);
    }

    [Fact]
    public void Configure_InvalidValue_IsReportedByBuild()
    {
        // Arrange
        var builder = new JobSchedulerBuilder()
            .WithStore(new FakeJobStore())
            .Configure(o => o.MaxConcurrentJobs = 0);

        // Act & Assert
        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("MaxConcurrentJobs", ex.Message);
    }

    [Fact]
    public void Build_ReportsAllProblemsInOneException()
    {
        // Arrange - no store, and an invalid retry count smuggled in via Configure.
        var builder = new JobSchedulerBuilder()
            .Configure(o => o.DefaultMaxRetries = -2);

        // Act & Assert
        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("WithStore", ex.Message);
        Assert.Contains("DefaultMaxRetries", ex.Message);
    }

    [Fact]
    public void Build_ReturnsIndependentSnapshot()
    {
        // Arrange
        var builder = new JobSchedulerBuilder().WithStore(new FakeJobStore()).WithMaxConcurrency(3);
        var first = builder.Build();

        // Act - change the builder after building.
        builder.WithMaxConcurrency(9);
        var second = builder.Build();

        // Assert
        Assert.Equal(3, first.MaxConcurrentJobs);
        Assert.Equal(9, second.MaxConcurrentJobs);
    }

    [Fact]
    public async Task Build_ThenAddJobScheduler_ResolvesStoreClockAndNotifications()
    {
        // Arrange
        var connectionString = NewInMemoryConnectionString();
        using var keepAlive = new SqliteConnection(connectionString);
        keepAlive.Open();

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var notifications = new NotificationSettings { EnableWebhooks = true };
        var options = new JobSchedulerBuilder()
            .WithStore(new SqliteJobStore(connectionString))
            .WithMaxConcurrency(4)
            .WithRetryPolicy(2, 1)
            .WithNotifications(notifications)
            .WithClock(clock)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        var result = services.AddJobScheduler(options);
        using var provider = services.BuildServiceProvider();
        await provider.InitializeDatabaseAsync();
        provider.ValidateSchedulerConfiguration();

        // Assert
        Assert.Same(services, result);
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<JobSchedulerContext>());
        Assert.Same(clock, scope.ServiceProvider.GetRequiredService<ITimeProvider>());
        Assert.Same(notifications, scope.ServiceProvider.GetRequiredService<NotificationSettings>());
    }

    [Fact]
    public void AddJobScheduler_WithNullOptions_ThrowsArgumentNullException()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() =>
            DependencyInjectionExtensions.AddJobScheduler(services, (JobSchedulerOptions)null!));
    }

    [Fact]
    public void SqliteJobStore_WithBlankConnectionString_ThrowsArgumentException()
    {
        // Act & Assert
        Assert.ThrowsAny<ArgumentException>(() => new SqliteJobStore("   "));
    }

    [Fact]
    public void SqliteJobStore_ToString_MasksConnectionString()
    {
        // Arrange
        var store = new SqliteJobStore("Data Source=secret-location.db");

        // Act
        var text = store.ToString();

        // Assert
        Assert.DoesNotContain("secret-location", text);
    }
}
