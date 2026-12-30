using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Parsing;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Crontab.Commands;
using Crontab.Services;

namespace Crontab;

class Program
{
    static async Task<int> Main(string[] args)
    {
        // Fast-path internal scheduled task execution to avoid DI, System.CommandLine,
        // admin checks, and Task Scheduler COM initialization overhead on every job run.
        if (TryExtractInternalCommandArgs(args, out var command, out var logFile))
        {
            return await new ExecuteCommand().ExecuteTaskAsync(command, logFile);
        }

        // Enable UTF-8 encoding for emoji support
        Console.OutputEncoding = Encoding.UTF8;

        // Check if running as administrator (required for S4U authentication which is default)
        if (!IsRunningAsAdministrator())
        {
            AnsiConsole.MarkupLine("[yellow]Warning: Not running as administrator[/]");
            AnsiConsole.MarkupLine("[yellow]S4U authentication (default) requires administrator privileges.[/]");
            AnsiConsole.MarkupLine("[dim]Please run this application as administrator, or use 'sudo crontab' if available.[/]");
            AnsiConsole.WriteLine();
        }

        using var serviceProvider = SetupIoC();

        var crontabCommand = serviceProvider.GetRequiredService<CrontabCommand>();
        var rootCommand = crontabCommand.CreateCommand();

        var parser = new CommandLineBuilder(rootCommand)
            .UseVersionOption()
            .UseHelp()
            .UseEnvironmentVariableDirective()
            .UseParseDirective()
            .UseSuggestDirective()
            .RegisterWithDotnetSuggest()
            .UseTypoCorrections()
            .UseParseErrorReporting()
            .UseExceptionHandler()
            .CancelOnProcessTermination()
            .Build();

        return await parser.InvokeAsync(args);
    }

    internal static bool TryExtractInternalCommandArgs(string[] args, out string command, out string? logFile)
    {
        command = string.Empty;
        logFile = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--command", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-c", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length)
                {
                    command = args[++i];
                }
            }
            else if (arg.StartsWith("--command=", StringComparison.OrdinalIgnoreCase))
            {
                command = arg[10..];
            }
            else if (arg.StartsWith("-c=", StringComparison.OrdinalIgnoreCase))
            {
                command = arg[3..];
            }
            else if (arg.Equals("--log-file", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length)
                {
                    logFile = args[++i];
                }
            }
            else if (arg.StartsWith("--log-file=", StringComparison.OrdinalIgnoreCase))
            {
                logFile = arg[11..];
            }
        }

        return !string.IsNullOrWhiteSpace(command);
    }

    private static ServiceProvider SetupIoC()
    {
        var services = new ServiceCollection();

        services.AddSingleton<ITaskSchedulerService, TaskSchedulerService>();
        services.AddSingleton<ICrontabService, CrontabService>();
        services.AddSingleton<ICredentialService, CredentialService>();

        services.AddSingleton<CrontabCommand>();
        services.AddSingleton<ExecuteCommand>();

        return services.BuildServiceProvider();
    }

    private static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
