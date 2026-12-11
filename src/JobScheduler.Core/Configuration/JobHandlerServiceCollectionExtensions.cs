#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using JobScheduler.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobScheduler.Core.Configuration;

/// <summary>
/// Adds job handler registration to the service collection.
/// </summary>
public static class JobHandlerServiceCollectionExtensions
{
    /// <summary>
    /// Registers a job handler in the dependency injection container and adds it to the handler allowlist
    /// that <c>JobExecutorService</c> consults when a job names a handler type. Each execution creates the handler
    /// from a fresh scope, so its constructor can take injected services. Call <c>AddJobScheduler</c> as well.
    /// </summary>
    /// <typeparam name="THandler">A concrete class implementing <see cref="IJobHandler"/>.</typeparam>
    /// <param name="services">The <see cref="IServiceCollection"/> to add the handler to.</param>
    /// <param name="name">
    /// The name jobs use in <c>HandlerType</c>. <see langword="null"/> uses the full type name.
    /// The assembly-qualified name is accepted in either case.
    /// </param>
    /// <returns>The <see cref="IServiceCollection"/> so that additional calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace, or <typeparamref name="THandler"/> is abstract.</exception>
    public static IServiceCollection AddJobHandler<THandler>(this IServiceCollection services, string? name = null)
        where THandler : class, IJobHandler
    {
        ArgumentNullException.ThrowIfNull(services);

        if (typeof(THandler).IsAbstract)
        {
            throw new ArgumentException($"Job handler '{typeof(THandler).Name}' must be a concrete class.", nameof(THandler));
        }

        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
        }

        services.TryAddTransient<THandler>();
        services.AddSingleton(new JobHandlerRegistration(typeof(THandler), name));

        return services;
    }
}

/// <summary>
/// One <c>AddJobHandler</c> call, collected by <c>AddJobScheduler</c> into the <see cref="JobHandlerRegistry"/>.
/// </summary>
/// <param name="HandlerType">The handler type to allow.</param>
/// <param name="Name">The name jobs use for the handler, or <see langword="null"/> for the full type name.</param>
internal sealed record JobHandlerRegistration(Type HandlerType, string? Name);
