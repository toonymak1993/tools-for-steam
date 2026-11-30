using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SteamLoader.App.Infrastructure.Helpers;
using Windows.Management.Deployment;

namespace SteamLoader.App.Infrastructure.SystemTools;

public sealed record StartupAppEntry(
    string Id,
    string Name,
    string Publisher,
    string Command,
    string Group,
    string Scope,
    bool Enabled,
    bool CanChange,
    bool NeedsAdmin);

public sealed record StartupAppsSnapshot(
    IReadOnlyList<StartupAppEntry> Entries,
    int EnabledCount,
    int TotalCount,
    int FailedCount,
    string Message);

public sealed record StartupAppChange(string Id, bool Enabled);

/// <summary>
/// Lists the apps Windows starts at sign-in and switches them on or off the
/// way Task Manager does: Run keys and Startup folders through
/// <c>Explorer\StartupApproved</c>, Store apps through their startup task
/// state, plus third-party sign-in tasks. Nothing is deleted, so every entry
/// can be switched back on. Tools for Steam and Steam are never listed.
/// </summary>
public sealed class WindowsStartupAppsService
{
    public const string GroupApps = "apps";
    public const string GroupStore = "store";
    public const string GroupTasks = "tasks";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string StoreTaskStateKeyPath =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    private const int TaskTriggerLogon = 9;
    private const int TaskActionExecute = 0;
    private const int TaskEnumHidden = 1;
    private const int AccessDeniedHResult = unchecked((int)0x80070005);

    // Store startup task states (Windows.ApplicationModel.StartupTaskState).
    private const int StoreDisabled = 0;
    private const int StoreDisabledByUser = 1;
    private const int StoreEnabled = 2;
    private const int StoreEnabledByPolicy = 4;

    private static readonly Regex OwnExecutablePattern = new(
        @"(toolsforsteam|steamloader)\.exe",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SteamPattern = new(
        @"((^|[\\/""\s])steam\.exe|steam://)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TaskSidSuffixPattern = new(
        @"[\s\-_]*S-1-5-[0-9\-]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] ScriptHosts =
    [
        "rundll32.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe",
        "mshta.exe", "explorer.exe", "conhost.exe", "msiexec.exe"
    ];

    private readonly object _gate = new();
    private readonly Action<string>? _log;

    public WindowsStartupAppsService(Action<string>? log = null)
    {
        _log = log;
    }

    public StartupAppsSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return BuildSnapshot(ReadEntries(), 0, string.Empty);
        }
    }

    /// <summary>
    /// Applies the changes. Entries in the machine-wide registry or protected
    /// tasks are collected and applied by one elevated TFS process, so Windows
    /// shows at most one admin prompt per request.
    /// </summary>
    public StartupAppsSnapshot SetEnabled(IReadOnlyList<StartupAppChange> changes)
    {
        lock (_gate)
        {
            var entries = ReadEntries().ToDictionary(entry => entry.Entry.Id, StringComparer.OrdinalIgnoreCase);
            var elevated = IsElevated();
            var needsAdmin = new List<StartupAppChange>();
            var failed = 0;
            var message = string.Empty;

            foreach (var change in changes)
            {
                if (!entries.TryGetValue(change.Id, out var item) || !item.Entry.CanChange)
                {
                    failed += 1;
                    continue;
                }

                if (item.Entry.Enabled == change.Enabled)
                {
                    continue;
                }

                if (item.Entry.NeedsAdmin && !elevated)
                {
                    needsAdmin.Add(change);
                    continue;
                }

                try
                {
                    Apply(item.Location, change.Enabled);
                    _log?.Invoke($"startup app {(change.Enabled ? "enabled" : "disabled")} id={change.Id}");
                }
                catch (Exception exception) when (!elevated && IsAccessDenied(exception))
                {
                    needsAdmin.Add(change);
                }
                catch (Exception exception)
                {
                    failed += 1;
                    _log?.Invoke($"startup app change failed id={change.Id} error={exception.Message}");
                }
            }

            if (needsAdmin.Count > 0)
            {
                var result = WindowsStartupAppsElevatedWorker.Request(needsAdmin);
                failed += result.FailedCount;
                message = result.Message;
                _log?.Invoke(
                    $"startup app elevated request count={needsAdmin.Count} failed={result.FailedCount} message={result.Message}");
            }

            return BuildSnapshot(ReadEntries(), failed, message);
        }
    }

    public StartupAppsSnapshot DisableAll()
    {
        List<StartupAppChange> changes;
        lock (_gate)
        {
            changes = ReadEntries()
                .Where(item => item.Entry.CanChange && item.Entry.Enabled)
                .Select(item => new StartupAppChange(item.Entry.Id, false))
                .ToList();
        }

        return changes.Count == 0 ? GetSnapshot() : SetEnabled(changes);
    }

    /// <summary>Runs inside the elevated worker; re-reads every entry so only known startup entries change.</summary>
    internal int ApplyElevated(IReadOnlyList<StartupAppChange> changes)
    {
        lock (_gate)
        {
            var entries = ReadEntries().ToDictionary(entry => entry.Entry.Id, StringComparer.OrdinalIgnoreCase);
            var failed = 0;
            foreach (var change in changes)
            {
                if (!entries.TryGetValue(change.Id, out var item) || !item.Entry.CanChange)
                {
                    failed += 1;
                    continue;
                }

                try
                {
                    Apply(item.Location, change.Enabled);
                }
                catch
                {
                    failed += 1;
                }
            }

            return failed;
        }
    }

    private static StartupAppsSnapshot BuildSnapshot(IReadOnlyList<StartupItem> items, int failed, string message)
    {
        var entries = items
            .Select(item => item.Entry)
            .OrderBy(entry => GroupOrder(entry.Group))
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return new StartupAppsSnapshot(
            entries,
            entries.Count(entry => entry.Enabled),
            entries.Count,
            failed,
            message);
    }

    private static int GroupOrder(string group) => group switch
    {
        GroupApps => 0,
        GroupStore => 1,
        _ => 2
    };

    private List<StartupItem> ReadEntries()
    {
        var items = new List<StartupItem>();
        var elevated = IsElevated();
        Collect(items, () => ReadRunKey(RegistryHive.CurrentUser, RegistryView.Registry64, "Run", "run-user", "user", needsAdmin: false));
        Collect(items, () => ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry64, "Run", "run-machine", "machine", !elevated));
        Collect(items, () => ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry32, "Run32", "run-machine32", "machine", !elevated));
        Collect(items, () => ReadStartupFolder(Environment.SpecialFolder.Startup, RegistryHive.CurrentUser, "folder-user", "user", needsAdmin: false));
        Collect(items, () => ReadStartupFolder(Environment.SpecialFolder.CommonStartup, RegistryHive.LocalMachine, "folder-machine", "machine", !elevated));
        Collect(items, ReadStoreStartupTasks);
        Collect(items, ReadSignInTasks);

        // The same command can sit in two places (for example a Run value and
        // a sign-in task); both stay listed because both start it.
        return items;
    }

    private void Collect(List<StartupItem> items, Func<IEnumerable<StartupItem>> reader)
    {
        try
        {
            items.AddRange(reader());
        }
        catch (Exception exception)
        {
            _log?.Invoke($"startup app source failed error={exception.Message}");
        }
    }

    private static IEnumerable<StartupItem> ReadRunKey(
        RegistryHive hive,
        RegistryView view,
        string approvedSubKey,
        string idPrefix,
        string scope,
        bool needsAdmin)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using var runKey = baseKey.OpenSubKey(RunKeyPath, writable: false);
        if (runKey is null)
        {
            return [];
        }

        var items = new List<StartupItem>();
        foreach (var valueName in runKey.GetValueNames())
        {
            if (string.IsNullOrWhiteSpace(valueName) ||
                runKey.GetValue(valueName) is not string command ||
                string.IsNullOrWhiteSpace(command) ||
                IsProtected(valueName, command))
            {
                continue;
            }

            var (name, publisher) = DescribeCommand(command, valueName);
            var location = StartupLocation.Approved(hive, approvedSubKey, valueName);
            items.Add(new StartupItem(
                new StartupAppEntry(
                    $"{idPrefix}:{valueName}",
                    name,
                    publisher,
                    command,
                    GroupApps,
                    scope,
                    IsApproved(location),
                    CanChange: true,
                    needsAdmin),
                location));
        }

        return items;
    }

    private static IEnumerable<StartupItem> ReadStartupFolder(
        Environment.SpecialFolder folder,
        RegistryHive hive,
        string idPrefix,
        string scope,
        bool needsAdmin)
    {
        var folderPath = Environment.GetFolderPath(folder);
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return [];
        }

        var items = new List<StartupItem>();
        foreach (var filePath in Directory.EnumerateFiles(folderPath))
        {
            var fileName = Path.GetFileName(filePath);
            if (string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                IsProtected(fileName, filePath))
            {
                continue;
            }

            var location = StartupLocation.Approved(hive, "StartupFolder", fileName);
            items.Add(new StartupItem(
                new StartupAppEntry(
                    $"{idPrefix}:{fileName}",
                    Path.GetFileNameWithoutExtension(fileName),
                    string.Empty,
                    filePath,
                    GroupApps,
                    scope,
                    IsApproved(location),
                    CanChange: true,
                    needsAdmin),
                location));
        }

        return items;
    }

    private static IEnumerable<StartupItem> ReadStoreStartupTasks()
    {
        using var root = Registry.CurrentUser.OpenSubKey(StoreTaskStateKeyPath, writable: false);
        if (root is null)
        {
            return [];
        }

        var items = new List<StartupItem>();
        var packageManager = new PackageManager();
        foreach (var familyName in root.GetSubKeyNames())
        {
            if (familyName.StartsWith("ToolsForSteam.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var packageKey = root.OpenSubKey(familyName, writable: false);
            if (packageKey is null)
            {
                continue;
            }

            var tasks = new List<(string TaskId, int State)>();
            foreach (var taskId in packageKey.GetSubKeyNames())
            {
                using var taskKey = packageKey.OpenSubKey(taskId, writable: false);
                if (taskKey?.GetValue("State") is int state)
                {
                    tasks.Add((taskId, state));
                }
            }

            if (tasks.Count == 0)
            {
                continue;
            }

            // Stale keys of removed apps stay behind; list only installed packages.
            var (displayName, publisher) = DescribePackage(packageManager, familyName);
            if (displayName is null)
            {
                continue;
            }

            foreach (var (taskId, state) in tasks)
            {
                items.Add(new StartupItem(
                    new StartupAppEntry(
                        $"store:{familyName}/{taskId}",
                        tasks.Count > 1 ? $"{displayName} ({taskId})" : displayName,
                        publisher,
                        familyName,
                        GroupStore,
                        "user",
                        state is StoreEnabled or StoreEnabledByPolicy,
                        CanChange: state is StoreDisabled or StoreDisabledByUser or StoreEnabled,
                        NeedsAdmin: false),
                    StartupLocation.Store(familyName, taskId)));
            }
        }

        return items;
    }

    private static (string? DisplayName, string Publisher) DescribePackage(PackageManager packageManager, string familyName)
    {
        try
        {
            foreach (var package in packageManager.FindPackagesForUser(string.Empty, familyName))
            {
                var displayName = SafeRead(() => package.DisplayName);
                if (string.IsNullOrWhiteSpace(displayName) || displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                {
                    displayName = package.Id.Name;
                }

                return (displayName, SafeRead(() => package.PublisherDisplayName) ?? string.Empty);
            }
        }
        catch
        {
        }

        return (null, string.Empty);
    }

    private static IEnumerable<StartupItem> ReadSignInTasks()
    {
        var items = new List<StartupItem>();
        object? serviceObject = null;
        try
        {
            var serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null)
            {
                return items;
            }

            serviceObject = Activator.CreateInstance(serviceType);
            if (serviceObject is null)
            {
                return items;
            }

            dynamic service = serviceObject;
            service.Connect();
            WalkTaskFolder((object)service.GetFolder("\\"), items, depth: 0);
        }
        finally
        {
            if (serviceObject is not null && Marshal.IsComObject(serviceObject))
            {
                Marshal.FinalReleaseComObject(serviceObject);
            }
        }

        return items;
    }

    private static void WalkTaskFolder(dynamic folder, List<StartupItem> items, int depth)
    {
        string folderPath = folder.Path;
        // Windows' own maintenance tasks live under \Microsoft and are not apps.
        if (folderPath.Equals("\\Microsoft", StringComparison.OrdinalIgnoreCase) ||
            folderPath.StartsWith("\\Microsoft\\", StringComparison.OrdinalIgnoreCase) ||
            folderPath.Equals("\\ToolsForSteam", StringComparison.OrdinalIgnoreCase) ||
            depth > 8)
        {
            return;
        }

        dynamic tasks = folder.GetTasks(TaskEnumHidden);
        int taskCount = tasks.Count;
        for (var index = 1; index <= taskCount; index++)
        {
            try
            {
                StartupItem? item = ReadSignInTask((object)tasks[index]);
                if (item is not null)
                {
                    items.Add(item);
                }
            }
            catch
            {
                // A task Windows cannot read for this user is skipped.
            }
        }

        dynamic folders = folder.GetFolders(0);
        int folderCount = folders.Count;
        for (var index = 1; index <= folderCount; index++)
        {
            try
            {
                WalkTaskFolder((object)folders[index], items, depth + 1);
            }
            catch
            {
            }
        }
    }

    private static StartupItem? ReadSignInTask(dynamic task)
    {
        string taskName = task.Name;
        string taskPath = task.Path;
        dynamic definition = task.Definition;

        if (!HasSignInTrigger((object)definition.Triggers))
        {
            return null;
        }

        string executable = string.Empty;
        string arguments = string.Empty;
        dynamic actions = definition.Actions;
        int actionCount = actions.Count;
        for (var index = 1; index <= actionCount; index++)
        {
            dynamic action = actions[index];
            if ((int)action.Type == TaskActionExecute)
            {
                executable = (string?)action.Path ?? string.Empty;
                arguments = (string?)action.Arguments ?? string.Empty;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(executable))
        {
            return null;
        }

        var command = string.IsNullOrWhiteSpace(arguments)
            ? executable
            : $"{executable} {arguments}";
        if (taskName.StartsWith("Tools for Steam", StringComparison.OrdinalIgnoreCase) ||
            IsProtected(taskName, command))
        {
            return null;
        }

        // Per-user tasks often end in the account SID ("... S-1-5-21-...").
        var readableTaskName = TaskSidSuffixPattern.Replace(taskName, string.Empty).Trim();
        var (name, publisher) = DescribeCommand(executable, readableTaskName.Length > 0 ? readableTaskName : taskName);
        var folderPath = taskPath.Length > taskName.Length
            ? taskPath[..^taskName.Length].TrimEnd('\\')
            : string.Empty;
        return new StartupItem(
            new StartupAppEntry(
                $"task:{taskPath}",
                name,
                publisher,
                command,
                GroupTasks,
                "task",
                (bool)task.Enabled,
                CanChange: true,
                NeedsAdmin: false),
            StartupLocation.Task(string.IsNullOrEmpty(folderPath) ? "\\" : folderPath, taskName));
    }

    private static bool HasSignInTrigger(dynamic triggers)
    {
        int count = triggers.Count;
        for (var index = 1; index <= count; index++)
        {
            dynamic trigger = triggers[index];
            if ((int)trigger.Type != TaskTriggerLogon || !(bool)trigger.Enabled)
            {
                continue;
            }

            // A sign-in trigger bound to another account never runs for this user.
            string userId = (string?)trigger.UserId ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userId) || IsCurrentUser(userId))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCurrentUser(string userId)
    {
        var userName = Environment.UserName;
        if (userId.Equals(userName, StringComparison.OrdinalIgnoreCase) ||
            userId.EndsWith("\\" + userName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return string.Equals(identity.User?.Value, userId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsProtected(string name, string command)
    {
        return OwnExecutablePattern.IsMatch(command) ||
            SteamPattern.IsMatch(command) ||
            name.Equals(SteamLoaderRuntime.AutostartValueName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SteamLoader", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SteamTools", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Name, string Publisher) DescribeCommand(string command, string fallbackName)
    {
        var executable = ResolveExecutablePath(command);
        if (string.IsNullOrWhiteSpace(executable) ||
            ScriptHosts.Contains(Path.GetFileName(executable), StringComparer.OrdinalIgnoreCase))
        {
            return (fallbackName, string.Empty);
        }

        try
        {
            if (File.Exists(executable))
            {
                var info = FileVersionInfo.GetVersionInfo(executable);
                var description = info.FileDescription?.Trim();
                if (string.IsNullOrWhiteSpace(description) || description.Length > 60)
                {
                    description = info.ProductName?.Trim();
                }

                return (
                    string.IsNullOrWhiteSpace(description) || description.Length > 60 ? fallbackName : description,
                    info.CompanyName?.Trim() ?? string.Empty);
            }
        }
        catch
        {
        }

        return (fallbackName, string.Empty);
    }

    internal static string ResolveExecutablePath(string command)
    {
        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.StartsWith('"'))
        {
            var closing = text.IndexOf('"', 1);
            return closing > 1 ? text[1..closing] : text.Trim('"');
        }

        var exeIndex = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIndex > 0)
        {
            return text[..(exeIndex + 4)];
        }

        var space = text.IndexOf(' ');
        return space > 0 ? text[..space] : text;
    }

    private static bool IsApproved(StartupLocation location)
    {
        using var baseKey = RegistryKey.OpenBaseKey(location.Hive, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey($@"{ApprovedKeyPath}\{location.ApprovedSubKey}", writable: false);
        return IsApprovedValue(key?.GetValue(location.ValueName) as byte[]);
    }

    /// <summary>Task Manager's format: an odd first byte means disabled; a missing value means enabled.</summary>
    internal static bool IsApprovedValue(byte[]? value) =>
        value is not { Length: > 0 } || (value[0] & 1) == 0;

    internal static byte[] CreateApprovedValue(bool enabled, DateTime utcNow)
    {
        var value = new byte[12];
        if (enabled)
        {
            value[0] = 0x02;
            return value;
        }

        value[0] = 0x03;
        BitConverter.GetBytes(utcNow.ToFileTimeUtc()).CopyTo(value, 4);
        return value;
    }

    private static void Apply(StartupLocation location, bool enabled)
    {
        switch (location.Kind)
        {
            case StartupLocationKind.Approved:
            {
                using var baseKey = RegistryKey.OpenBaseKey(location.Hive, RegistryView.Registry64);
                using var key = baseKey.CreateSubKey($@"{ApprovedKeyPath}\{location.ApprovedSubKey}", writable: true)
                    ?? throw new InvalidOperationException("The startup approval key could not be opened.");
                key.SetValue(location.ValueName, CreateApprovedValue(enabled, DateTime.UtcNow), RegistryValueKind.Binary);
                return;
            }

            case StartupLocationKind.Store:
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                        $@"{StoreTaskStateKeyPath}\{location.ValueName}\{location.ApprovedSubKey}",
                        writable: true)
                    ?? throw new InvalidOperationException("The Store app startup task is gone.");
                key.SetValue("State", enabled ? StoreEnabled : StoreDisabledByUser, RegistryValueKind.DWord);
                return;
            }

            case StartupLocationKind.Task:
                SetTaskEnabled(location.ApprovedSubKey, location.ValueName, enabled);
                return;
        }
    }

    private static void SetTaskEnabled(string folderPath, string taskName, bool enabled)
    {
        var serviceType = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("Windows Task Scheduler is not available.");
        var serviceObject = Activator.CreateInstance(serviceType)
            ?? throw new InvalidOperationException("Windows Task Scheduler could not be started.");
        try
        {
            dynamic service = serviceObject;
            service.Connect();
            dynamic folder = service.GetFolder(folderPath);
            dynamic task = folder.GetTask(taskName);
            task.Enabled = enabled;
        }
        finally
        {
            if (Marshal.IsComObject(serviceObject))
            {
                Marshal.FinalReleaseComObject(serviceObject);
            }
        }
    }

    private static bool IsAccessDenied(Exception exception) =>
        exception is UnauthorizedAccessException or SecurityException ||
        exception.HResult == AccessDeniedHResult ||
        (exception.InnerException is not null && IsAccessDenied(exception.InnerException));

    private static bool IsElevated() => ElevatedHelperTaskService.IsCurrentProcessElevated();

    private static string? SafeRead(Func<string> read)
    {
        try
        {
            return read();
        }
        catch
        {
            return null;
        }
    }

    private enum StartupLocationKind
    {
        Approved,
        Store,
        Task
    }

    /// <summary>
    /// Where the on/off state lives. Approved: hive + StartupApproved subkey +
    /// value name. Store: package family (ValueName) + task id (ApprovedSubKey).
    /// Task: folder path (ApprovedSubKey) + task name (ValueName).
    /// </summary>
    private sealed record StartupLocation(
        StartupLocationKind Kind,
        RegistryHive Hive,
        string ApprovedSubKey,
        string ValueName)
    {
        public static StartupLocation Approved(RegistryHive hive, string subKey, string valueName) =>
            new(StartupLocationKind.Approved, hive, subKey, valueName);

        public static StartupLocation Store(string familyName, string taskId) =>
            new(StartupLocationKind.Store, RegistryHive.CurrentUser, taskId, familyName);

        public static StartupLocation Task(string folderPath, string taskName) =>
            new(StartupLocationKind.Task, RegistryHive.CurrentUser, folderPath, taskName);
    }

    private sealed record StartupItem(StartupAppEntry Entry, StartupLocation Location);
}

/// <summary>
/// One short elevated relaunch of TFS that applies machine-wide startup
/// changes (all-users Run keys and Startup folder, tasks owned by an admin).
/// The worker re-reads the entries itself and only switches known ones.
/// </summary>
internal static class WindowsStartupAppsElevatedWorker
{
    public const string ElevatedArgument = "--set-startup-apps-elevated";
    private static readonly TimeSpan PromptTimeout = TimeSpan.FromMinutes(2);

    public sealed record Result(int FailedCount, string Message);

    public static Result Request(IReadOnlyList<StartupAppChange> changes)
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return new Result(changes.Count, "Administrator rights are needed, but TFS could not restart itself elevated.");
        }

        var token = Guid.NewGuid().ToString("N");
        var requestPath = GetPath(token, "request");
        var resultPath = GetPath(token, "result");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(requestPath)!);
            File.WriteAllText(requestPath, JsonSerializer.Serialize(changes));

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = $"{ElevatedArgument} {token}",
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });

            if (process is null)
            {
                return new Result(changes.Count, "The Windows admin prompt could not be opened.");
            }

            if (!process.WaitForExit(PromptTimeout))
            {
                return new Result(changes.Count, "The Windows admin prompt was not answered in time.");
            }

            if (File.Exists(resultPath) &&
                JsonSerializer.Deserialize<WorkerResult>(File.ReadAllText(resultPath)) is { } result)
            {
                return result.Error.Length > 0
                    ? new Result(changes.Count, result.Error)
                    : new Result(result.FailedCount, result.FailedCount > 0
                        ? "Some apps could not be changed."
                        : string.Empty);
            }

            return new Result(changes.Count, "The elevated change did not report back.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            return new Result(changes.Count, "The Windows admin prompt was cancelled. Apps for all users were not changed.");
        }
        catch (Exception exception)
        {
            return new Result(changes.Count, exception.Message);
        }
        finally
        {
            TryDelete(requestPath);
            TryDelete(resultPath);
        }
    }

    public static bool TryParseArguments(string[] args, out string token)
    {
        token = string.Empty;
        var index = Array.FindIndex(args, argument =>
            string.Equals(argument, ElevatedArgument, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || index + 1 >= args.Length || !Regex.IsMatch(args[index + 1], "^[0-9a-f]{32}$"))
        {
            return index >= 0;
        }

        token = args[index + 1];
        return true;
    }

    public static int RunElevated(string token)
    {
        if (token.Length == 0)
        {
            return 1;
        }

        var error = string.Empty;
        var failed = 0;
        try
        {
            if (!ElevatedHelperTaskService.IsCurrentProcessElevated())
            {
                error = "The startup apps worker did not receive administrator rights.";
                return 1;
            }

            var changes = JsonSerializer.Deserialize<List<StartupAppChange>>(
                File.ReadAllText(GetPath(token, "request"))) ?? [];
            failed = new WindowsStartupAppsService().ApplyElevated(changes);
            return 0;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return 1;
        }
        finally
        {
            try
            {
                File.WriteAllText(
                    GetPath(token, "result"),
                    JsonSerializer.Serialize(new WorkerResult(failed, error)));
            }
            catch
            {
            }
        }
    }

    private static string GetPath(string token, string kind) =>
        Path.Combine(Path.GetTempPath(), "ToolsForSteam", "startup-apps", $"{token}.{kind}.json");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private sealed record WorkerResult(int FailedCount, string Error);
}
