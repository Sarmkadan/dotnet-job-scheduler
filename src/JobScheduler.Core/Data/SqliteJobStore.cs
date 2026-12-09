#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using Microsoft.EntityFrameworkCore;
using JobScheduler.Core.Abstractions;

namespace JobScheduler.Core.Data;

/// <summary>
/// SQLite-backed <see cref="IJobStore"/> (the default persistence used by the scheduler).
/// </summary>
public sealed class SqliteJobStore : IJobStore
{
    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteJobStore"/> class.
    /// </summary>
    /// <param name="connectionString">The SQLite connection string, e.g. <c>Data Source=scheduler.db</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is null, empty, or whitespace.</exception>
    public SqliteJobStore(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="optionsBuilder"/> is <see langword="null"/>.</exception>
    public void Configure(DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        optionsBuilder.UseSqlite(_connectionString);
    }

    /// <summary>
    /// Returns a string representation of the store. The connection string is masked to avoid leaking credentials.
    /// </summary>
    /// <returns>A masked description of the store.</returns>
    public override string ToString() => "SqliteJobStore { ConnectionString = <masked> }";
}
