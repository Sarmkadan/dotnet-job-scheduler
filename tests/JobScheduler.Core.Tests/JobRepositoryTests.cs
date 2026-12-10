#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JobScheduler.Core.Constants;
using JobScheduler.Core.Data;
using JobScheduler.Core.Data.Repositories;
using JobScheduler.Core.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace JobScheduler.Core.Tests;

/// <summary>
/// Unit tests for the <see cref="JobRepository"/> implementation.
/// Uses a Sqlite in-memory connection so the repository exercises a real
/// EF Core provider instead of a mocked DbSet.
/// </summary>
public sealed class JobRepositoryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly JobSchedulerContext _context;
    private readonly JobRepository _repository;

    public JobRepositoryTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<JobSchedulerContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new JobSchedulerContext(options);
        _context.Database.EnsureCreated();

        _repository = new JobRepository(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private static Job CreateJob(string name = "test-job") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        CronExpression = "* * * * *",
        HandlerType = "SampleHandler"
    };

    [Fact]
    public void Constructor_NullContext_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new JobRepository(null!));
    }

    [Fact]
    public async Task GetByNameAsync_NullName_ThrowsArgumentNullException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await _repository.GetByNameAsync(null!));
    }

    [Fact]
    public async Task GetByNameAsync_EmptyString_DoesNotThrow()
    {
        // Act
        var result = await _repository.GetByNameAsync(string.Empty);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task GetByNameAsync_ExistingJob_ReturnsJob()
    {
        // Arrange
        var job = CreateJob("existing-job");
        await _repository.AddAsync(job);
        await _repository.SaveChangesAsync();

        // Act
        var result = await _repository.GetByNameAsync("existing-job");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(job.Id, result!.Id);
        Assert.Equal(job.Name, result.Name);
    }

    [Fact]
    public async Task GetByNameAsync_NonExistingJob_ReturnsNull()
    {
        // Act
        var result = await _repository.GetByNameAsync("non-existing-job");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task AddScheduleHistoryAsync_NullHistory_ThrowsArgumentNullException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await _repository.AddScheduleHistoryAsync(null!));
    }

    [Fact]
    public async Task AddScheduleHistoryAsync_ValidHistory_AddsToContext()
    {
        // Arrange
        var job = CreateJob("job-with-history");
        await _repository.AddAsync(job);
        await _repository.SaveChangesAsync();

        var history = new JobScheduleHistory
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            PropertyName = "CronExpression",
            OldValue = "* * * * *",
            NewValue = "0 * * * *",
            ChangedAt = DateTime.UtcNow
        };

        // Act
        await _repository.AddScheduleHistoryAsync(history);
        await _repository.SaveChangesAsync();

        // Assert
        var saved = await _context.JobScheduleHistories.FindAsync(history.Id);
        Assert.NotNull(saved);
        Assert.Equal(job.Id, saved!.JobId);
    }
}
