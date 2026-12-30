using Crontab.Services;
using Microsoft.Win32.TaskScheduler;
using Shouldly;
using Xunit;

namespace Crontab.Tests;

public class TaskSchedulerServiceTests
{
    [Theory]
    [InlineData("@hourly", typeof(DailyTrigger))]
    [InlineData("hourly", typeof(DailyTrigger))]
    [InlineData("@daily", typeof(DailyTrigger))]
    [InlineData("daily", typeof(DailyTrigger))]
    [InlineData("@midnight", typeof(DailyTrigger))]
    [InlineData("@weekly", typeof(WeeklyTrigger))]
    [InlineData("weekly", typeof(WeeklyTrigger))]
    [InlineData("@monthly", typeof(MonthlyTrigger))]
    [InlineData("monthly", typeof(MonthlyTrigger))]
    [InlineData("@yearly", typeof(MonthlyTrigger))]
    [InlineData("@annually", typeof(MonthlyTrigger))]
    [InlineData("@reboot", typeof(BootTrigger))]
    [InlineData("boot", typeof(BootTrigger))]
    [InlineData("@logon", typeof(LogonTrigger))]
    [InlineData("logon", typeof(LogonTrigger))]
    public void ParseSchedule_SpecialSchedules_ReturnsCorrectTriggerType(string schedule, Type expectedTriggerType)
    {
        var triggers = CronScheduleParser.Parse(schedule);

        triggers.Length.ShouldBe(1);
        triggers[0].ShouldBeOfType(expectedTriggerType);
    }

    [Fact]
    public void ParseSchedule_Shorthands_UseMidnightStartBoundary()
    {
        var before = DateTime.Today;
        var triggers = new Trigger[]
        {
            CronScheduleParser.Parse("@daily")[0],
            CronScheduleParser.Parse("@midnight")[0],
            CronScheduleParser.Parse("@hourly")[0],
            CronScheduleParser.Parse("@weekly")[0],
            CronScheduleParser.Parse("@monthly")[0],
            CronScheduleParser.Parse("@yearly")[0]
        };
        var after = DateTime.Today;

        foreach (var trigger in triggers)
        {
            trigger.StartBoundary.TimeOfDay.ShouldBe(TimeSpan.Zero);
            trigger.StartBoundary.Date.ShouldBeGreaterThanOrEqualTo(before);
            trigger.StartBoundary.Date.ShouldBeLessThanOrEqualTo(after);
        }
    }

    [Fact]
    public void ParseSchedule_Hourly_ConfiguresCorrectRepetition()
    {
        var triggers = CronScheduleParser.Parse("@hourly");

        triggers.Length.ShouldBe(1);
        var dailyTrigger = triggers[0].ShouldBeOfType<DailyTrigger>();
        dailyTrigger.Repetition.Interval.ShouldBe(TimeSpan.FromHours(1));
    }

    [Fact]
    public void ParseSchedule_TwiceDailyCron_ReturnsMultipleTriggers()
    {
        var triggers = CronScheduleParser.Parse("0 0,12 * * *");

        triggers.Length.ShouldBe(2);
    }

    [Theory]
    [InlineData("0 0 * * *", 1)]
    [InlineData("*/5 * * * *", 1)]
    [InlineData("0 9-17 * * 1-5", 1)]
    [InlineData("30 2 1 * *", 1)]
    [InlineData("0 0,12 * * *", 2)]
    public void ParseSchedule_StandardCronFormat_ReturnsAllTriggers(string schedule, int minExpectedCount)
    {
        var triggers = CronScheduleParser.Parse(schedule);

        triggers.Length.ShouldBeGreaterThanOrEqualTo(minExpectedCount);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("notaschedule")]
    [InlineData("@invalid")]
    [InlineData("")]
    [InlineData("65 0 * * *")]
    [InlineData("0 25 * * *")]
    public void ParseSchedule_InvalidSchedule_ThrowsArgumentException(string schedule)
    {
        Should.Throw<ArgumentException>(() => CronScheduleParser.Parse(schedule));
    }

    [Theory]
    [InlineData("@HOURLY", typeof(DailyTrigger))]
    [InlineData("DAILY", typeof(DailyTrigger))]
    [InlineData("@WeEkLy", typeof(WeeklyTrigger))]
    [InlineData("MONTHLY", typeof(MonthlyTrigger))]
    public void ParseSchedule_CaseInsensitive_ParsesCorrectly(string schedule, Type expectedTriggerType)
    {
        var triggers = CronScheduleParser.Parse(schedule);

        triggers.Length.ShouldBe(1);
        triggers[0].ShouldBeOfType(expectedTriggerType);
    }

    [Fact]
    public void WrapCommand_EncodesJsonPayloadAndOptionalLogFile()
    {
        var (_, argsWithoutLog) = TaskSchedulerService.WrapCommand(
            "C:\\Program Files\\MyApp\\app.exe",
            "--msg \"hello world\"");

        argsWithoutLog.ShouldStartWith("--command base64:");
        argsWithoutLog.ShouldNotContain("--log-file");

        var encodedToken = argsWithoutLog["--command ".Length..];
        var (decodedExe, decodedArgs) = Crontab.Commands.ExecuteCommand.DecodeCommand(encodedToken);
        decodedExe.ShouldBe("C:\\Program Files\\MyApp\\app.exe");
        decodedArgs.ShouldBe("--msg \"hello world\"");

        var (_, argsWithLog) = TaskSchedulerService.WrapCommand(
            "C:\\Program Files\\MyApp\\app.exe",
            "--msg \"hello world\"",
            "C:\\logs\\task.log");

        argsWithLog.ShouldContain("--log-file \"C:\\logs\\task.log\"");
    }
}
