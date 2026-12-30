using Microsoft.Win32.TaskScheduler;

namespace Crontab.Services;

public static class CronScheduleParser
{
    public static Trigger[] Parse(string schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule))
        {
            throw new ArgumentException("Schedule cannot be empty.", nameof(schedule));
        }

        var trimmed = schedule.Trim();
        var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        // Standard 5-field cron expression
        if (parts.Length == 5)
        {
            try
            {
                var normalized = string.Join(' ', parts);
                var triggers = Trigger.FromCronFormat(normalized);
                if (triggers.Length > 0)
                {
                    return triggers;
                }
            }
            catch (Exception ex)
            {
                throw new ArgumentException(
                    $"Invalid cron expression '{schedule}': {ex.Message}",
                    nameof(schedule),
                    ex);
            }
        }

        // Single-token shorthands (@daily, @hourly, @reboot, etc.)
        if (parts.Length == 1)
        {
            var today = DateTime.Today;
            return parts[0].ToLowerInvariant() switch
            {
                "daily" or "@daily" or "@midnight" => new Trigger[]
                {
                    new DailyTrigger { StartBoundary = today, DaysInterval = 1 }
                },
                "hourly" or "@hourly" => new Trigger[]
                {
                    new DailyTrigger
                    {
                        StartBoundary = today,
                        DaysInterval = 1,
                        Repetition = new RepetitionPattern(TimeSpan.FromHours(1), TimeSpan.FromDays(1))
                    }
                },
                "weekly" or "@weekly" => new Trigger[]
                {
                    new WeeklyTrigger
                    {
                        StartBoundary = today,
                        WeeksInterval = 1,
                        DaysOfWeek = DaysOfTheWeek.Sunday
                    }
                },
                "monthly" or "@monthly" => new Trigger[]
                {
                    new MonthlyTrigger
                    {
                        StartBoundary = today,
                        MonthsOfYear = MonthsOfTheYear.AllMonths,
                        DaysOfMonth = new[] { 1 }
                    }
                },
                "@yearly" or "@annually" => new Trigger[]
                {
                    new MonthlyTrigger
                    {
                        StartBoundary = today,
                        MonthsOfYear = MonthsOfTheYear.January,
                        DaysOfMonth = new[] { 1 }
                    }
                },
                "boot" or "@reboot" => new Trigger[]
                {
                    new BootTrigger()
                },
                "logon" or "@logon" => new Trigger[]
                {
                    new LogonTrigger()
                },
                _ => throw CreateInvalidScheduleException(schedule)
            };
        }

        throw CreateInvalidScheduleException(schedule);
    }

    private static ArgumentException CreateInvalidScheduleException(string schedule) =>
        new(
            $"Invalid schedule format: '{schedule}'. Use 5-field cron format (e.g., '0 9 * * *') or shorthand (@reboot, @hourly, @daily, @midnight, @weekly, @monthly, @yearly, @annually).",
            nameof(schedule));
}
