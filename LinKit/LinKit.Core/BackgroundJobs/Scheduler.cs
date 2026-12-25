using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace LinKit.Core.BackgroundJobs;

/// <summary>
/// Computes how long the background-job manager should wait before the next run of a job.
/// Calculations are time-zone aware: the configured local schedule is converted to UTC, and daylight-saving gaps and
/// overlaps are resolved deterministically.
/// </summary>
public static class Scheduler
{
    private static readonly TimeSpan DefaultErrorDelay = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Smallest delay the scheduler will return. A zero or negative interval is rejected instead of turning the
    /// runner loop into a CPU spin.
    /// </summary>
    private static readonly TimeSpan MinimumDelay = TimeSpan.FromMilliseconds(100);

    private static readonly ConcurrentDictionary<string, TimeZoneInfo> _tzCache = new();

    /// <summary>
    /// Formats accepted for <see cref="JobConfig.TimeOfDay"/>. Parsing is culture invariant on purpose: the same
    /// configuration must produce the same schedule on every machine, regardless of the server locale.
    /// </summary>
    private static readonly string[] TimeOfDayFormats = ["HH:mm:ss", "H:mm:ss", "HH:mm", "H:mm"];

    /// <summary>
    /// Returns the delay to wait before the next execution of <paramref name="config"/>.
    /// </summary>
    /// <param name="config">Job whose schedule is evaluated.</param>
    /// <param name="logger">Optional logger that receives a warning when the configuration cannot be evaluated.</param>
    /// <returns>
    /// A non-negative delay. When the configuration cannot be evaluated (for example an unparsable
    /// <see cref="JobConfig.TimeOfDay"/>), a five-minute retry delay is returned instead of throwing, so a single bad
    /// job never stops the manager.
    /// </returns>
    public static TimeSpan GetNextDelay(JobConfig config, ILogger? logger = null) =>
        GetNextDelay(config, DateTime.UtcNow, logger);

    internal static TimeSpan GetNextDelay(
        JobConfig config,
        DateTime nowUtc,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(config);

        try
        {
            var delay = config.ScheduleType switch
            {
                ScheduleType.Daily => GetNextDailyDelay(config, nowUtc, logger),
                ScheduleType.Weekly => GetNextWeeklyDelay(config, nowUtc, logger),
                ScheduleType.Monthly => GetNextMonthlyDelay(config, nowUtc, logger),
                _ => GetIntervalDelay(config, logger),
            };

            if (delay < MinimumDelay)
            {
                logger?.LogWarning(
                    "Job [{Job}] produced a delay of {Delay}. Clamping to {MinimumDelay} to avoid a busy loop.",
                    config.Name,
                    delay,
                    MinimumDelay
                );
                return MinimumDelay;
            }

            return delay;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger?.LogError(
                ex,
                "Could not evaluate the schedule of job [{Job}]; retrying in {Delay}.",
                config.Name,
                DefaultErrorDelay
            );
            return DefaultErrorDelay;
        }
    }

    private static TimeSpan GetIntervalDelay(JobConfig config, ILogger? logger)
    {
        if (double.IsNaN(config.TimeIntervalSeconds) || config.TimeIntervalSeconds <= 0)
        {
            logger?.LogWarning(
                "Job [{Job}] has an interval of {Seconds} seconds. A positive interval is required; retrying in {Delay}.",
                config.Name,
                config.TimeIntervalSeconds,
                DefaultErrorDelay
            );
            return DefaultErrorDelay;
        }

        // Clamp absurdly large intervals so TimeSpan.FromSeconds cannot overflow.
        double seconds = Math.Min(config.TimeIntervalSeconds, TimeSpan.MaxValue.TotalSeconds / 2);
        return TimeSpan.FromSeconds(seconds);
    }

    private static bool TryParseTimeOfDay(
        string? value,
        JobConfig config,
        ILogger? logger,
        out TimeSpan timeOfDay
    )
    {
        if (
            !string.IsNullOrWhiteSpace(value)
            && TimeOnly.TryParseExact(
                value.Trim(),
                TimeOfDayFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed
            )
        )
        {
            timeOfDay = parsed.ToTimeSpan();
            return true;
        }

        logger?.LogWarning(
            "Job [{Job}] has an invalid TimeOfDay value '{TimeOfDay}'. Expected one of: {Formats}.",
            config.Name,
            value,
            string.Join(", ", TimeOfDayFormats)
        );
        timeOfDay = default;
        return false;
    }

    #region TimeZone

    private static TimeZoneInfo ResolveTimeZone(JobConfig config, ILogger? logger)
    {
        if (!string.IsNullOrWhiteSpace(config.TimeZoneId))
        {
            return _tzCache.GetOrAdd(
                config.TimeZoneId,
                id =>
                {
                    try
                    {
                        return TimeZoneInfo.FindSystemTimeZoneById(id);
                    }
                    catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
                    {
                        logger?.LogWarning(
                            ex,
                            "Job [{Job}] refers to unknown time zone '{TimeZoneId}'. Falling back to UTC.",
                            config.Name,
                            id
                        );
                        return TimeZoneInfo.Utc;
                    }
                }
            );
        }

        if (config.UtcOffsetHours is double offsetHours)
        {
            if (
                !double.IsNaN(offsetHours)
                && !double.IsInfinity(offsetHours)
                && offsetHours >= -14
                && offsetHours <= 14
            )
            {
                // TimeZoneInfo.CreateCustomTimeZone requires whole-minute offsets.
                var totalMinutes = (int)Math.Round(offsetHours * 60, MidpointRounding.AwayFromZero);
                var offset = TimeSpan.FromMinutes(totalMinutes);
                if (offset >= TimeSpan.FromHours(-14) && offset <= TimeSpan.FromHours(14))
                {
                    var key = $"UTC{FormatOffset(offset)}";

                    return _tzCache.GetOrAdd(
                        key,
                        _ =>
                            TimeZoneInfo.CreateCustomTimeZone(
                                id: key,
                                baseUtcOffset: offset,
                                displayName: key,
                                standardDisplayName: key
                            )
                    );
                }
            }

            logger?.LogWarning(
                "Job [{Job}] has an out-of-range UtcOffsetHours value {Offset}. Valid range is -14 to +14; using UTC.",
                config.Name,
                offsetHours
            );
        }

        return TimeZoneInfo.Utc;
    }

    private static string FormatOffset(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        return $"{sign}{abs:hh\\:mm}";
    }

    private static DateTime SafeConvertToUtc(DateTime localTime, TimeZoneInfo tz, DateTime nowUtc)
    {
        // DST invalid time (spring forward). Walk forward in bounded steps instead of assuming a one-hour gap:
        // some zones skip 30 minutes and a gap can start at midnight.
        var guard = 0;
        while (tz.IsInvalidTime(localTime) && guard++ < 96)
        {
            localTime = localTime.AddMinutes(15);
        }

        // Ambiguous local time (daylight saving fall-back): pick the earlier offset (first pass) when it is still in
        // the future; if the first pass already elapsed (we are now inside the second pass), pick the later offset so
        // nextUtc never falls behind nowUtc and triggers a 100ms busy loop.
        if (tz.IsAmbiguousTime(localTime))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(localTime);
            var firstPassUtc = new DateTimeOffset(localTime, offsets.Max()).UtcDateTime;
            if (firstPassUtc > nowUtc)
                return firstPassUtc;

            return new DateTimeOffset(localTime, offsets.Min()).UtcDateTime;
        }

        return TimeZoneInfo.ConvertTimeToUtc(localTime, tz);
    }

    #endregion

    #region Daily

    private static TimeSpan GetNextDailyDelay(JobConfig config, DateTime nowUtc, ILogger? logger)
    {
        if (!TryParseTimeOfDay(config.TimeOfDay, config, logger, out var timeOfDay))
            return DefaultErrorDelay;

        var tz = ResolveTimeZone(config, logger);

        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);

        var scheduledToday = nowLocal.Date + timeOfDay;

        var nextLocal = nowLocal >= scheduledToday ? scheduledToday.AddDays(1) : scheduledToday;

        var nextUtc = SafeConvertToUtc(nextLocal, tz, nowUtc);
        if (nextUtc <= nowUtc)
            nextUtc = SafeConvertToUtc(nextLocal.AddDays(1), tz, nowUtc);

        return nextUtc - nowUtc;
    }

    #endregion

    #region Weekly

    private static TimeSpan GetNextWeeklyDelay(JobConfig config, DateTime nowUtc, ILogger? logger)
    {
        if (!TryParseTimeOfDay(config.TimeOfDay, config, logger, out var timeOfDay) || config.DayOfWeek is null)
            return DefaultErrorDelay;

        var tz = ResolveTimeZone(config, logger);

        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);

        int current = (int)nowLocal.DayOfWeek;
        int target = (int)config.DayOfWeek.Value;

        int daysToAdd = (target - current + 7) % 7;

        var scheduledToday = nowLocal.Date + timeOfDay;

        if (daysToAdd == 0 && nowLocal >= scheduledToday)
        {
            daysToAdd = 7;
        }

        var nextLocal = nowLocal.Date.AddDays(daysToAdd) + timeOfDay;

        var nextUtc = SafeConvertToUtc(nextLocal, tz, nowUtc);
        if (nextUtc <= nowUtc)
            nextUtc = SafeConvertToUtc(nextLocal.AddDays(7), tz, nowUtc);

        return nextUtc - nowUtc;
    }

    #endregion

    #region Monthly

    private static TimeSpan GetNextMonthlyDelay(JobConfig config, DateTime nowUtc, ILogger? logger)
    {
        if (
            !TryParseTimeOfDay(config.TimeOfDay, config, logger, out var timeOfDay)
            || config.DayOfMonth is null
        )
            return DefaultErrorDelay;

        var tz = ResolveTimeZone(config, logger);

        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);

        var nextLocal = GetNextMonthlyOccurrence(
            nowLocal.Year,
            nowLocal.Month,
            config.DayOfMonth.Value,
            timeOfDay
        );

        if (nowLocal >= nextLocal)
        {
            var nextMonth = nowLocal.AddMonths(1);

            nextLocal = GetNextMonthlyOccurrence(
                nextMonth.Year,
                nextMonth.Month,
                config.DayOfMonth.Value,
                timeOfDay
            );
        }

        var nextUtc = SafeConvertToUtc(nextLocal, tz, nowUtc);
        if (nextUtc <= nowUtc)
        {
            var nextMonth = nextLocal.AddMonths(1);
            nextLocal = GetNextMonthlyOccurrence(
                nextMonth.Year,
                nextMonth.Month,
                config.DayOfMonth.Value,
                timeOfDay
            );
            nextUtc = SafeConvertToUtc(nextLocal, tz, nowUtc);
        }

        return nextUtc - nowUtc;
    }

    private static DateTime GetNextMonthlyOccurrence(
        int year,
        int month,
        int dayOfMonth,
        TimeSpan timeOfDay
    )
    {
        int daysInMonth = DateTime.DaysInMonth(year, month);

        int targetDay = dayOfMonth switch
        {
            -1 => daysInMonth, // last day of month
            _ => Math.Clamp(dayOfMonth, 1, daysInMonth),
        };

        return new DateTime(year, month, targetDay, 0, 0, 0, DateTimeKind.Unspecified) + timeOfDay;
    }

    #endregion
}
