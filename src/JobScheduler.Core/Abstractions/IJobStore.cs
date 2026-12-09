#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using Microsoft.EntityFrameworkCore;

namespace JobScheduler.Core.Abstractions;

/// <summary>
/// Describes where scheduler state (jobs, executions, leases) is persisted.
/// WHY: The persistence backend is chosen once at composition time; the store only
/// contributes its EF Core provider configuration, so the rest of the pipeline stays unchanged.
/// </summary>
public interface IJobStore
{
    /// <summary>
    /// Applies the store's EF Core provider configuration to the scheduler's database context options.
    /// </summary>
    /// <param name="optionsBuilder">The <see cref="DbContextOptionsBuilder"/> for <c>JobSchedulerContext</c>.</param>
    void Configure(DbContextOptionsBuilder optionsBuilder);
}
