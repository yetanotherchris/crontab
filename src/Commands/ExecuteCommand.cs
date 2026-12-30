using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Crontab.Services;

namespace Crontab.Commands;

public partial class ExecuteCommand
{
    private const int SW_HIDE = 0;
    private const long DefaultMaxLogFileBytes = 5 * 1024 * 1024; // 5 MB rotation threshold

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetConsoleWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public async Task<int> ExecuteTaskAsync(string command, string? logFile, bool hideConsoleWindow = true, CancellationToken cancellationToken = default)
    {
        if (hideConsoleWindow)
        {
            var consoleWindow = GetConsoleWindow();
            if (consoleWindow != IntPtr.Zero)
            {
                ShowWindow(consoleWindow, SW_HIDE);
            }
        }

        try
        {
            var (executable, arguments) = DecodeCommand(command);
            if (string.IsNullOrWhiteSpace(executable))
            {
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(logFile))
            {
                return await ExecuteWithLoggingAsync(executable, arguments, logFile, cancellationToken);
            }

            return await ExecuteHiddenAsync(executable, arguments, cancellationToken);
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(logFile))
            {
                try
                {
                    var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    await AppendToFileAsync(logFile, $"[{timestamp}] Fatal error: {ex.Message}{Environment.NewLine}", cancellationToken: cancellationToken);
                }
                catch
                {
                    // Can't log, ignore
                }
            }

            return 1;
        }
    }

    internal static (string Executable, string? Arguments) DecodeCommand(string command)
    {
        var decoded = command;
        if (command.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = Convert.FromBase64String(command[7..]);
            decoded = Encoding.UTF8.GetString(bytes);
        }

        // Structured JSON payload: {"c":"executable","a":"arguments"}
        if (decoded.Length > 0 && decoded[0] == '{')
        {
            try
            {
                var payload = JsonSerializer.Deserialize<CommandPayload>(decoded);
                if (payload != null && !string.IsNullOrWhiteSpace(payload.Command))
                {
                    return (payload.Command, string.IsNullOrWhiteSpace(payload.Arguments) ? null : payload.Arguments);
                }
            }
            catch (JsonException)
            {
                // Fall through to plain command-line parsing for legacy payloads
            }
        }

        var (executable, arguments) = CrontabService.SplitExecutableAndArguments(decoded);
        return (executable, string.IsNullOrWhiteSpace(arguments) ? null : arguments);
    }

    internal static string EncodeCommand(string executable, string? arguments)
    {
        var payload = new CommandPayload
        {
            Command = executable,
            Arguments = arguments ?? string.Empty
        };

        var json = JsonSerializer.Serialize(payload);
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        return $"base64:{base64}";
    }

    private static async Task<int> ExecuteWithLoggingAsync(string command, string? arguments, string logFile, CancellationToken cancellationToken)
    {
        var logBuilder = new StringBuilder();
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var displayCommand = string.IsNullOrWhiteSpace(arguments)
            ? command
            : $"{command} {arguments}";

        logBuilder.AppendLine($"[{timestamp}] Starting: {displayCommand}");

        try
        {
            var psi = CreateProcessStartInfo(command, arguments);
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            using var process = Process.Start(psi);
            if (process == null)
            {
                logBuilder.AppendLine($"[{timestamp}] Error: Failed to start process");
                await AppendToFileAsync(logFile, logBuilder.ToString(), cancellationToken: cancellationToken);
                return 1;
            }

            // Read stdout and stderr concurrently to avoid pipe-buffer deadlock
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask);
            await process.WaitForExitAsync(cancellationToken);

            var output = stdoutTask.Result;
            var errorOutput = stderrTask.Result;

            if (!string.IsNullOrWhiteSpace(output))
            {
                logBuilder.Append(output);
                if (!output.EndsWith('\n'))
                {
                    logBuilder.AppendLine();
                }
            }

            if (!string.IsNullOrWhiteSpace(errorOutput))
            {
                logBuilder.Append(errorOutput);
                if (!errorOutput.EndsWith('\n'))
                {
                    logBuilder.AppendLine();
                }
            }

            timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            logBuilder.AppendLine($"[{timestamp}] Completed with exit code: {process.ExitCode}");

            await AppendToFileAsync(logFile, logBuilder.ToString(), cancellationToken: cancellationToken);
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            logBuilder.AppendLine($"[{timestamp}] Error: {ex.Message}");
            await AppendToFileAsync(logFile, logBuilder.ToString(), cancellationToken: cancellationToken);
            return 1;
        }
    }

    private static async Task<int> ExecuteHiddenAsync(string command, string? arguments, CancellationToken cancellationToken)
    {
        var psi = CreateProcessStartInfo(command, arguments);

        using var process = Process.Start(psi);
        if (process == null)
        {
            return 1;
        }

        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    internal static async Task AppendToFileAsync(
        string filePath,
        string content,
        long maxLogFileBytes = DefaultMaxLogFileBytes,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Rotate log if it exceeds maxLogFileBytes (guarded against TOCTOU races)
        try
        {
            var info = new FileInfo(filePath);
            if (info.Exists && info.Length >= maxLogFileBytes)
            {
                File.Move(filePath, filePath + ".old", overwrite: true);
            }
        }
        catch (IOException)
        {
            // Ignore rotation contention or concurrent move; proceed with append
        }

        const int maxRetries = 5;
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                await using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 4096, useAsync: true);
                await using var writer = new StreamWriter(stream, Encoding.UTF8);
                await writer.WriteAsync(content.AsMemory(), cancellationToken);
                return;
            }
            catch (IOException) when (attempt < maxRetries - 1)
            {
                await Task.Delay(50 * (attempt + 1), cancellationToken);
            }
        }
    }

    private static ProcessStartInfo CreateProcessStartInfo(string command, string? arguments)
    {
        return new ProcessStartInfo
        {
            FileName = command,
            Arguments = arguments ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true
        };
    }

    private sealed class CommandPayload
    {
        [JsonPropertyName("c")]
        public string Command { get; set; } = string.Empty;

        [JsonPropertyName("a")]
        public string Arguments { get; set; } = string.Empty;
    }
}
