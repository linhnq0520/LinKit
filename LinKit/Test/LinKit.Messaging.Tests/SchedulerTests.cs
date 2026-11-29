using LinKit.Core.BackgroundJobs;
using Xunit;

namespace LinKit.Messaging.Tests;

public sealed class SchedulerTests
{
    [Fact]
    public void GetNextDelay_DstFallBackUsesFirstAmbiguousOccurrence()
    {
        var config = new JobConfig
        {
            ScheduleType = ScheduleType.Weekly,
            DayOfWeek = DayOfWeek.Sunday,
            TimeOfDay = "01:30:00",
            TimeZoneId = "America/New_York",
        };
        var nowUtc = new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc);

        TimeSpan delay = Scheduler.GetNextDelay(config, nowUtc);

        Assert.Equal(TimeSpan.FromHours(17.5), delay);
    }
}
