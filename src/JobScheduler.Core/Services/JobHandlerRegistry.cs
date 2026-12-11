#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;

namespace JobScheduler.Core.Services;

/// <summary>
/// Allowlist of job handler types. A job's <c>HandlerType</c> is resolved against this registry before any
/// reflection, and registered handlers are created from the dependency injection container.
/// </summary>
public sealed class JobHandlerRegistry
{
    private readonly Dictionary<string, Type> _handlersByName = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates an empty registry.
    /// </summary>
    /// <param name="allowUnregisteredHandlerTypes">
    /// <see langword="true"/> to keep resolving unregistered handler types by reflection (with a warning);
    /// <see langword="false"/> to run and accept only registered handler types.
    /// </param>
    public JobHandlerRegistry(bool allowUnregisteredHandlerTypes = true)
    {
        AllowUnregisteredHandlerTypes = allowUnregisteredHandlerTypes;
    }

    /// <summary>
    /// Gets a value indicating whether handler types that are not registered may still run by reflection.
    /// </summary>
    public bool AllowUnregisteredHandlerTypes { get; }

    /// <summary>
    /// Registers a handler type under <paramref name="name"/>, or under its full name when <paramref name="name"/> is <see langword="null"/>.
    /// The assembly-qualified name is always accepted as an alias. Registering the same type under the same name again has no effect.
    /// </summary>
    /// <param name="handlerType">A concrete class implementing <see cref="IJobHandler"/>.</param>
    /// <param name="name">The name jobs use in <c>HandlerType</c>, or <see langword="null"/> for the full type name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handlerType"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="handlerType"/> is abstract, an interface, or not an <see cref="IJobHandler"/>; or <paramref name="name"/> is empty or whitespace.
    /// </exception>
    /// <exception cref="InvalidOperationException">The name is already registered to a different type.</exception>
    public void Register(Type handlerType, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(handlerType);

        if (handlerType.IsAbstract || handlerType.IsInterface || !typeof(IJobHandler).IsAssignableFrom(handlerType))
        {
            throw new ArgumentException($"Handler type must be a concrete class implementing {nameof(IJobHandler)}.", nameof(handlerType));
        }

        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
        }

        var primaryName = name ?? handlerType.FullName
            ?? throw new ArgumentException("Handler type has no full name; pass an explicit name.", nameof(name));

        AddName(primaryName, handlerType);

        if (handlerType.AssemblyQualifiedName is { } assemblyQualifiedName)
        {
            AddName(assemblyQualifiedName, handlerType);
        }
    }

    /// <summary>
    /// Finds the registered handler type for a job's <c>HandlerType</c> value.
    /// </summary>
    /// <param name="handlerTypeName">The registered name or assembly-qualified name to look up.</param>
    /// <returns>The registered type, or <see langword="null"/> when the name is not registered.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handlerTypeName"/> is <see langword="null"/>.</exception>
    public Type? Resolve(string handlerTypeName)
    {
        ArgumentNullException.ThrowIfNull(handlerTypeName);

        return _handlersByName.TryGetValue(handlerTypeName, out var handlerType) ? handlerType : null;
    }

    private void AddName(string name, Type handlerType)
    {
        if (_handlersByName.TryGetValue(name, out var existing))
        {
            if (existing == handlerType)
            {
                return;
            }

            throw new InvalidOperationException($"Handler name '{name}' is already registered to {existing.FullName}.");
        }

        _handlersByName[name] = handlerType;
    }
}
