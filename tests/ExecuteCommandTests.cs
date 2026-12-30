using System.Text;
using Crontab.Commands;
using Shouldly;
using Xunit;

namespace Crontab.Tests;

public class ExecuteCommandTests : IDisposable
{
    private readonly string _tempDir;

    public ExecuteCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"crontab-exec-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void EncodeAndDecodeCommand_PreservesSpacesInExecutableAndQuotesInArguments()
    {
        var encoded = ExecuteCommand.EncodeCommand(
            "C:\\Program Files\\MyApp\\app.exe",
            "-Command \"Write-Output 'hello world'\"");

        var (executable, arguments) = ExecuteCommand.DecodeCommand(encoded);

        executable.ShouldBe("C:\\Program Files\\MyApp\\app.exe");
        arguments.ShouldBe("-Command \"Write-Output 'hello world'\"");
    }

    [Fact]
    public void DecodeCommand_LegacyPlainBase64_StillSupported()
    {
        var legacy = "base64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("cmd.exe /c \"echo hello\""));

        var (executable, arguments) = ExecuteCommand.DecodeCommand(legacy);

        executable.ShouldBe("cmd.exe");
        arguments.ShouldBe("/c \"echo hello\"");
    }

    [Fact]
    public void DecodeCommand_MalformedJsonAndPlainString_FallBackCleanly()
    {
        var malformed = "base64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("{not-json arg1"));
        var (exe1, args1) = ExecuteCommand.DecodeCommand(malformed);
        exe1.ShouldBe("{not-json");
        args1.ShouldBe("arg1");

        var (exe2, args2) = ExecuteCommand.DecodeCommand("\"C:\\My Dir\\tool.exe\" --flag \"a b\"");
        exe2.ShouldBe("C:\\My Dir\\tool.exe");
        args2.ShouldBe("--flag \"a b\"");
    }

    [Fact]
    public async Task ExecuteTaskAsync_ReturnsProcessExitCode()
    {
        var executor = new ExecuteCommand();

        var okCode = await executor.ExecuteTaskAsync(
            ExecuteCommand.EncodeCommand("cmd.exe", "/c exit 0"),
            logFile: null,
            hideConsoleWindow: false);
        var failCode = await executor.ExecuteTaskAsync(
            ExecuteCommand.EncodeCommand("cmd.exe", "/c exit 42"),
            logFile: null,
            hideConsoleWindow: false);

        okCode.ShouldBe(0);
        failCode.ShouldBe(42);
    }

    [Fact]
    public async Task ExecuteTaskAsync_InvalidBase64AndMissingExecutable_LogErrorsAndReturnOne()
    {
        var executor = new ExecuteCommand();
        var logFile1 = Path.Combine(_tempDir, "invalid-b64.log");
        var code1 = await executor.ExecuteTaskAsync("base64:!!!not-valid-base64!!!", logFile1, hideConsoleWindow: false);

        code1.ShouldBe(1);
        File.ReadAllText(logFile1).ShouldContain("Fatal error:");

        var logFile2 = Path.Combine(_tempDir, "missing-exe.log");
        var code2 = await executor.ExecuteTaskAsync(
            ExecuteCommand.EncodeCommand("nonexistent_binary_xyz_12345.exe", ""),
            logFile2,
            hideConsoleWindow: false);

        code2.ShouldBe(1);
        File.ReadAllText(logFile2).ShouldContain("Error:");
    }

    [Fact]
    public async Task ExecuteTaskAsync_WithLogging_CapturesLargeConcurrentStdoutAndStderrWithoutDeadlock()
    {
        var executor = new ExecuteCommand();
        var logFile = Path.Combine(_tempDir, "nested", "job.log");

        // Write >16 KB to BOTH stderr and stdout to verify no pipe deadlock
        var psScript = "[Console]::Error.WriteLine('E' * 16384); [Console]::Out.WriteLine('O' * 16384)";
        var encoded = ExecuteCommand.EncodeCommand(
            "powershell.exe",
            $"-NoProfile -NonInteractive -Command \"{psScript}\"");

        var exitCode = await executor.ExecuteTaskAsync(encoded, logFile, hideConsoleWindow: false);

        exitCode.ShouldBe(0);
        File.Exists(logFile).ShouldBeTrue();
        var content = File.ReadAllText(logFile);
        content.ShouldContain("EEEEEEEE");
        content.ShouldContain("OOOOOOOO");
        content.ShouldContain("Completed with exit code: 0");
    }

    [Fact]
    public async Task AppendToFileAsync_RotatesWhenExceedingMaxBytes()
    {
        var logFile = Path.Combine(_tempDir, "rotate.log");

        await ExecuteCommand.AppendToFileAsync(logFile, new string('A', 100), maxLogFileBytes: 50);
        await ExecuteCommand.AppendToFileAsync(logFile, "second-entry", maxLogFileBytes: 50);

        File.Exists(logFile + ".old").ShouldBeTrue();
        File.ReadAllText(logFile + ".old").ShouldContain("AAAA");
        File.ReadAllText(logFile).ShouldBe("second-entry");
    }

    [Theory]
    [InlineData(new[] { "--command", "base64:abc" }, true, "base64:abc", null)]
    [InlineData(new[] { "-c", "base64:abc", "--log-file", "C:\\a.log" }, true, "base64:abc", "C:\\a.log")]
    [InlineData(new[] { "--command=base64:abc", "--log-file=C:\\a.log" }, true, "base64:abc", "C:\\a.log")]
    [InlineData(new[] { "-c=base64:abc" }, true, "base64:abc", null)]
    [InlineData(new[] { "--command" }, false, "", null)]
    [InlineData(new[] { "--log-file", "C:\\a.log" }, false, "", "C:\\a.log")]
    [InlineData(new[] { "-l" }, false, "", null)]
    public void Program_TryExtractInternalCommandArgs_ParsesFastPathCorrectly(
        string[] args,
        bool expectedMatch,
        string expectedCmd,
        string? expectedLog)
    {
        var matched = Program.TryExtractInternalCommandArgs(args, out var cmd, out var log);

        matched.ShouldBe(expectedMatch);
        cmd.ShouldBe(expectedCmd);
        log.ShouldBe(expectedLog);
    }
}
