using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.TaskScheduler;
using Crontab.Commands;

namespace Crontab.Services;

public interface ITaskSchedulerService
{
    IEnumerable<TaskInfo> ListTasks();
    IEnumerable<TaskInfo> GetCronTasks();
    void CreateTask(string name, string command, string arguments, string schedule, string? description = null, bool enableLogging = false, string? password = null, bool useS4U = true, bool startWhenAvailable = false);
    void DeleteTask(string name);
    int SyncCrontab(IEnumerable<CrontabEntry> entries, string? password = null);
    void RemoveAllCronTasks();
    void CreateFolder(string folderPath);
}

public class TaskSchedulerService : ITaskSchedulerService, IDisposable
{
    private const string CrontabFolderPath = "\\Crontab";
    private const int HResultAlreadyExists = unchecked((int)0x800700B7);

    private readonly Lazy<TaskService> _taskService;
    private readonly string _logsDirectory;
    private bool _initialized;

    public TaskSchedulerService()
    {
        _taskService = new Lazy<TaskService>(() => new TaskService());
        _logsDirectory = Path.Combine(CrontabService.GetDefaultCrontabDirectory(), "logs");
    }

    private TaskService Service
    {
        get
        {
            var svc = _taskService.Value;
            if (!_initialized)
            {
                EnsureCrontabFolder(svc);
                Directory.CreateDirectory(_logsDirectory);
                _initialized = true;
            }

            return svc;
        }
    }

    public IEnumerable<TaskInfo> ListTasks()
    {
        var tasks = new List<TaskInfo>();

        foreach (var task in Service.AllTasks)
        {
            using (task)
            {
                tasks.Add(MapToTaskInfo(task));
            }
        }

        return tasks.OrderBy(t => t.Name);
    }

    public void CreateTask(
        string name,
        string command,
        string arguments,
        string schedule,
        string? description = null,
        bool enableLogging = false,
        string? password = null,
        bool useS4U = true,
        bool startWhenAvailable = false)
    {
        using var folder = GetRequiredCrontabFolder();
        using var identity = WindowsIdentity.GetCurrent();
        CreateTaskCore(folder, identity.Name, name, command, arguments, schedule, description, enableLogging, password, useS4U, startWhenAvailable);
    }

    private void CreateTaskCore(
        TaskFolder folder,
        string fullyQualifiedUsername,
        string name,
        string command,
        string arguments,
        string schedule,
        string? description,
        bool enableLogging,
        string? password,
        bool useS4U,
        bool startWhenAvailable)
    {
        using var taskDefinition = Service.NewTask();
        taskDefinition.RegistrationInfo.Description = description ?? $"Task created by crontab: {name}";

        taskDefinition.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        taskDefinition.Settings.StartWhenAvailable = startWhenAvailable;
        taskDefinition.Settings.DisallowStartIfOnBatteries = false;
        taskDefinition.Settings.StopIfGoingOnBatteries = false;
        taskDefinition.Settings.Hidden = true;

        var triggers = CronScheduleParser.Parse(schedule);
        taskDefinition.Triggers.AddRange(triggers);

        var logFile = enableLogging ? Path.Combine(_logsDirectory, $"{name}.log") : null;
        var (wrappedCommand, wrappedArguments) = WrapCommand(command, arguments, logFile);
        taskDefinition.Actions.Add(new ExecAction(wrappedCommand, wrappedArguments, null));

        var logonType = useS4U ? TaskLogonType.S4U : TaskLogonType.Password;

        using var registered = folder.RegisterTaskDefinition(
            name,
            taskDefinition,
            TaskCreation.CreateOrUpdate,
            fullyQualifiedUsername,
            useS4U ? null : password,
            logonType);
    }

    internal static (string Command, string Arguments) WrapCommand(string originalCommand, string originalArguments, string? logFile = null)
    {
        var crontabExe = Environment.ProcessPath ?? "crontab.exe";
        var encodedCommand = ExecuteCommand.EncodeCommand(originalCommand, originalArguments);

        var args = string.IsNullOrWhiteSpace(logFile)
            ? $"--command {encodedCommand}"
            : $"--command {encodedCommand} --log-file \"{logFile}\"";

        return (crontabExe, args);
    }

    public void DeleteTask(string name)
    {
        using var folder = Service.GetFolder(CrontabFolderPath);
        if (folder != null)
        {
            DeleteTaskFromFolder(folder, name);
        }
        else
        {
            Service.RootFolder.DeleteTask(name, false);
        }
    }

    private void DeleteTaskFromFolder(TaskFolder folder, string name)
    {
        try
        {
            folder.DeleteTask(name, true);
        }
        catch (FileNotFoundException)
        {
            Service.RootFolder.DeleteTask(name, false);
        }
    }

    public IEnumerable<TaskInfo> GetCronTasks()
    {
        using var folder = Service.GetFolder(CrontabFolderPath);
        if (folder != null)
        {
            var tasks = new List<TaskInfo>();

            foreach (var task in folder.Tasks)
            {
                using (task)
                {
                    tasks.Add(MapToTaskInfo(task));
                }
            }

            return tasks.OrderBy(t => t.Name);
        }

        var fallbackTasks = new List<TaskInfo>();
        foreach (var task in Service.AllTasks)
        {
            using (task)
            {
                if (task.Name.StartsWith("cron-", StringComparison.Ordinal))
                {
                    fallbackTasks.Add(MapToTaskInfo(task));
                }
            }
        }

        return fallbackTasks.OrderBy(t => t.Name);
    }

    public int SyncCrontab(IEnumerable<CrontabEntry> entries, string? password = null)
    {
        var entriesList = entries.ToList();

        // Validate all schedules up front before modifying Task Scheduler
        foreach (var entry in entriesList)
        {
            CronScheduleParser.Parse(entry.Schedule);
        }

        var errors = new List<string>();
        using var folder = GetRequiredCrontabFolder();
        using var identity = WindowsIdentity.GetCurrent();
        var username = identity.Name;

        var existingTaskNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in folder.Tasks)
        {
            using (task)
            {
                existingTaskNames.Add(task.Name);
            }
        }

        var newTaskNames = new HashSet<string>(entriesList.Select(e => e.TaskName), StringComparer.OrdinalIgnoreCase);

        // Create or update new/existing tasks FIRST so failures don't destroy previous tasks
        var syncedCount = 0;
        foreach (var entry in entriesList)
        {
            try
            {
                CreateTaskCore(
                    folder,
                    username,
                    entry.TaskName,
                    entry.Command,
                    entry.Arguments,
                    entry.Schedule,
                    $"Cron: {entry.Schedule} {entry.Command} {entry.Arguments}".Trim(),
                    entry.EnableLogging,
                    password,
                    entry.UseS4U,
                    entry.StartWhenAvailable);
                syncedCount++;
            }
            catch (Exception ex)
            {
                errors.Add($"Failed to create task '{entry.TaskName}': {ex.Message}");
            }
        }

        // Only delete obsolete tasks if all creations succeeded
        if (errors.Count == 0)
        {
            foreach (var existingName in existingTaskNames)
            {
                if (!newTaskNames.Contains(existingName))
                {
                    try
                    {
                        DeleteTaskFromFolder(folder, existingName);
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Failed to delete task '{existingName}': {ex.Message}");
                    }
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Sync completed with errors:\n{string.Join("\n", errors)}");
        }

        return syncedCount;
    }

    public void RemoveAllCronTasks()
    {
        var errors = new List<string>();
        using var folder = Service.GetFolder(CrontabFolderPath);
        if (folder == null)
        {
            return;
        }

        var taskNames = new List<string>();
        foreach (var task in folder.Tasks)
        {
            using (task)
            {
                taskNames.Add(task.Name);
            }
        }

        foreach (var name in taskNames)
        {
            try
            {
                folder.DeleteTask(name, false);
            }
            catch (Exception ex)
            {
                errors.Add($"Failed to delete task '{name}': {ex.Message}");
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Failed to remove some tasks:\n{string.Join("\n", errors)}");
        }
    }

    public void CreateFolder(string folderPath)
    {
        EnsureFolder(Service, folderPath);
    }

    private TaskFolder GetRequiredCrontabFolder()
    {
        var folder = Service.GetFolder(CrontabFolderPath);
        if (folder == null)
        {
            throw new UnauthorizedAccessException(
                $"Task Scheduler folder '{CrontabFolderPath}' does not exist and could not be created. Please run as administrator.");
        }

        return folder;
    }

    private static void EnsureCrontabFolder(TaskService svc)
    {
        try
        {
            EnsureFolder(svc, CrontabFolderPath);
        }
        catch (UnauthorizedAccessException)
        {
            // Non-admin read-only operations (e.g., crontab -l) may not have permission to create the folder
        }
    }

    private static void EnsureFolder(TaskService svc, string folderPath)
    {
        try
        {
            using var existing = svc.GetFolder(folderPath);
            if (existing != null)
            {
                return;
            }
        }
        catch (FileNotFoundException)
        {
            // Folder does not exist yet
        }

        try
        {
            using var created = svc.RootFolder.CreateFolder(folderPath);
        }
        catch (COMException ex) when (ex.HResult == HResultAlreadyExists)
        {
            // Created concurrently
        }
    }

    private static TaskInfo MapToTaskInfo(Microsoft.Win32.TaskScheduler.Task task)
    {
        return new TaskInfo
        {
            Name = task.Name,
            Path = task.Path,
            Enabled = task.Enabled,
            State = task.State.ToString(),
            LastRunTime = task.LastRunTime,
            NextRunTime = task.NextRunTime
        };
    }

    public void Dispose()
    {
        if (_taskService.IsValueCreated)
        {
            _taskService.Value.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}

public class TaskInfo
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTime LastRunTime { get; set; }
    public DateTime NextRunTime { get; set; }
    public string? Description { get; set; }
}
