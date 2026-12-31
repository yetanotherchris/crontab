using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Crontab.Services;

public interface ICrontabService
{
    string GetCrontabFilePath();
    IEnumerable<CrontabEntry> ReadCrontab();
    CrontabParseResult ParseCrontab();
    void WriteCrontab(IEnumerable<CrontabEntry> entries);
    void ClearCrontab();
    string GetCrontabContent();
    void OpenEditor();
}

public class CrontabService : ICrontabService
{
    internal const string CrontabDirName = ".crontab";
    internal const string CrontabFileName = "crontab";
    private readonly string _crontabPath;

    public CrontabService()
        : this(GetDefaultCrontabPath())
    {
    }

    public CrontabService(string crontabPath)
    {
        if (string.IsNullOrWhiteSpace(crontabPath))
        {
            throw new ArgumentException("Crontab path cannot be empty.", nameof(crontabPath));
        }

        _crontabPath = crontabPath;
    }

    public static string GetDefaultCrontabDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), CrontabDirName);

    public static string GetDefaultCrontabPath() =>
        Path.Combine(GetDefaultCrontabDirectory(), CrontabFileName);

    public string GetCrontabFilePath() => _crontabPath;

    public IEnumerable<CrontabEntry> ReadCrontab() => ParseCrontab().Entries;

    public CrontabParseResult ParseCrontab()
    {
        var entries = new List<CrontabEntry>();
        var errors = new List<string>();

        if (!File.Exists(_crontabPath))
        {
            return new CrontabParseResult(entries, errors);
        }

        var lineNumber = 0;
        var seenTaskNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(_crontabPath))
        {
            lineNumber++;
            var trimmed = line.Trim();

            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            var entry = ParseCrontabLine(trimmed);
            if (entry != null)
            {
                try
                {
                    CronScheduleParser.Parse(entry.Schedule);
                    if (!seenTaskNames.Add(entry.TaskName))
                    {
                        errors.Add($"Line {lineNumber}: duplicate crontab entry '{trimmed}'");
                    }
                    else
                    {
                        entries.Add(entry);
                    }
                }
                catch (ArgumentException ex)
                {
                    errors.Add($"Line {lineNumber}: {ex.Message}");
                }
            }
            else
            {
                errors.Add($"Line {lineNumber}: invalid crontab entry '{trimmed}'");
            }
        }

        return new CrontabParseResult(entries, errors);
    }

    public void WriteCrontab(IEnumerable<CrontabEntry> entries)
    {
        var directory = Path.GetDirectoryName(_crontabPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var lines = new List<string>
        {
            "# Crontab file for Windows Task Scheduler",
            "# Format: minute hour day month day-of-week [@log] [@user] [@catchup] command [arguments...]",
            "# Examples:",
            "#   0 9 * * * C:\\scripts\\backup.bat",
            "#   */15 * * * * @log powershell.exe -File C:\\scripts\\check.ps1",
            "#   @daily @catchup C:\\scripts\\nightly.bat",
            ""
        };

        foreach (var entry in entries)
        {
            var sb = new StringBuilder();
            sb.Append(entry.Schedule);

            if (entry.EnableLogging)
            {
                sb.Append(" @log");
            }

            if (!entry.UseS4U)
            {
                sb.Append(" @user");
            }

            if (entry.StartWhenAvailable)
            {
                sb.Append(" @catchup");
            }

            sb.Append(' ');
            if (entry.Command.Contains(' ') && !entry.Command.StartsWith('"'))
            {
                sb.Append('"').Append(entry.Command).Append('"');
            }
            else
            {
                sb.Append(entry.Command);
            }

            if (!string.IsNullOrWhiteSpace(entry.Arguments))
            {
                sb.Append(' ').Append(entry.Arguments);
            }

            lines.Add(sb.ToString());
        }

        ClearReadOnlyAttributeIfPresent();
        File.WriteAllLines(_crontabPath, lines);
    }

    public void ClearCrontab()
    {
        if (File.Exists(_crontabPath))
        {
            ClearReadOnlyAttributeIfPresent();
            File.Delete(_crontabPath);
        }
    }

    public string GetCrontabContent()
    {
        if (!File.Exists(_crontabPath))
        {
            return string.Empty;
        }

        return File.ReadAllText(_crontabPath);
    }

    public void OpenEditor()
    {
        var directory = Path.GetDirectoryName(_crontabPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (!File.Exists(_crontabPath))
        {
            try
            {
                WriteCrontab(Enumerable.Empty<CrontabEntry>());
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new UnauthorizedAccessException(
                    $"Unable to create crontab file at '{_crontabPath}'. " +
                    $"Please check file permissions and ensure the file is not read-only or locked by another process.", ex);
            }
        }
        else
        {
            try
            {
                ClearReadOnlyAttributeIfPresent();
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new UnauthorizedAccessException(
                    $"The crontab file at '{_crontabPath}' is read-only and cannot be modified. " +
                    $"Please check file permissions.", ex);
            }
        }

        var editorSpec = GetEditor();
        var (editorExe, editorArgs) = !editorSpec.StartsWith('"') && File.Exists(editorSpec)
            ? (editorSpec, string.Empty)
            : SplitExecutableAndArguments(editorSpec);
        var fullArgs = string.IsNullOrWhiteSpace(editorArgs)
            ? $"\"{_crontabPath}\""
            : $"{editorArgs} \"{_crontabPath}\"";

        var processInfo = new ProcessStartInfo
        {
            FileName = editorExe,
            Arguments = fullArgs,
            UseShellExecute = true
        };

        using var process = Process.Start(processInfo);
        process?.WaitForExit();
    }

    private void ClearReadOnlyAttributeIfPresent()
    {
        if (!File.Exists(_crontabPath))
        {
            return;
        }

        var attributes = File.GetAttributes(_crontabPath);
        if ((attributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
        {
            File.SetAttributes(_crontabPath, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private static string GetEditor()
    {
        var editor = Environment.GetEnvironmentVariable("VISUAL");
        if (!string.IsNullOrWhiteSpace(editor))
        {
            return editor.Trim();
        }

        editor = Environment.GetEnvironmentVariable("EDITOR");
        if (!string.IsNullOrWhiteSpace(editor))
        {
            return editor.Trim();
        }

        return "notepad.exe";
    }

    internal static CrontabEntry? ParseCrontabLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var span = line.AsSpan().Trim();
        if (span.IsEmpty || span[0] == '#')
        {
            return null;
        }

        string schedule;
        int pos = 0;

        if (span[0] == '@')
        {
            if (!TryReadWhitespaceToken(span, ref pos, out var specialToken))
            {
                return null;
            }

            schedule = specialToken;
        }
        else
        {
            var fields = new string[5];
            for (int i = 0; i < 5; i++)
            {
                if (!TryReadWhitespaceToken(span, ref pos, out var field))
                {
                    return null;
                }

                fields[i] = field;
            }

            schedule = string.Join(' ', fields);
        }

        SkipWhitespace(span, ref pos);
        if (pos >= span.Length)
        {
            return null;
        }

        // Parse optional standalone @log, @user, and @catchup keywords (exact token match, case-insensitive)
        var enableLogging = false;
        var useS4U = true;
        var startWhenAvailable = false;

        while (pos < span.Length)
        {
            var savedPos = pos;
            if (!TryReadWhitespaceToken(span, ref pos, out var token))
            {
                break;
            }

            if (token.Equals("@log", StringComparison.OrdinalIgnoreCase))
            {
                enableLogging = true;
                SkipWhitespace(span, ref pos);
            }
            else if (token.Equals("@user", StringComparison.OrdinalIgnoreCase))
            {
                useS4U = false;
                SkipWhitespace(span, ref pos);
            }
            else if (token.Equals("@catchup", StringComparison.OrdinalIgnoreCase))
            {
                startWhenAvailable = true;
                SkipWhitespace(span, ref pos);
            }
            else
            {
                // Not a keyword; rewind to parse executable + raw arguments
                pos = savedPos;
                break;
            }
        }

        if (pos >= span.Length)
        {
            return null; // No command after keywords
        }

        var commandTail = span[pos..].ToString();
        var (command, arguments) = SplitExecutableAndArguments(commandTail);

        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var taskName = GenerateTaskName(schedule, command, arguments);

        return new CrontabEntry
        {
            TaskName = taskName,
            Schedule = schedule,
            Command = command,
            Arguments = arguments,
            OriginalLine = line,
            EnableLogging = enableLogging,
            UseS4U = useS4U,
            StartWhenAvailable = startWhenAvailable
        };
    }

    internal static (string Executable, string Arguments) SplitExecutableAndArguments(string commandLine)
    {
        var trimmed = commandLine.Trim();
        if (trimmed.Length == 0)
        {
            return (string.Empty, string.Empty);
        }

        if (trimmed[0] == '"')
        {
            var closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote > 0)
            {
                var exe = trimmed.Substring(1, closingQuote - 1);
                var args = closingQuote + 1 < trimmed.Length
                    ? trimmed[(closingQuote + 1)..].TrimStart()
                    : string.Empty;
                return (exe, args);
            }

            // Unmatched opening quote: treat rest as executable
            return (trimmed[1..], string.Empty);
        }

        int splitIndex = -1;
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (char.IsWhiteSpace(trimmed[i]))
            {
                splitIndex = i;
                break;
            }
        }

        if (splitIndex < 0)
        {
            return (trimmed, string.Empty);
        }

        return (trimmed[..splitIndex], trimmed[(splitIndex + 1)..].TrimStart());
    }

    private static void SkipWhitespace(ReadOnlySpan<char> span, ref int pos)
    {
        while (pos < span.Length && char.IsWhiteSpace(span[pos]))
        {
            pos++;
        }
    }

    private static bool TryReadWhitespaceToken(ReadOnlySpan<char> span, ref int pos, out string token)
    {
        SkipWhitespace(span, ref pos);
        if (pos >= span.Length)
        {
            token = string.Empty;
            return false;
        }

        var start = pos;
        while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
        {
            pos++;
        }

        token = span[start..pos].ToString();
        return true;
    }

    internal static string GenerateTaskName(string schedule, string command, string arguments)
    {
        var content = $"{schedule}|{command}|{arguments}";
        Span<byte> hash = stackalloc byte[32];
        var utf8Bytes = Encoding.UTF8.GetBytes(content);
        SHA256.TryHashData(utf8Bytes, hash, out _);
        var hashString = Convert.ToHexString(hash[..4]);

        var commandName = SanitizeTaskNameSegment(Path.GetFileNameWithoutExtension(command));
        if (string.IsNullOrEmpty(commandName))
        {
            commandName = "task";
        }

        return $"cron-{commandName}-{hashString}";
    }

    private static string SanitizeTaskNameSegment(string segment)
    {
        segment = segment.Trim();
        if (string.IsNullOrEmpty(segment))
        {
            return string.Empty;
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(segment.Length);
        foreach (var c in segment)
        {
            if (c == ' ')
            {
                sb.Append('-');
            }
            else if (Array.IndexOf(invalidChars, c) < 0)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}

public record CrontabParseResult(IReadOnlyList<CrontabEntry> Entries, IReadOnlyList<string> Errors);

public class CrontabEntry
{
    public string TaskName { get; set; } = string.Empty;
    public string Schedule { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public string OriginalLine { get; set; } = string.Empty;
    public bool EnableLogging { get; set; } = false;
    public bool UseS4U { get; set; } = true;  // Default to S4U (no password needed)
    public bool StartWhenAvailable { get; set; } = false;
}
