using Xunit;
using JobScheduler.Core.Configuration;

namespace JobScheduler.Core.Tests;

public class DotnetJobSchedulerOptionsTests
{
    [Fact]
    public void DefaultValues_AreCorrect()
    {
        // Arrange & Act
        var options = new DotnetJobSchedulerOptions();

        // Assert
        Assert.Equal(string.Empty, options.ConnectionString);
        Assert.Equal(0, options.MaxConcurrentJobs);
        Assert.Equal(0, options.DefaultTimeoutSeconds);
        Assert.Equal(0, options.DefaultMaxRetries);
        Assert.Equal(0, options.DefaultRetryBackoffSeconds);
        Assert.Equal(0, options.QueuePollIntervalMs);
        Assert.False(options.EnableCleanup);
        Assert.Equal(0, options.CleanupIntervalMs);
    }

    [Fact]
    public void Properties_CanBeSetAndRetrieved()
    {
        // Arrange
        var options = new DotnetJobSchedulerOptions();

        // Act
        options.ConnectionString = "Server=localhost;Database=TestDb;";
        options.MaxConcurrentJobs = 5;
        options.DefaultTimeoutSeconds = 60;
        options.DefaultMaxRetries = 3;
        options.DefaultRetryBackoffSeconds = 10;
        options.QueuePollIntervalMs = 1000;
        options.EnableCleanup = true;
        options.CleanupIntervalMs = 3600000;

        // Assert
        Assert.Equal("Server=localhost;Database=TestDb;", options.ConnectionString);
        Assert.Equal(5, options.MaxConcurrentJobs);
        Assert.Equal(60, options.DefaultTimeoutSeconds);
        Assert.Equal(3, options.DefaultMaxRetries);
        Assert.Equal(10, options.DefaultRetryBackoffSeconds);
        Assert.Equal(1000, options.QueuePollIntervalMs);
        Assert.True(options.EnableCleanup);
        Assert.Equal(3600000, options.CleanupIntervalMs);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void PositiveProperties_AcceptValuesAtOrAboveMinimum(int value)
    {
        // Arrange
        var options = new DotnetJobSchedulerOptions();

        // Act
        options.MaxConcurrentJobs = value;
        options.DefaultTimeoutSeconds = value;
        options.DefaultRetryBackoffSeconds = value;
        options.QueuePollIntervalMs = value;

        // Assert
        Assert.Equal(value, options.MaxConcurrentJobs);
        Assert.Equal(value, options.DefaultTimeoutSeconds);
        Assert.Equal(value, options.DefaultRetryBackoffSeconds);
        Assert.Equal(value, options.QueuePollIntervalMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void PositiveProperties_RejectValuesBelowOne(int value)
    {
        // Arrange
        var options = new DotnetJobSchedulerOptions();

        // Act & Assert
        var maxConcurrent = Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxConcurrentJobs = value);
        Assert.Equal("MaxConcurrentJobs", maxConcurrent.ParamName);
        Assert.Equal(0, options.MaxConcurrentJobs);

        var timeout = Assert.Throws<ArgumentOutOfRangeException>(() => options.DefaultTimeoutSeconds = value);
        Assert.Equal("DefaultTimeoutSeconds", timeout.ParamName);
        Assert.Equal(0, options.DefaultTimeoutSeconds);

        var backoff = Assert.Throws<ArgumentOutOfRangeException>(() => options.DefaultRetryBackoffSeconds = value);
        Assert.Equal("DefaultRetryBackoffSeconds", backoff.ParamName);
        Assert.Equal(0, options.DefaultRetryBackoffSeconds);

        var poll = Assert.Throws<ArgumentOutOfRangeException>(() => options.QueuePollIntervalMs = value);
        Assert.Equal("QueuePollIntervalMs", poll.ParamName);
        Assert.Equal(0, options.QueuePollIntervalMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public void NonNegativeProperties_AcceptZeroAndAbove(int value)
    {
        // Arrange
        var options = new DotnetJobSchedulerOptions();

        // Act
        options.DefaultMaxRetries = value;
        options.CleanupIntervalMs = value;

        // Assert
        Assert.Equal(value, options.DefaultMaxRetries);
        Assert.Equal(value, options.CleanupIntervalMs);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void NonNegativeProperties_RejectNegativeValues(int value)
    {
        // Arrange
        var options = new DotnetJobSchedulerOptions();

        // Act & Assert
        var retries = Assert.Throws<ArgumentOutOfRangeException>(() => options.DefaultMaxRetries = value);
        Assert.Equal("DefaultMaxRetries", retries.ParamName);
        Assert.Equal(0, options.DefaultMaxRetries);

        var cleanup = Assert.Throws<ArgumentOutOfRangeException>(() => options.CleanupIntervalMs = value);
        Assert.Equal("CleanupIntervalMs", cleanup.ParamName);
        Assert.Equal(0, options.CleanupIntervalMs);
    }

    [Fact]
    public void ConnectionString_AcceptsNullOrEmpty()
    {
        // Arrange
        var options = new DotnetJobSchedulerOptions();

        // Act & Assert
        options.ConnectionString = null!;
        Assert.Null(options.ConnectionString);

        options.ConnectionString = string.Empty;
        Assert.Equal(string.Empty, options.ConnectionString);
    }
}
