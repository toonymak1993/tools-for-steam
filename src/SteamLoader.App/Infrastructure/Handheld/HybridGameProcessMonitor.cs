using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamLoader.App.Infrastructure.Handheld;

/// <summary>A running process that belongs to an app profile ("exe:" key).</summary>
internal sealed record RunningProfileExecutable(int ProcessId, string ExecutablePath);

/// <summary>
/// Finds the game whose profile should be in effect. Only a game's launch counts, never the
/// foreground window: switching windows (alt-tab, the QAM, a browser) must not touch the TDP.
/// Steam games (and non-Steam shortcuts) come from Steam's own launch log; apps the user added
/// a profile for by hand count while their process runs. A detected game stays the current
/// game until its process exits.
/// </summary>
internal sealed class HybridGameProcessMonitor
{
    private readonly SteamGameProcessMonitor? _steamMonitor;
    private readonly Func<IReadOnlyList<HandheldGameTdpProfile>> _executableProfiles;
    private readonly Func<IReadOnlyCollection<string>, IReadOnlyList<RunningProfileExecutable>> _findRunning;
    private readonly Func<int, bool> _isProcessAlive;
    private HandheldRunningGame? _lastProfileApp;

    public HybridGameProcessMonitor(string? steamRootPath, Func<IReadOnlyList<HandheldGameTdpProfile>>? executableProfiles = null)
        : this(
            string.IsNullOrWhiteSpace(steamRootPath) ? null : new SteamGameProcessMonitor(steamRootPath),
            executableProfiles ?? (() => []),
            FindRunningExecutables,
            IsProcessAlive)
    {
    }

    internal HybridGameProcessMonitor(
        SteamGameProcessMonitor? steamMonitor,
        Func<IReadOnlyList<HandheldGameTdpProfile>> executableProfiles,
        Func<IReadOnlyCollection<string>, IReadOnlyList<RunningProfileExecutable>> findRunning,
        Func<int, bool> isProcessAlive)
    {
        _steamMonitor = steamMonitor;
        _executableProfiles = executableProfiles;
        _findRunning = findRunning;
        _isProcessAlive = isProcessAlive;
    }

    /// <summary>Profile key of an executable, shared by the monitor and "add profile".</summary>
    internal static string KeyForExecutable(string executablePath)
    {
        var normalized = NormalizeExecutablePath(executablePath);
        return string.IsNullOrWhiteSpace(normalized) ? string.Empty : $"exe:{normalized.ToLowerInvariant()}";
    }

    public HandheldRunningGame? Poll()
    {
        var steamGame = _steamMonitor?.Poll();
        if (steamGame is not null)
        {
            _lastProfileApp = null;
            return steamGame;
        }

        // Once a profiled app was started it stays the game until it exits.
        if (_lastProfileApp is not null && _isProcessAlive(_lastProfileApp.ProcessId))
        {
            return _lastProfileApp;
        }

        _lastProfileApp = FindStartedProfileApp();
        return _lastProfileApp;
    }

    private HandheldRunningGame? FindStartedProfileApp()
    {
        var profiles = new Dictionary<string, HandheldGameTdpProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in _executableProfiles())
        {
            var path = ProfileExecutablePath(profile);
            if (path.Length > 0)
            {
                profiles.TryAdd(KeyForExecutable(path), profile with { ExecutablePath = path });
            }
        }

        if (profiles.Count == 0)
        {
            return null;
        }

        var paths = profiles.Values.Select(profile => profile.ExecutablePath).ToArray();
        foreach (var running in _findRunning(paths))
        {
            if (profiles.TryGetValue(KeyForExecutable(running.ExecutablePath), out var profile))
            {
                var title = string.IsNullOrWhiteSpace(profile.Title)
                    ? Path.GetFileNameWithoutExtension(profile.ExecutablePath)
                    : profile.Title.Trim();
                return new HandheldRunningGame(profile.Key, string.Empty, title, profile.ExecutablePath, running.ProcessId);
            }
        }

        return null;
    }

    private static string ProfileExecutablePath(HandheldGameTdpProfile profile)
    {
        if (!profile.Key.StartsWith("exe:", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var path = string.IsNullOrWhiteSpace(profile.ExecutablePath) ? profile.Key["exe:".Length..] : profile.ExecutablePath;
        return NormalizeExecutablePath(path);
    }

    private static string NormalizeExecutablePath(string path)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Running processes started from one of the given executables. Only processes whose name
    /// matches a profiled exe are opened, so the scan stays cheap.
    /// </summary>
    private static IReadOnlyList<RunningProfileExecutable> FindRunningExecutables(IReadOnlyCollection<string> executablePaths)
    {
        var names = executablePaths
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<RunningProfileExecutable>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (!names.Contains(process.ProcessName))
                    {
                        continue;
                    }

                    var path = QueryExecutablePath((uint)process.Id);
                    if (path.Length > 0)
                    {
                        found.Add(new RunningProfileExecutable(process.Id, path));
                    }
                }
                catch
                {
                    // A process that exits while we look at it is simply skipped.
                }
            }
        }

        return found;
    }

    private static string QueryExecutablePath(uint processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            var builder = new StringBuilder(1024);
            var size = builder.Capacity;
            return QueryFullProcessImageNameW(process, 0, builder, ref size) ? builder.ToString(0, size) : string.Empty;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
