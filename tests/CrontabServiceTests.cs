using Crontab.Services;
using Shouldly;
using Xunit;

namespace Crontab.Tests;

public class CrontabServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _crontabPath;
    private readonly CrontabService _service;

    public CrontabServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"crontab-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _crontabPath = Path.Combine(_tempDir, "crontab");
        _service = new CrontabService(_crontabPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            foreach (var file in Directory.GetFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ReadCrontab_NonExistentFile_ReturnsEmpty()
    {
        _service.ReadCrontab().ShouldBeEmpty();
        _service.GetCrontabContent().ShouldBeEmpty();
    }

    [Fact]
    public void ParseCrontabLine_StandardCronEntry_ParsesCorrectly()
    {
        var entry = CrontabService.ParseCrontabLine("0 9 * * * C:\\scripts\\backup.bat --full");

        entry.ShouldNotBeNull();
        entry.Schedule.ShouldBe("0 9 * * *");
        entry.Command.ShouldBe("C:\\scripts\\backup.bat");
        entry.Arguments.ShouldBe("--full");
        entry.EnableLogging.ShouldBeFalse();
        entry.UseS4U.ShouldBeTrue();
        entry.StartWhenAvailable.ShouldBeFalse();
        entry.TaskName.ShouldStartWith("cron-backup-");
    }

    [Fact]
    public void ParseCrontabLine_QuotedPathWithSpacesAndQuotedArguments_PreservesBoth()
    {
        var entry = CrontabService.ParseCrontabLine(
            "0 12 * * * \"C:\\Program Files\\MyApp\\app.exe\" --msg \"hello world\"");

        entry.ShouldNotBeNull();
        entry.Schedule.ShouldBe("0 12 * * *");
        entry.Command.ShouldBe("C:\\Program Files\\MyApp\\app.exe");
        entry.Arguments.ShouldBe("--msg \"hello world\"");
    }

    [Fact]
    public void ParseCrontabLine_PowerShellQuotedCommand_PreservesQuotesInArguments()
    {
        var entry = CrontabService.ParseCrontabLine(
            "0 3 * * * powershell.exe -Command \"Invoke-WebRequest https://example.com -OutFile C:\\data\\a.json\"");

        entry.ShouldNotBeNull();
        entry.Command.ShouldBe("powershell.exe");
        entry.Arguments.ShouldBe("-Command \"Invoke-WebRequest https://example.com -OutFile C:\\data\\a.json\"");
    }

    [Theory]
    [InlineData("0 3 * * * @log rclone sync C:\\data remote:s3", true, true, false, "rclone", "sync C:\\data remote:s3")]
    [InlineData("0 2 * * * @user robocopy C:\\a \\\\server\\b /MIR", false, false, false, "robocopy", "C:\\a \\\\server\\b /MIR")]
    [InlineData("0 4 * * * @catchup C:\\scripts\\backup.bat --full", false, true, true, "C:\\scripts\\backup.bat", "--full")]
    [InlineData("0 1 * * * @log @user xcopy C:\\a Z:\\b /E", true, false, false, "xcopy", "C:\\a Z:\\b /E")]
    [InlineData("0 1 * * * @catchup @USER @LOG \"C:\\Program Files\\Tool\\run.exe\" --flag \"val\"", true, false, true, "C:\\Program Files\\Tool\\run.exe", "--flag \"val\"")]
    [InlineData("@daily @CATCHUP @log C:\\scripts\\nightly.bat", true, true, true, "C:\\scripts\\nightly.bat", "")]
    public void ParseCrontabLine_Keywords_ParsesCorrectly(
        string line,
        bool expectedLog,
        bool expectedS4U,
        bool expectedCatchUp,
        string expectedCmd,
        string expectedArgs)
    {
        var entry = CrontabService.ParseCrontabLine(line);

        entry.ShouldNotBeNull();
        entry.EnableLogging.ShouldBe(expectedLog);
        entry.UseS4U.ShouldBe(expectedS4U);
        entry.StartWhenAvailable.ShouldBe(expectedCatchUp);
        entry.Command.ShouldBe(expectedCmd);
        entry.Arguments.ShouldBe(expectedArgs);
    }

    [Fact]
    public void ParseCrontabLine_CommandStartingWithKeywordPrefix_DoesNotFalseMatchKeyword()
    {
        var entry1 = CrontabService.ParseCrontabLine("0 0 * * * @logger.exe --verbose");
        entry1.ShouldNotBeNull();
        entry1.EnableLogging.ShouldBeFalse();
        entry1.Command.ShouldBe("@logger.exe");
        entry1.Arguments.ShouldBe("--verbose");

        var entry2 = CrontabService.ParseCrontabLine("0 0 * * * @userscript.bat arg1");
        entry2.ShouldNotBeNull();
        entry2.UseS4U.ShouldBeTrue();
        entry2.Command.ShouldBe("@userscript.bat");
        entry2.Arguments.ShouldBe("arg1");

        var entry3 = CrontabService.ParseCrontabLine("0 0 * * * @catchup.exe --run");
        entry3.ShouldNotBeNull();
        entry3.StartWhenAvailable.ShouldBeFalse();
        entry3.Command.ShouldBe("@catchup.exe");
        entry3.Arguments.ShouldBe("--run");
    }

    [Theory]
    [InlineData("@hourly C:\\scripts\\ping.bat")]
    [InlineData("@daily @log C:\\scripts\\daily.bat --quiet")]
    [InlineData("@reboot powershell.exe -File C:\\scripts\\startup.ps1")]
    public void ParseCrontabLine_SpecialSchedules_ParsesCorrectly(string line)
    {
        var entry = CrontabService.ParseCrontabLine(line);
        entry.ShouldNotBeNull();
        entry.Schedule.ShouldStartWith("@");
        entry.Command.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("# comment")]
    [InlineData("0 0 * *")]
    [InlineData("0 0 * * *")]
    [InlineData("0 0 * * * @log")]
    [InlineData("0 0 * * * @log @user")]
    [InlineData("0 0 * * * @catchup")]
    [InlineData("@daily")]
    [InlineData("PATH=/usr/bin")]
    public void ParseCrontabLine_InvalidLines_ReturnsNull(string line)
    {
        CrontabService.ParseCrontabLine(line).ShouldBeNull();
    }

    [Fact]
    public void ParseCrontab_ReportsLineErrorsWithoutDroppingValidEntries()
    {
        File.WriteAllLines(_crontabPath, new[]
        {
            "# header comment",
            "0 9 * * * valid.exe --ok",
            "bad line with too few fields",
            "0 0 * * * @log",
            "65 0 * * * invalid-minute.exe",
            "0 9 * * * valid.exe --ok"
        });

        var result = _service.ParseCrontab();

        result.Entries.Count.ShouldBe(1);
        result.Entries[0].Command.ShouldBe("valid.exe");
        result.Errors.Count.ShouldBe(4);
        result.Errors[0].ShouldContain("Line 3");
        result.Errors[1].ShouldContain("Line 4");
        result.Errors[2].ShouldContain("Line 5");
        result.Errors[3].ShouldContain("Line 6");
        result.Errors[3].ShouldContain("duplicate");
    }

    [Fact]
    public void WriteCrontab_RoundTripsFlagsAndQuotedPaths()
    {
        var original = new[]
        {
            new CrontabEntry
            {
                Schedule = "0 9 * * *",
                Command = "C:\\Program Files\\MyApp\\app.exe",
                Arguments = "--msg \"hello world\"",
                EnableLogging = true,
                UseS4U = false,
                StartWhenAvailable = true
            },
            new CrontabEntry
            {
                Schedule = "@daily",
                Command = "backup.bat",
                Arguments = "",
                EnableLogging = false,
                UseS4U = true,
                StartWhenAvailable = false
            }
        };

        _service.WriteCrontab(original);
        var result = _service.ParseCrontab();

        result.Errors.ShouldBeEmpty();
        result.Entries.Count.ShouldBe(2);

        result.Entries[0].Schedule.ShouldBe("0 9 * * *");
        result.Entries[0].Command.ShouldBe("C:\\Program Files\\MyApp\\app.exe");
        result.Entries[0].Arguments.ShouldBe("--msg \"hello world\"");
        result.Entries[0].EnableLogging.ShouldBeTrue();
        result.Entries[0].UseS4U.ShouldBeFalse();
        result.Entries[0].StartWhenAvailable.ShouldBeTrue();

        result.Entries[1].Schedule.ShouldBe("@daily");
        result.Entries[1].Command.ShouldBe("backup.bat");
        result.Entries[1].EnableLogging.ShouldBeFalse();
        result.Entries[1].UseS4U.ShouldBeTrue();
        result.Entries[1].StartWhenAvailable.ShouldBeFalse();
    }

    [Fact]
    public void WriteAndClearCrontab_HandlesReadOnlyFile()
    {
        _service.WriteCrontab(Array.Empty<CrontabEntry>());
        File.SetAttributes(_crontabPath, FileAttributes.ReadOnly);

        _service.WriteCrontab(new[]
        {
            new CrontabEntry { Schedule = "@daily", Command = "cmd.exe", Arguments = "/c echo hi" }
        });
        File.Exists(_crontabPath).ShouldBeTrue();

        File.SetAttributes(_crontabPath, FileAttributes.ReadOnly);
        _service.ClearCrontab();
        File.Exists(_crontabPath).ShouldBeFalse();
    }

    [Fact]
    public void GenerateTaskName_IsDeterministicAndSanitizesInvalidChars()
    {
        var name1 = CrontabService.GenerateTaskName("0 9 * * *", "C:\\Tools\\my script.bat", "--a");
        var name2 = CrontabService.GenerateTaskName("0 9 * * *", "C:\\Tools\\my script.bat", "--a");
        var name3 = CrontabService.GenerateTaskName("0 10 * * *", "C:\\Tools\\my script.bat", "--a");
        var emptyFallback = CrontabService.GenerateTaskName("0 9 * * *", "   ", "");

        name1.ShouldBe(name2);
        name1.ShouldNotBe(name3);
        name1.ShouldStartWith("cron-my-script-");
        name1.IndexOfAny(Path.GetInvalidFileNameChars()).ShouldBe(-1);
        emptyFallback.ShouldStartWith("cron-task-");
    }
}
