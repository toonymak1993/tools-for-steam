using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamLoader.App.Services;

/// <summary>
/// SaveOverlay: when Steam opens (or is asked to open) the Big Picture side menu
/// (STEAM menu or Quick Access) while the Big Picture window is not in front,
/// Steam's own SetForegroundWindow is refused by the Windows foreground lock
/// (Steam reads the controller through its own HID stack, so it never owns the
/// "last input event"). The menu then opens behind whatever window is active and
/// only the taskbar flashes. This service takes over the foreground hand-off:
/// it lifts the lock for Tools for Steam, brings the Big Picture window to the
/// front and keeps verifying it for a short time, reclaiming it if another
/// window grabs focus back while the menu is still open.
/// </summary>
public sealed class SaveOverlayService
{
    private static readonly TimeSpan ClaimBudget = TimeSpan.FromMilliseconds(1600);
    private static readonly TimeSpan HoldVerification = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan MinimumClaimSpacing = TimeSpan.FromMilliseconds(250);

    private readonly Func<bool> _isEnabled;
    private readonly string _logPath;
    private readonly SemaphoreSlim _claimGate = new(1, 1);
    private readonly object _stateGate = new();
    private DateTime _lastClaimFinishedUtc = DateTime.MinValue;
    private SaveOverlayClaimResult? _lastResult;
    private int _claimCount;
    private int _successCount;

    public SaveOverlayService(Func<bool> isEnabled, string logPath)
    {
        _isEnabled = isEnabled;
        _logPath = logPath;
    }

    public SaveOverlayState GetState()
    {
        lock (_stateGate)
        {
            return new SaveOverlayState(
                Enabled: SafeIsEnabled(),
                Claims: _claimCount,
                Successes: _successCount,
                LastResult: _lastResult);
        }
    }

    /// <summary>
    /// Brings Steam's Big Picture window to the foreground for an opening side
    /// menu. <paramref name="menu"/> is "main", "quick-access" or "unknown";
    /// <paramref name="reason"/> describes the trigger (diagnostics only).
    /// </summary>
    public async Task<SaveOverlayClaimResult> ClaimAsync(
        string? menu,
        string? reason,
        CancellationToken cancellationToken,
        string? target = null,
        int gameProcessId = 0)
    {
        menu = NormalizeToken(menu, "unknown");
        reason = NormalizeToken(reason, "request");
        var gameTarget = string.Equals(target?.Trim(), "game", StringComparison.OrdinalIgnoreCase);
        if (gameTarget)
        {
            // In-game overlay: the overlay is drawn inside the game, so the game
            // window (not Big Picture) has to be in front.
            if (gameProcessId <= 0)
            {
                return new SaveOverlayClaimResult(false, "game-pid-missing", $"game:{menu}", reason, 0, 0, string.Empty);
            }

            menu = $"game:{menu}";
        }

        if (!SafeIsEnabled())
        {
            return Remember(new SaveOverlayClaimResult(false, "disabled", menu, reason, 0, 0, string.Empty), log: false);
        }

        // One claim at a time; a second request while one is running is
        // already covered by the running claim's verification window.
        if (!await _claimGate.WaitAsync(0, cancellationToken))
        {
            return new SaveOverlayClaimResult(false, "claim-in-progress", menu, reason, 0, 0, string.Empty);
        }

        try
        {
            var sinceLast = DateTime.UtcNow - _lastClaimFinishedUtc;
            if (sinceLast < MinimumClaimSpacing && sinceLast >= TimeSpan.Zero)
            {
                await Task.Delay(MinimumClaimSpacing - sinceLast, cancellationToken);
            }

            var result = await Task.Run(
                () => gameTarget
                    ? ClaimGameCore(gameProcessId, menu, reason, cancellationToken)
                    : ClaimCore(menu, reason, cancellationToken),
                cancellationToken);
            return Remember(result, log: true);
        }
        finally
        {
            _lastClaimFinishedUtc = DateTime.UtcNow;
            _claimGate.Release();
        }
    }

    private SaveOverlayClaimResult ClaimCore(string menu, string reason, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var window = SaveOverlayForegroundClaimer.FindBigPictureWindow();
        if (window == 0)
        {
            return new SaveOverlayClaimResult(false, "no-big-picture-window", menu, reason, 0, stopwatch.ElapsedMilliseconds, string.Empty);
        }

        var foreground = SaveOverlayForegroundClaimer.GetForeground();
        if (foreground == window && !SaveOverlayForegroundClaimer.IsMinimized(window))
        {
            return new SaveOverlayClaimResult(true, "already-foreground", menu, reason, 0, stopwatch.ElapsedMilliseconds, string.Empty);
        }

        var foregroundInfo = SaveOverlayForegroundClaimer.DescribeWindow(foreground);
        if (IsGameWithNativeOverlay(foreground))
        {
            // The game in front renders Steam's in-game overlay itself; pulling
            // Big Picture over it would hide that overlay instead of showing it.
            return new SaveOverlayClaimResult(false, "native-overlay-game-foreground", menu, reason, 0, stopwatch.ElapsedMilliseconds, foregroundInfo);
        }

        var attempts = 0;
        var lastMethod = string.Empty;
        while (stopwatch.Elapsed < ClaimBudget && !cancellationToken.IsCancellationRequested)
        {
            attempts++;
            lastMethod = SaveOverlayForegroundClaimer.TryClaim(window);
            if (string.IsNullOrEmpty(lastMethod))
            {
                Thread.Sleep(60);
                continue;
            }

            // Verify that Big Picture keeps the foreground: the original
            // window (or a shell reaction to the button press) may take it back.
            var held = true;
            var holdWatch = Stopwatch.StartNew();
            while (holdWatch.Elapsed < HoldVerification)
            {
                Thread.Sleep(50);
                if (SaveOverlayForegroundClaimer.GetForeground() != window)
                {
                    held = false;
                    break;
                }
            }

            if (held)
            {
                return new SaveOverlayClaimResult(true, $"claimed:{lastMethod}", menu, reason, attempts, stopwatch.ElapsedMilliseconds, foregroundInfo);
            }

            lastMethod += "+stolen-back";
        }

        return new SaveOverlayClaimResult(false, $"claim-failed:{lastMethod}", menu, reason, attempts, stopwatch.ElapsedMilliseconds, foregroundInfo);
    }

    /// <summary>
    /// Brings the game that owns an activating Steam in-game overlay to the
    /// front. Steam draws that overlay inside the game's own window, so when
    /// another window (Big Picture, a launcher, a tool) holds the foreground,
    /// the overlay opens invisibly behind it.
    /// </summary>
    private SaveOverlayClaimResult ClaimGameCore(int processId, string menu, string reason, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var foreground = SaveOverlayForegroundClaimer.GetForeground();
        if (SaveOverlayForegroundClaimer.GetProcessId(foreground) == (uint)processId &&
            !SaveOverlayForegroundClaimer.IsMinimized(foreground))
        {
            return new SaveOverlayClaimResult(true, "already-foreground", menu, reason, 0, stopwatch.ElapsedMilliseconds, string.Empty);
        }

        var window = SaveOverlayForegroundClaimer.FindProcessMainWindow((uint)processId);
        if (window == 0)
        {
            return new SaveOverlayClaimResult(false, $"no-game-window:pid={processId}", menu, reason, 0, stopwatch.ElapsedMilliseconds, string.Empty);
        }

        var foregroundInfo = SaveOverlayForegroundClaimer.DescribeWindow(foreground);
        var attempts = 0;
        var lastMethod = string.Empty;
        while (stopwatch.Elapsed < ClaimBudget && !cancellationToken.IsCancellationRequested)
        {
            attempts++;
            lastMethod = SaveOverlayForegroundClaimer.TryClaim(window);
            if (string.IsNullOrEmpty(lastMethod))
            {
                Thread.Sleep(60);
                continue;
            }

            var held = true;
            var holdWatch = Stopwatch.StartNew();
            while (holdWatch.Elapsed < HoldVerification)
            {
                Thread.Sleep(50);
                if (SaveOverlayForegroundClaimer.GetProcessId(SaveOverlayForegroundClaimer.GetForeground()) != (uint)processId)
                {
                    held = false;
                    break;
                }
            }

            if (held)
            {
                return new SaveOverlayClaimResult(true, $"claimed:{lastMethod}", menu, reason, attempts, stopwatch.ElapsedMilliseconds, foregroundInfo);
            }

            lastMethod += "+stolen-back";
        }

        return new SaveOverlayClaimResult(false, $"claim-failed:{lastMethod}", menu, reason, attempts, stopwatch.ElapsedMilliseconds, foregroundInfo);
    }

    private static bool IsGameWithNativeOverlay(nint foreground)
    {
        if (foreground == 0)
        {
            return false;
        }

        var processId = SaveOverlayForegroundClaimer.GetProcessId(foreground);
        if (processId == 0 || processId == (uint)Environment.ProcessId)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            var name = process.ProcessName;
            if (name.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        // Present renderer => the game shows Steam's overlay on its own.
        // Missing or unreadable => Big Picture is the only way to show the menu.
        return SaveOverlayForegroundClaimer.HasSteamOverlayRenderer(processId);
    }

    private SaveOverlayClaimResult Remember(SaveOverlayClaimResult result, bool log)
    {
        lock (_stateGate)
        {
            _lastResult = result;
            if (result.Outcome != "disabled" && result.Outcome != "already-foreground")
            {
                _claimCount++;
                if (result.Success)
                {
                    _successCount++;
                }
            }
        }

        if (log)
        {
            Log(
                $"claim menu={result.Menu} reason={result.Reason} success={result.Success} " +
                $"outcome={result.Outcome} attempts={result.Attempts} elapsedMs={result.ElapsedMilliseconds} " +
                $"previousForeground={result.PreviousForeground}");
        }

        return result;
    }

    private bool SafeIsEnabled()
    {
        try
        {
            return _isEnabled();
        }
        catch
        {
            return true;
        }
    }

    private static string NormalizeToken(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var builder = new StringBuilder(Math.Min(value.Length, 40));
        foreach (var character in value.Trim())
        {
            if (builder.Length >= 40)
            {
                break;
            }

            if (char.IsLetterOrDigit(character) || character is '-' or '_' or ':')
            {
                builder.Append(character);
            }
        }

        return builder.Length == 0 ? fallback : builder.ToString();
    }

    private void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
            File.AppendAllText(
                _logPath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}

public sealed record SaveOverlayState(
    bool Enabled,
    int Claims,
    int Successes,
    SaveOverlayClaimResult? LastResult);

public sealed record SaveOverlayClaimResult(
    bool Success,
    string Outcome,
    string Menu,
    string Reason,
    int Attempts,
    long ElapsedMilliseconds,
    string PreviousForeground);

/// <summary>
/// Win32 foreground hand-off for the Big Picture window. Windows only lets a
/// process set the foreground window when it received the last input event (or
/// the foreground process allowed it), so every step first tries the plain call
/// and then escalates with techniques that make Tools for Steam the last input
/// source without visible side effects.
/// </summary>
internal static class SaveOverlayForegroundClaimer
{
    private const int GwlExStyle = -20;
    private const int GwOwner = 4;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const int SwRestore = 9;
    private const int SwShow = 5;
    private const uint AsfwAny = unchecked((uint)-1);
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventMove = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const ushort VirtualKeyMenu = 0x12;
    // VK 0xE8 is unassigned: a press of it carries input "ownership" to
    // Tools for Steam without any application reacting to the key.
    private const ushort VirtualKeyUnassigned = 0xE8;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpFlags = SwpNoSize | SwpNoMove | SwpShowWindow;
    private static readonly nint HwndTop = 0;
    private static readonly nint HwndTopMost = -1;
    private static readonly nint HwndNoTopMost = -2;

    public static nint GetForeground() => GetForegroundWindow();

    public static bool IsMinimized(nint window) => IsIconic(window);

    public static uint GetProcessId(nint window)
    {
        if (window == 0)
        {
            return 0;
        }

        _ = GetWindowThreadProcessId(window, out var processId);
        return processId;
    }

    /// <summary>
    /// The Big Picture top-level window (by its localized title), including a
    /// minimized one. Prefers the largest visible match.
    /// </summary>
    public static nint FindBigPictureWindow()
    {
        nint best = 0;
        long bestScore = -1;
        EnumWindows(
            (window, _) =>
            {
                if (!IsWindowVisible(window))
                {
                    return true;
                }

                var title = GetTitle(window);
                if (!SteamBigPictureForegroundDetector.IsBigPictureWindowTitle(title))
                {
                    return true;
                }

                if (!IsSteamProcess(GetProcessId(window)))
                {
                    return true;
                }

                long score = 1;
                if (!IsIconic(window) && GetWindowRect(window, out var rect))
                {
                    score += (long)Math.Max(0, rect.Right - rect.Left) * Math.Max(0, rect.Bottom - rect.Top);
                }

                if (score > bestScore)
                {
                    best = window;
                    bestScore = score;
                }

                return true;
            },
            0);
        return best;
    }

    /// <summary>
    /// The largest visible, non-tool top-level window of a process (a
    /// minimized one counts, it is restored by the claim).
    /// </summary>
    public static nint FindProcessMainWindow(uint processId)
    {
        nint best = 0;
        long bestScore = -1;
        EnumWindows(
            (window, _) =>
            {
                if (GetProcessId(window) != processId || !IsWindowVisible(window))
                {
                    return true;
                }

                var extendedStyle = GetWindowLongPtrW(window, GwlExStyle).ToInt64();
                if ((extendedStyle & WsExToolWindow) != 0 ||
                    (GetWindow(window, GwOwner) != 0 && (extendedStyle & WsExAppWindow) == 0))
                {
                    return true;
                }

                long score = 1;
                if (!IsIconic(window) && GetWindowRect(window, out var rect))
                {
                    score += (long)Math.Max(0, rect.Right - rect.Left) * Math.Max(0, rect.Bottom - rect.Top);
                }

                if (score > bestScore)
                {
                    best = window;
                    bestScore = score;
                }

                return true;
            },
            0);
        return best;
    }

    public static string DescribeWindow(nint window)
    {
        if (window == 0)
        {
            return "none";
        }

        var processId = GetProcessId(window);
        var processName = "?";
        try
        {
            using var process = Process.GetProcessById((int)processId);
            processName = process.ProcessName;
        }
        catch
        {
        }

        var title = GetTitle(window);
        if (title.Length > 60)
        {
            title = title[..60];
        }

        return $"{processName}({processId}):\"{title.Replace('"', '\'')}\"";
    }

    public static bool HasSteamOverlayRenderer(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            foreach (ProcessModule module in process.Modules)
            {
                var name = module.ModuleName;
                if (name.StartsWith("GameOverlayRenderer", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    /// <summary>
    /// Runs the escalation ladder once. Returns the name of the step that put
    /// the window in front, or an empty string when every step was refused.
    /// </summary>
    public static string TryClaim(nint window)
    {
        if (IsIconic(window))
        {
            ShowWindow(window, SwRestore);
        }
        else if (!IsWindowVisible(window))
        {
            ShowWindow(window, SwShow);
        }

        var steamProcessId = GetProcessId(window);

        // 1. Plain request (works whenever Tools for Steam already may).
        if (Focus(window, steamProcessId))
        {
            return "direct";
        }

        // 2. Zero-distance mouse move: Tools for Steam becomes the last input
        //    source, which lifts the foreground lock. Nothing moves.
        SendMouseNudge();
        if (Focus(window, steamProcessId))
        {
            return "input-unlock";
        }

        // 3. Join the input queues of the current foreground thread and Steam.
        if (FocusAttached(window, steamProcessId))
        {
            return "attach-input";
        }

        // 4. Unassigned key press as a stronger input-ownership signal.
        SendKey(VirtualKeyUnassigned, keyUp: false);
        SendKey(VirtualKeyUnassigned, keyUp: true);
        if (FocusAttached(window, steamProcessId))
        {
            return "key-unlock";
        }

        // 5. ALT held during the request: the classic window-switch grant.
        SendKey(VirtualKeyMenu, keyUp: false);
        try
        {
            if (FocusAttached(window, steamProcessId))
            {
                return "alt-unlock";
            }
        }
        finally
        {
            SendKey(VirtualKeyMenu, keyUp: true);
        }

        // 6. Shell switch (Alt+Tab path) and a topmost pulse for Chromium/SDL
        //    windows that ignore plain z-order requests.
        SwitchToThisWindow(window, true);
        Thread.Sleep(60);
        if (GetForegroundWindow() == window)
        {
            return "switch-to";
        }

        SetWindowPos(window, HwndTopMost, 0, 0, 0, 0, SwpFlags);
        SetWindowPos(window, HwndNoTopMost, 0, 0, 0, 0, SwpFlags);
        if (FocusAttached(window, steamProcessId))
        {
            return "topmost-pulse";
        }

        return string.Empty;
    }

    private static bool Focus(nint window, uint steamProcessId)
    {
        if (GetForegroundWindow() == window)
        {
            return true;
        }

        AllowSetForegroundWindow(steamProcessId != 0 ? steamProcessId : AsfwAny);
        BringWindowToTop(window);
        SetForegroundWindow(window);
        Thread.Sleep(30);
        return GetForegroundWindow() == window;
    }

    private static bool FocusAttached(nint window, uint steamProcessId)
    {
        if (GetForegroundWindow() == window)
        {
            return true;
        }

        var currentThread = GetCurrentThreadId();
        var foregroundWindow = GetForegroundWindow();
        var foregroundThread = foregroundWindow != 0 ? GetWindowThreadProcessId(foregroundWindow, out _) : 0;
        var targetThread = GetWindowThreadProcessId(window, out _);
        var attachedForeground = false;
        var attachedTarget = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
            }

            if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
            {
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);
            }

            AllowSetForegroundWindow(steamProcessId != 0 ? steamProcessId : AsfwAny);
            SetWindowPos(window, HwndTop, 0, 0, 0, 0, SwpFlags);
            BringWindowToTop(window);
            SetForegroundWindow(window);
            SetActiveWindow(window);
            SetFocus(window);
        }
        finally
        {
            if (attachedForeground)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }

            if (attachedTarget)
            {
                AttachThreadInput(currentThread, targetThread, false);
            }
        }

        Thread.Sleep(40);
        return GetForegroundWindow() == window;
    }

    private static void SendMouseNudge()
    {
        var inputs = new[]
        {
            new Input
            {
                Type = InputMouse,
                Union = new InputUnion { Mouse = new MouseInput { Flags = MouseEventMove } }
            }
        };
        _ = SendInput(1, inputs, Marshal.SizeOf<Input>());
    }

    private static void SendKey(ushort virtualKey, bool keyUp)
    {
        var inputs = new[]
        {
            new Input
            {
                Type = InputKeyboard,
                Union = new InputUnion
                {
                    Keyboard = new KeyboardInput { VirtualKey = virtualKey, Flags = keyUp ? KeyEventKeyUp : 0 }
                }
            }
        };
        _ = SendInput(1, inputs, Marshal.SizeOf<Input>());
    }

    private static bool IsSteamProcess(uint processId)
    {
        if (processId == 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
                process.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string GetTitle(nint window)
    {
        var length = GetWindowTextLengthW(window);
        if (length <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(length + 1);
        GetWindowTextW(window, builder, builder.Capacity);
        return builder.ToString().Trim();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

#pragma warning disable CS0649
    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }
#pragma warning restore CS0649

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, StringBuilder builder, int count);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint window, int index);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, int command);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint window);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(nint window, bool altTab);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
