#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.ObjectPool;

namespace JobScheduler.Core.Utilities;

/// <summary>
/// Utility class for safe parsing and type conversion operations.
/// Provides consistent error handling and default value support across the scheduler.
/// WHY: Centralizes parsing logic to prevent data type mismatch issues and inconsistent conversions.
/// </summary>
public static class ParseUtility
{
    /// <summary>
    /// The number of bytes in a kilobyte.
    /// </summary>
    private const int BytesPerKilobyte = 1024;

    /// <summary>
    /// The number of milliseconds in a second.
    /// </summary>
    private const int MillisecondsPerSecond = 1000;

    /// <summary>
    /// The number of seconds in a minute.
    /// </summary>
    private const int SecondsPerMinute = 60;

    /// <summary>
    /// The number of minutes in an hour.
    /// </summary>
    private const int MinutesPerHour = 60;

    // Reuse options instance — constructing JsonSerializerOptions per call is expensive
    // because it triggers internal reflection metadata caching on every construction.
    private static readonly JsonSerializerOptions _defaultJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    // FrozenDictionary gives O(1) case-insensitive lookup with no per-call allocation,
    // replacing the previous switch that required ToLowerInvariant() on every call.
    private static readonly FrozenDictionary<string, int> _priorityMap =
        new Dictionary<string, int>
        {
            ["critical"] = 4, ["high"] = 3, ["normal"] = 2, ["medium"] = 2, ["low"] = 1,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Pool StringBuilder instances to avoid repeated heap allocations during bulk CSV parsing.
    private static readonly ObjectPool<StringBuilder> _sbPool =
        new DefaultObjectPoolProvider().Create(new StringBuilderPooledObjectPolicy());

    /// <summary>
    /// Safely parses integer from string with default fallback.
    /// Returns defaultValue if parsing fails or input is null/empty.
    /// </summary>
    public static int ParseInt(string? value, int defaultValue = 0)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : defaultValue;
    }

    /// <summary>
    /// Safely parses long from string with default fallback.
    /// </summary>
    public static long ParseLong(string? value, long defaultValue = 0)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : defaultValue;
    }

    /// <summary>
    /// Safely parses double from string with default fallback.
    /// Uses invariant culture to handle both decimal points and commas.
    /// </summary>
    public static double ParseDouble(string? value, double defaultValue = 0.0)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            ? result
            : defaultValue;
    }

    /// <summary>
    /// Safely parses boolean from string with default fallback.
    /// Recognizes: true/false, yes/no, 1/0, on/off (case-insensitive).
    /// </summary>
    public static bool ParseBool(string? value, bool defaultValue = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        return value.Trim().ToLowerInvariant() switch
        {
            "true" or "yes" or "1" or "on" => true,
            "false" or "no" or "0" or "off" => false,
            _ => defaultValue
        };
    }

    /// <summary>
    /// Safely parses DateTime from string using invariant culture.
    /// Returns defaultValue if parsing fails.
    /// </summary>
    public static DateTime ParseDateTime(string? value, DateTime? defaultValue = null)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue ?? DateTime.MinValue;

        if (DateTime.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var result))
            return result;

        return defaultValue ?? DateTime.MinValue;
    }

    /// <summary>
    /// Safely parses Guid from string.
    /// Returns Guid.Empty if parsing fails.
    /// </summary>
    public static Guid ParseGuid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Guid.Empty;

        return Guid.TryParse(value, out var result) ? result : Guid.Empty;
    }

    /// <summary>
    /// Safely parses enum from string with fallback to default value.
    /// Case-insensitive and handles numeric values.
    /// </summary>
    public static T ParseEnum<T>(string? value, T defaultValue) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        if (Enum.TryParse<T>(value, ignoreCase: true, out var result))
            return result;

        // Try parsing by numeric value
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numValue) && Enum.IsDefined(typeof(T), numValue))
            return (T)Enum.ToObject(typeof(T), numValue);

        return defaultValue;
    }

    /// <summary>
    /// Safely parses JSON string into typed object.
    /// Returns null if JSON is invalid or deserialization fails.
    /// </summary>
    public static T? ParseJson<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json, _defaultJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Safely parses TimeSpan from string.
    /// Supports formats: HH:MM:SS, MM:SS, and total seconds.
    /// </summary>
    public static TimeSpan ParseTimeSpan(string? value, TimeSpan? defaultValue = null)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue ?? TimeSpan.Zero;

        // Try standard TimeSpan format
        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var result))
            return result;

        // Try parsing as total seconds
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return TimeSpan.FromSeconds(seconds);

        return defaultValue ?? TimeSpan.Zero;
    }

    /// <summary>
    /// Parses priority string to numeric priority level (1-4).
    /// Used for job scheduling and queue ordering.
    /// </summary>
    public static int ParsePriority(string? priority)
    {
        if (string.IsNullOrWhiteSpace(priority))
            return 2;

        return _priorityMap.TryGetValue(priority, out var level) ? level : ParseInt(priority, 2);
    }

    /// <summary>
    /// Formats bytes as human-readable file size (B, KB, MB, GB, TB).
    /// </summary>
    public static string FormatFileSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        double len = bytes;
        int order = 0;

        while (len >= BytesPerKilobyte && order < sizes.Length - 1)
        {
            order++;
            len = len / BytesPerKilobyte;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{len:F2} {sizes[order]}");
    }

    /// <summary>
    /// Formats milliseconds as human-readable duration (ms, s, m, h).
    /// </summary>
    public static string FormatDuration(long milliseconds)
    {
        if (milliseconds < MillisecondsPerSecond)
            return $"{milliseconds}ms";

        var seconds = milliseconds / MillisecondsPerSecond;
        if (seconds < SecondsPerMinute)
            return $"{seconds}s";

        var minutes = seconds / SecondsPerMinute;
        if (minutes < MinutesPerHour)
            return $"{minutes}m {seconds % SecondsPerMinute}s";

        var hours = minutes / MinutesPerHour;
        return $"{hours}h {minutes % MinutesPerHour}m";
    }

    /// <summary>
    /// Formats percentage value with specified decimal places.
    /// </summary>
    public static string FormatPercentage(double value, int decimals = 2)
    {
        return value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>
    /// Parses CSV line handling quoted fields with commas.
    /// Returns list of values with quotes removed and escapes unescaped.
    /// </summary>
    public static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var current = _sbPool.Get();
        var inQuotes = false;

        try
        {
            foreach (var c in line)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (c == ',' && !inQuotes)
                {
                    result.Add(current.ToString().Trim());
                    current.Clear();
                }
                else
                {
                    current.Append(c);
                }
            }

            result.Add(current.ToString().Trim());
        }
        finally
        {
            _sbPool.Return(current);
        }

        return result;
    }

    /// <summary>
    /// Escapes CSV field for safe writing.
    /// Adds quotes if field contains commas, quotes, or newlines.
    /// </summary>
    public static string EscapeCsvField(string field)
    {
        if (string.IsNullOrEmpty(field))
            return string.Empty;

        var span = field.AsSpan();
        if (span.IndexOfAny(',', '"', '\n') < 0)
            return field;

        // Single StringBuilder pass avoids the intermediate string from Replace + interpolation.
        var sb = new StringBuilder(field.Length + 8);
        sb.Append('"');
        foreach (char c in span)
        {
            if (c == '"') sb.Append('"'); // double-quote escaping
            sb.Append(c);
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// Safely parses enum from string with fallback to default value.
    /// Case-insensitive and handles numeric values.
    /// </summary>
    public static bool TryParseEnumIgnoreCase<TEnum>(string? value, out TEnum result) where TEnum : struct, Enum
    {
        result = default;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsedResult))
        {
            result = parsedResult;
            return true;
        }

        // Try parsing by numeric value
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numValue) && Enum.IsDefined(typeof(TEnum), numValue))
        {
            result = (TEnum)Enum.ToObject(typeof(TEnum), numValue);
            return true;
        }

        return false;
    }
}
