using System.CommandLine;
using Crontab.Commands;
using Crontab.Services;
using Moq;
using Shouldly;
using Xunit;

namespace Crontab.Tests;

public class CrontabCommandTests
{
    private readonly Mock<ITaskSchedulerService> _taskScheduler = new();
    private readonly Mock<ICrontabService> _crontabService = new();
    private readonly Mock<ICredentialService> _credentialService = new();
    private readonly CrontabCommand _command;

    public CrontabCommandTests()
    {
        _command = new CrontabCommand(
            _taskScheduler.Object,
            _crontabService.Object,
            _credentialService.Object,
            new ExecuteCommand());
    }

    [Fact]
    public async Task Invoke_ConflictingOptions_ReturnsNonZeroExitCode()
    {
        var root = _command.CreateCommand();
        var exitCode = await root.InvokeAsync(new[] { "-l", "-e" });

        exitCode.ShouldBe(2);
    }

    [Fact]
    public void ExecuteList_HandlesBracketsInCrontabAndExceptionMessage()
    {
        _crontabService.Setup(s => s.GetCrontabContent())
            .Returns("# comment [tag]\n0 9 * * * powershell.exe -Command \"[System.DateTime]::Now\"");
        _taskScheduler.Setup(s => s.GetCronTasks()).Returns(Array.Empty<TaskInfo>());

        _command.ExecuteList().ShouldBe(0);

        // Exception with brackets should not crash Spectre.Console markup parser
        _crontabService.Setup(s => s.GetCrontabContent())
            .Throws(new InvalidOperationException("Failed at [C:\\path\\file]"));

        _command.ExecuteList().ShouldBe(1);
    }

    [Fact]
    public void ExecuteEdit_InvalidCrontabLines_ReturnsErrorAndDoesNotSync()
    {
        _crontabService.Setup(s => s.ParseCrontab())
            .Returns(new CrontabParseResult(
                Array.Empty<CrontabEntry>(),
                new[] { "Line 2: invalid crontab entry 'bad'" }));

        var exitCode = _command.ExecuteEdit();

        exitCode.ShouldBe(1);
        _taskScheduler.Verify(s => s.SyncCrontab(It.IsAny<IEnumerable<CrontabEntry>>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void ExecuteEdit_ValidEntries_SyncsWithoutReEnumeratingTasks()
    {
        var entries = new[]
        {
            new CrontabEntry
            {
                TaskName = "cron-test-12345678",
                Schedule = "0 9 * * *",
                Command = "cmd.exe",
                Arguments = "/c echo hi",
                UseS4U = true
            }
        };

        _crontabService.Setup(s => s.ParseCrontab())
            .Returns(new CrontabParseResult(entries, Array.Empty<string>()));
        _taskScheduler.Setup(s => s.SyncCrontab(entries, null)).Returns(1);

        var exitCode = _command.ExecuteEdit();

        exitCode.ShouldBe(0);
        _taskScheduler.Verify(s => s.SyncCrontab(entries, null), Times.Once);
        _taskScheduler.Verify(s => s.GetCronTasks(), Times.Never);
    }

    [Fact]
    public void CreateCommand_HidesInternalOptions()
    {
        var root = _command.CreateCommand();
        var cmdOption = root.Options.Single(o => o.HasAlias("--command"));
        var logOption = root.Options.Single(o => o.HasAlias("--log-file"));

        cmdOption.IsHidden.ShouldBeTrue();
        logOption.IsHidden.ShouldBeTrue();
    }

    [Fact]
    public void ExecuteRemove_WithSkipConfirmation_RemovesTasksAndClearsCrontab()
    {
        _crontabService.Setup(s => s.ReadCrontab()).Returns(new[]
        {
            new CrontabEntry { TaskName = "cron-a-12345678", Schedule = "@daily", Command = "a.exe" }
        });

        var exitCode = _command.ExecuteRemove(skipConfirmation: true);

        exitCode.ShouldBe(0);
        _taskScheduler.Verify(s => s.RemoveAllCronTasks(), Times.Once);
        _crontabService.Verify(s => s.ClearCrontab(), Times.Once);
    }

    [Fact]
    public void ExecuteRemove_WhenTaskDeletionFails_ReturnsErrorAndDoesNotClearCrontab()
    {
        _crontabService.Setup(s => s.ReadCrontab()).Returns(new[]
        {
            new CrontabEntry { TaskName = "cron-a-12345678", Schedule = "@daily", Command = "a.exe" }
        });
        _taskScheduler.Setup(s => s.RemoveAllCronTasks())
            .Throws(new InvalidOperationException("Access denied [task]"));

        var exitCode = _command.ExecuteRemove(skipConfirmation: true);

        exitCode.ShouldBe(1);
        _crontabService.Verify(s => s.ClearCrontab(), Times.Never);
    }

    [Fact]
    public async Task Invoke_RemoveWithYesFlag_BindsAndRemoves()
    {
        _crontabService.Setup(s => s.ReadCrontab()).Returns(new[]
        {
            new CrontabEntry { TaskName = "cron-a-12345678", Schedule = "@daily", Command = "a.exe" }
        });

        var root = _command.CreateCommand();
        var exitCode = await root.InvokeAsync(new[] { "-r", "-y" });

        exitCode.ShouldBe(0);
        _taskScheduler.Verify(s => s.RemoveAllCronTasks(), Times.Once);
        _crontabService.Verify(s => s.ClearCrontab(), Times.Once);
    }

    [Fact]
    public async Task Invoke_YesWithoutRemove_ReturnsExitCodeTwo()
    {
        var root = _command.CreateCommand();
        var exitCode = await root.InvokeAsync(new[] { "-l", "-y" });

        exitCode.ShouldBe(2);
    }

    [Fact]
    public void ExecuteList_WithTasksContainingBrackets_RendersTableWithoutError()
    {
        _crontabService.Setup(s => s.GetCrontabContent()).Returns("0 9 * * * test.exe");
        _taskScheduler.Setup(s => s.GetCronTasks()).Returns(new[]
        {
            new TaskInfo
            {
                Name = "cron-test-[1]-12345678",
                State = "Ready",
                LastRunTime = DateTime.MinValue,
                NextRunTime = DateTime.Now.AddHours(1)
            }
        });

        _command.ExecuteList().ShouldBe(0);
    }

    [Fact]
    public void ExecuteEdit_UserEntryWithStoredPassword_PassesPasswordToSync()
    {
        var entries = new[]
        {
            new CrontabEntry
            {
                TaskName = "cron-net-12345678",
                Schedule = "0 2 * * *",
                Command = "robocopy.exe",
                Arguments = "C:\\a \\\\server\\b",
                UseS4U = false
            }
        };

        _crontabService.Setup(s => s.ParseCrontab())
            .Returns(new CrontabParseResult(entries, Array.Empty<string>()));
        _credentialService.Setup(s => s.GetPassword(It.IsAny<string>())).Returns("secret-pass");
        _taskScheduler.Setup(s => s.SyncCrontab(entries, "secret-pass")).Returns(1);

        var exitCode = _command.ExecuteEdit();

        exitCode.ShouldBe(0);
        _taskScheduler.Verify(s => s.SyncCrontab(entries, "secret-pass"), Times.Once);
    }
}
