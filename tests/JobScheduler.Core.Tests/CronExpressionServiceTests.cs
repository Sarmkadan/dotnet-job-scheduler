#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Xunit;
using JobScheduler.Core.Exceptions;
using JobScheduler.Core.Services;

namespace JobScheduler.Core.Tests;

/// <summary>
/// Unit tests for CronExpressionService.
/// Validates cron expression parsing, validation, and execution time calculation.
/// </summary>
public sealed class CronExpressionServiceTests
{
    private readonly CronExpressionService _service = new();

    [Fact]
    public void IsValidCronExpression_WithValidExpression_ReturnsTrue()
    {
        // Arrange
        var validCrons = new[]
        {
            "0 0 * * *",      // Daily at midnight
            "0 * * * *",      // Every hour
            "* * * * *",      // Every minute
            "0 9 * * 1-5",    // Weekdays at 9 AM
            "30 2 * * 0",     // Sunday at 2:30 AM
        };

        // Act & Assert
        foreach (var cron in validCrons)
        {
            Assert.True(_service.IsValidCronExpression(cron), $"Expression '{cron}' should be valid");
        }
    }

    [Fact]
    public void IsValidCronExpression_WithInvalidExpression_ReturnsFalse()
    {
        // Arrange
        var invalidCrons = new[]
        {
            "",
            "   ",
            "invalid",
            "60 * * * *",     // Invalid minute
            "* * * * 7",      // Invalid day of week
            "* * 32 * *"      // Invalid day of month
        };

        // Act & Assert
        foreach (var cron in invalidCrons)
        {
            Assert.False(_service.IsValidCronExpression(cron), $"Expression '{cron}' should be invalid");
        }
    }

    [Fact]
    public void ParseCronExpression_WithValidExpression_ReturnsSchedule()
    {
        // Arrange
        var validCron = "0 9 * * 1-5";

        // Act
        var schedule = _service.ParseCronExpression(validCron);

        // Assert
        Assert.NotNull(schedule);
    }

    [Fact]
    public void ParseCronExpression_WithInvalidExpression_ThrowsException()
    {
        // Arrange
        var invalidCron = "invalid cron";

        // Act & Assert
        Assert.Throws<CronExpressionException>(() => _service.ParseCronExpression(invalidCron));
    }

    [Fact]
    public void GetNextExecutionTime_ReturnsTimeInFuture()
    {
        // Arrange
        var cron = "0 0 * * *"; // Daily at midnight
        var now = DateTime.UtcNow;

        // Act
        var nextTime = _service.GetNextExecutionTime(cron, now);

        // Assert
        Assert.True(nextTime > now, "Next execution should be in the future");
        Assert.Equal(0, nextTime.Hour);
        Assert.Equal(0, nextTime.Minute);
        Assert.Equal(0, nextTime.Second);
    }

    [Fact]
    public void GetNextExecutionTimes_ReturnsMultipleTimes()
    {
        // Arrange
        var cron = "0 * * * *"; // Every hour
        var count = 5;

        // Act
        var times = _service.GetNextExecutionTimes(cron, count).ToList();

        // Assert
        Assert.Equal(count, times.Count);
        for (int i = 0; i < times.Count - 1; i++)
        {
            Assert.True(times[i] < times[i + 1], "Times should be in ascending order");
        }
    }

    [Fact]
    public void ShouldExecuteAt_WithMatchingTime_ReturnsTrue()
    {
        // Arrange
        var cron = "0 12 * * *"; // Daily at noon
        var noon = DateTime.UtcNow.Date.AddHours(12);

        // Act
        var shouldExecute = _service.ShouldExecuteAt(cron, noon);

        // Assert
        Assert.True(shouldExecute, "Should execute at noon");
    }

    [Fact]
    public void GetCronDescription_WithCommonExpression_ReturnsDescription()
    {
        // Arrange
        var cron = "0 0 * * *"; // Daily

        // Act
        var description = _service.GetCronDescription(cron);

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.NotEqual("Invalid cron expression", description);
    }

    [Fact]
    public void GetNextExecutionTime_LeapYearExpressionInNonLeapYear_FindsNextLeapYear()
    {
        // Arrange
        var cron = "0 0 29 2 *"; // Feb 29th
        var nonLeapYear = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc); // Start of a non-leap year

        // Act
        var nextLeapYearOccurrence = _service.GetNextExecutionTime(cron, nonLeapYear);

        // Assert
        Assert.Equal(new DateTime(2024, 2, 29, 0, 0, 0, DateTimeKind.Utc), nextLeapYearOccurrence);
    }

    [Fact]
    public void GetNextExecutionTime_LeapYearExpressionInLeapYear_ReturnsSameYear()
    {
        // Arrange
        var cron = "0 0 29 2 *"; // Feb 29th
        var leapYear = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Act
        var next = _service.GetNextExecutionTime(cron, leapYear);

        // Assert
        Assert.Equal(new DateTime(2024, 2, 29, 0, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void GetNextExecutionTimeInZone_ReturnsCorrectUtcTime()
    {
        // "0 9 * * *" in Eastern Standard Time (UTC-5) should return 14:00 UTC.
        var cron = "0 9 * * *";
        // Use a known EST date (no DST) to keep the test deterministic.
        var baseUtc = new DateTime(2024, 1, 10, 10, 0, 0, DateTimeKind.Utc); // 05:00 EST

        var nextUtc = _service.GetNextExecutionTimeInZone(cron, "Eastern Standard Time", baseUtc);

        // 09:00 EST on 2024-01-10 = 14:00 UTC
        Assert.Equal(new DateTime(2024, 1, 10, 14, 0, 0, DateTimeKind.Utc), nextUtc);
    }

    [Fact]
    public void GetNextExecutionTimeInZone_WithNullTimezone_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            _service.GetNextExecutionTimeInZone("0 9 * * *", null!));
    }

    [Fact]
    public void GetNextExecutionTimeInZone_WithUnknownTimezone_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            _service.GetNextExecutionTimeInZone("0 9 * * *", "Unknown/NotReal_TZ"));
    }

    // ------------------------------------------------------------------------
    // Additional tests requested in the task description
    // ------------------------------------------------------------------------

    [Fact]
    public void GetNextExecutionTime_Day31Expression_SkipsMonthsWithout31Days()
    {
        // Arrange
        var cron = "0 0 31 * *"; // At midnight on the 31st day of any month
        var start = new DateTime(2024, 4, 30, 0, 0, 0, DateTimeKind.Utc); // April has 30 days

        // Act
        var next = _service.GetNextExecutionTime(cron, start);
        var following = _service.GetNextExecutionTime(cron, next.AddSeconds(1));

        // Assert
        // First occurrence should be May 31
        Assert.Equal(new DateTime(2024, 5, 31, 0, 0, 0, DateTimeKind.Utc), next);
        // Second occurrence should skip June (30 days) and be July 31
        Assert.Equal(new DateTime(2024, 7, 31, 0, 0, 0, DateTimeKind.Utc), following);
    }

    [Fact]
    public void GetNextExecutionTimes_StepEvery15Minutes_ReturnsCorrectIntervals()
    {
        // Arrange
        var cron = "*/15 * * * *"; // Every 15 minutes
        var now = new DateTime(2024, 1, 1, 0, 7, 0, DateTimeKind.Utc); // 07 minutes past the hour

        // Act
        var times = _service.GetNextExecutionTimes(cron, 3, now).ToList();

        // Assert
        Assert.Equal(3, times.Count);
        // Expected times: 00:15, 00:30, 00:45 on the same day
        Assert.Equal(new DateTime(2024, 1, 1, 0, 15, 0, DateTimeKind.Utc), times[0]);
        Assert.Equal(new DateTime(2024, 1, 1, 0, 30, 0, DateTimeKind.Utc), times[1]);
        Assert.Equal(new DateTime(2024, 1, 1, 0, 45, 0, DateTimeKind.Utc), times[2]);
    }

    [Fact]
    public void ParseCronExpression_InvalidExpression_ThrowsCronExpressionException_WithMessage()
    {
        // Arrange
        var invalidCron = "61 * * * *"; // Invalid minute value

        // Act
        var exception = Assert.Throws<CronExpressionException>(() => _service.ParseCronExpression(invalidCron));

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(exception.Message));
        // The message should contain the invalid expression
        Assert.Contains("61 * * * *", exception.Message);
    }

    // ------------------------------------------------------------------------
    // DST transitions (IANA IDs: Europe/Berlin, America/New_York)
    // ------------------------------------------------------------------------

    /// <summary>
    /// Europe/Berlin springs forward on 2027-03-28 at 02:00 CET -> 03:00 CEST, so 02:30 local does not exist.
    /// A daily 02:30 job must skip the missing occurrence and fire the next day, and the call must terminate.
    /// </summary>
    [Fact]
    public void GetNextExecutionTimeInZone_DailyNonexistentLocalTime_SkipsToNextDay_Berlin()
    {
        // Arrange: 2027-03-27 13:00 CET, the day before the gap.
        var baseUtc = new DateTime(2027, 3, 27, 12, 0, 0, DateTimeKind.Utc);

        // Act
        var next = _service.GetNextExecutionTimeInZone("30 2 * * *", "Europe/Berlin", baseUtc);

        // Assert: 2027-03-29 02:30 CEST (UTC+2) = 00:30 UTC.
        Assert.Equal(new DateTime(2027, 3, 29, 0, 30, 0, DateTimeKind.Utc), next);
    }

    /// <summary>
    /// America/New_York springs forward on 2027-03-14 at 02:00 EST -> 03:00 EDT, so 02:30 local does not exist.
    /// A daily 02:30 job must skip the missing occurrence and fire the next day.
    /// </summary>
    [Fact]
    public void GetNextExecutionTimeInZone_DailyNonexistentLocalTime_SkipsToNextDay_NewYork()
    {
        // Arrange: 2027-03-13 08:00 EST, the day before the gap.
        var baseUtc = new DateTime(2027, 3, 13, 13, 0, 0, DateTimeKind.Utc);

        // Act
        var next = _service.GetNextExecutionTimeInZone("30 2 * * *", "America/New_York", baseUtc);

        // Assert: 2027-03-15 02:30 EDT (UTC-4) = 06:30 UTC.
        Assert.Equal(new DateTime(2027, 3, 15, 6, 30, 0, DateTimeKind.Utc), next);
    }

    /// <summary>
    /// A sub-hourly job must still resolve across a spring-forward gap. Every five minutes
    /// through the missing 02:00-03:00 hour yields no valid local occurrence, so the next one is 03:00 CEST.
    /// </summary>
    [Fact]
    public void GetNextExecutionTimeInZone_FiveMinuteJobAcrossSpringForwardGap_ReturnsFirstValidInstant_Berlin()
    {
        // Arrange: 2027-03-28 01:55 CET (00:55 UTC), the last valid instant before the gap.
        var baseUtc = new DateTime(2027, 3, 28, 0, 55, 0, DateTimeKind.Utc);

        // Act
        var next = _service.GetNextExecutionTimeInZone("*/5 * * * *", "Europe/Berlin", baseUtc);

        // Assert: 02:00-02:55 local do not exist; the next valid instant is 03:00 CEST (01:00 UTC).
        Assert.Equal(new DateTime(2027, 3, 28, 1, 0, 0, DateTimeKind.Utc), next);
    }

    /// <summary>
    /// Europe/Berlin falls back on 2027-10-31 at 03:00 CEST -> 02:00 CET, so 02:30 local happens twice.
    /// Chaining from the previous result must fire the job once for that wall-clock time, not again.
    /// </summary>
    [Fact]
    public void GetNextExecutionTimeInZone_DailyAmbiguousLocalTime_FiresOncePerDay_Berlin()
    {
        // Arrange
        var baseUtc = new DateTime(2027, 10, 30, 12, 0, 0, DateTimeKind.Utc);

        // Act
        var first = _service.GetNextExecutionTimeInZone("30 2 * * *", "Europe/Berlin", baseUtc);
        var second = _service.GetNextExecutionTimeInZone("30 2 * * *", "Europe/Berlin", first);

        // Assert: one firing on 2027-10-31, then the next firing is 2027-11-01 02:30 CET = 01:30 UTC.
        Assert.Equal(new DateTime(2027, 10, 31, 1, 30, 0, DateTimeKind.Utc), first);
        Assert.Equal(new DateTime(2027, 11, 1, 1, 30, 0, DateTimeKind.Utc), second);
    }

    /// <summary>
    /// America/New_York falls back on 2027-11-07 at 02:00 EDT -> 01:00 EST, so 01:30 local happens twice.
    /// Chaining must fire once on that date and move on to the next day.
    /// </summary>
    [Fact]
    public void GetNextExecutionTimeInZone_DailyAmbiguousLocalTime_FiresOncePerDay_NewYork()
    {
        // Arrange
        var baseUtc = new DateTime(2027, 11, 6, 12, 0, 0, DateTimeKind.Utc);

        // Act
        var first = _service.GetNextExecutionTimeInZone("30 1 * * *", "America/New_York", baseUtc);
        var second = _service.GetNextExecutionTimeInZone("30 1 * * *", "America/New_York", first);

        // Assert: 01:30 EST (UTC-5) = 06:30 UTC on 2027-11-07, then 2027-11-08 01:30 EST = 06:30 UTC.
        Assert.Equal(new DateTime(2027, 11, 7, 6, 30, 0, DateTimeKind.Utc), first);
        Assert.Equal(new DateTime(2027, 11, 8, 6, 30, 0, DateTimeKind.Utc), second);
    }

    /// <summary>
    /// An hourly job chained across the Europe/Berlin spring-forward and fall-back transitions must
    /// produce strictly increasing UTC instants with no duplicates.
    /// </summary>
    [Theory]
    [InlineData("2027-03-27T12:00:00Z", 72)]
    [InlineData("2027-10-30T12:00:00Z", 72)]
    public void GetNextExecutionTimeInZone_HourlyAcrossTransitions_IsStrictlyIncreasing_Berlin(string baseUtcText, int steps)
    {
        // Arrange
        var cursor = DateTime.Parse(baseUtcText, null, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        var seen = new List<DateTime>();

        // Act
        for (int i = 0; i < steps; i++)
        {
            cursor = _service.GetNextExecutionTimeInZone("0 * * * *", "Europe/Berlin", cursor);
            seen.Add(cursor);
        }

        // Assert
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.All(seen, t => Assert.Equal(DateTimeKind.Utc, t.Kind));
        for (int i = 1; i < seen.Count; i++)
        {
            Assert.True(seen[i] > seen[i - 1], $"{seen[i]:O} should be after {seen[i - 1]:O}");
        }
    }

    /// <summary>
    /// An hourly job chained across the America/New_York spring-forward and fall-back transitions must
    /// produce strictly increasing UTC instants with no duplicates.
    /// </summary>
    [Theory]
    [InlineData("2027-03-13T12:00:00Z", 72)]
    [InlineData("2027-11-06T12:00:00Z", 72)]
    public void GetNextExecutionTimeInZone_HourlyAcrossTransitions_IsStrictlyIncreasing_NewYork(string baseUtcText, int steps)
    {
        // Arrange
        var cursor = DateTime.Parse(baseUtcText, null, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        var seen = new List<DateTime>();

        // Act
        for (int i = 0; i < steps; i++)
        {
            cursor = _service.GetNextExecutionTimeInZone("0 * * * *", "America/New_York", cursor);
            seen.Add(cursor);
        }

        // Assert
        Assert.Equal(seen.Count, seen.Distinct().Count());
        for (int i = 1; i < seen.Count; i++)
        {
            Assert.True(seen[i] > seen[i - 1], $"{seen[i]:O} should be after {seen[i - 1]:O}");
        }
    }

    // ------------------------------------------------------------------------
    // Timezone ID resolution
    // ------------------------------------------------------------------------

    /// <summary>
    /// An unknown timezone ID must be rejected with an ArgumentException that names the parameter.
    /// </summary>
    [Fact]
    public void GetNextExecutionTimeInZone_UnknownIanaId_ThrowsArgumentExceptionNamingParameter()
    {
        // Act
        var ex = Assert.Throws<ArgumentException>(() =>
            _service.GetNextExecutionTimeInZone("0 9 * * *", "Mars/Olympus_Mons"));

        // Assert
        Assert.Equal("timezoneId", ex.ParamName);
    }

    /// <summary>
    /// A Windows timezone ID must resolve on Linux and give the same instants as its IANA equivalent.
    /// </summary>
    [Fact]
    public void GetNextExecutionTimeInZone_WindowsId_ResolvesToSameInstantAsIana()
    {
        // Arrange
        var baseUtc = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        // Act
        var windows = _service.GetNextExecutionTimeInZone("0 9 * * *", "W. Europe Standard Time", baseUtc);
        var iana = _service.GetNextExecutionTimeInZone("0 9 * * *", "Europe/Berlin", baseUtc);

        // Assert: 09:00 CEST (UTC+2) on 2027-06-01 = 07:00 UTC.
        Assert.Equal(new DateTime(2027, 6, 1, 7, 0, 0, DateTimeKind.Utc), windows);
        Assert.Equal(iana, windows);
    }
}
