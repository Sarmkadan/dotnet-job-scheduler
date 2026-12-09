#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace DotnetJobScheduler.Tests;

/// <summary>
/// One log record captured by <see cref="TestLogger{T}"/>, with its structured properties
/// and the scopes that were active when it was written.
/// </summary>
/// <param name="Level">Severity the record was written with.</param>
/// <param name="EventId">Event id supplied by the call site.</param>
/// <param name="Message">The rendered message text.</param>
/// <param name="Exception">The exception attached to the record, if any.</param>
/// <param name="Properties">Structured template values (for example JobId, Attempt, DurationMs).</param>
/// <param name="Scopes">Scope property bags active at write time, outermost first.</param>
public sealed record CapturedLogEntry(
    LogLevel Level,
    EventId EventId,
    string Message,
    Exception? Exception,
    IReadOnlyDictionary<string, object?> Properties,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Scopes)
{
    /// <summary>
    /// Returns the value of a structured property or scope property, searching the record's own
    /// properties first and then the active scopes from innermost to outermost.
    /// </summary>
    /// <param name="name">Property name, case-sensitive.</param>
    /// <returns>The value, or <c>null</c> when the name is not present.</returns>
    public object? GetProperty(string name)
    {
        if (Properties.TryGetValue(name, out var value))
            return value;

        for (var i = Scopes.Count - 1; i >= 0; i--)
        {
            if (Scopes[i].TryGetValue(name, out var scopeValue))
                return scopeValue;
        }

        return null;
    }
}

/// <summary>
/// In-memory <see cref="ILogger{T}"/> for asserting on structured log events in tests.
/// Records every write together with its structured properties and the active scopes,
/// so tests can check both the message and the properties a production sink would receive.
/// </summary>
/// <typeparam name="T">Category type, as with <see cref="ILogger{T}"/>.</typeparam>
public sealed class TestLogger<T> : ILogger<T>
{
    private readonly object _gate = new();
    private readonly List<CapturedLogEntry> _entries = new();
    private readonly AsyncLocal<ImmutableList<IReadOnlyDictionary<string, object?>>?> _scopes = new();

    /// <summary>Snapshot of every record written so far, in write order.</summary>
    public IReadOnlyList<CapturedLogEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToList();
            }
        }
    }

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        var properties = ToProperties(state);
        var previous = _scopes.Value ?? ImmutableList<IReadOnlyDictionary<string, object?>>.Empty;
        _scopes.Value = previous.Add(properties);
        return new ScopeHandle(() => _scopes.Value = previous);
    }

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
            return;

        var entry = new CapturedLogEntry(
            logLevel,
            eventId,
            formatter(state, exception),
            exception,
            ToProperties(state),
            (_scopes.Value ?? ImmutableList<IReadOnlyDictionary<string, object?>>.Empty).ToList());

        lock (_gate)
        {
            _entries.Add(entry);
        }
    }

    /// <summary>
    /// Converts a log state or scope state into a property bag. Template values come through as
    /// <c>IEnumerable&lt;KeyValuePair&gt;</c>; any other scope state is stored under its type name.
    /// </summary>
    private static IReadOnlyDictionary<string, object?> ToProperties<TState>(TState state)
    {
        var properties = new Dictionary<string, object?>();

        if (state is IEnumerable pairs)
        {
            foreach (var item in pairs)
            {
                if (item is KeyValuePair<string, object?> pair && pair.Key != "{OriginalFormat}")
                    properties[pair.Key] = pair.Value;
                else if (item is KeyValuePair<string, object> scopePair && scopePair.Key != "{OriginalFormat}")
                    properties[scopePair.Key] = scopePair.Value;
            }
        }
        else if (state is not null)
        {
            properties["Scope"] = state;
        }

        return properties;
    }

    private sealed class ScopeHandle : IDisposable
    {
        private readonly Action _onDispose;
        private bool _disposed;

        public ScopeHandle(Action onDispose) => _onDispose = onDispose;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _onDispose();
        }
    }
}
