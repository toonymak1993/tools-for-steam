using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32;

namespace SteamLoader.App.Infrastructure.PerfTab;

public sealed record LosslessScalingState(
    bool Installed,
    bool Running,
    string FrameGeneration,
    int Multiplier,
    int Target,
    string ScalingType,
    string Hotkey,
    string Message);

/// <summary>Changes from the Quick Access rows; null keeps the current value.</summary>
public sealed record LosslessScalingUpdate(
    string? FrameGeneration = null,
    int? Multiplier = null,
    int? Target = null,
    string? ScalingType = null);

/// <summary>
/// Lossless Scaling (the Steam app) from Steam's Performance tab: frame
/// generation mode and multiplier, upscaling type, and "scale now" for the
/// game in front. Settings live in the app's Settings.xml (Default profile).
/// Lossless Scaling writes that file itself when it closes, so a change made
/// while it runs closes it first and starts it again afterwards.
/// </summary>
public sealed class LosslessScalingService
{
    internal static readonly string[] FrameGenerationModes = ["Off", "LSFG3", "LSFG3Adaptive"];
    internal static readonly string[] ScalingTypes = ["Off", "LS1", "FSR", "NIS", "SGSR", "Integer", "Nearest"];
    private const string ProcessName = "LosslessScaling";

    private readonly string _settingsPath;
    private readonly Func<string?> _findExecutable;
    private readonly object _gate = new();

    public LosslessScalingService(string? settingsPath = null, Func<string?>? findExecutable = null)
    {
        _settingsPath = settingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lossless Scaling",
            "Settings.xml");
        _findExecutable = findExecutable ?? FindExecutable;
    }

    public LosslessScalingState GetState()
    {
        lock (_gate)
        {
            var executable = _findExecutable();
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(_settingsPath))
            {
                return new LosslessScalingState(false, false, "Off", 2, 60, "Off", string.Empty,
                    "Lossless Scaling is not installed or was never started.");
            }

            try
            {
                return ReadState(XDocument.Load(_settingsPath), IsRunning());
            }
            catch (Exception exception) when (exception is IOException or System.Xml.XmlException or UnauthorizedAccessException)
            {
                return new LosslessScalingState(true, IsRunning(), "Off", 2, 60, "Off", string.Empty,
                    $"Lossless Scaling's settings could not be read ({exception.Message}).");
            }
        }
    }

    public LosslessScalingState Apply(LosslessScalingUpdate update)
    {
        lock (_gate)
        {
            var executable = _findExecutable();
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(_settingsPath))
            {
                return GetState();
            }

            var wasRunning = IsRunning();
            if (wasRunning && !CloseRunning(TimeSpan.FromSeconds(6)))
            {
                return ReadState(XDocument.Load(_settingsPath), true) with
                {
                    Message = "Lossless Scaling did not close; the change was not saved.",
                };
            }

            var document = XDocument.Load(_settingsPath);
            ApplyUpdate(document, update);
            var temporary = _settingsPath + ".tfs.tmp";
            document.Save(temporary);
            File.Move(temporary, _settingsPath, overwrite: true);
            if (wasRunning)
            {
                StartMinimized(executable);
            }

            return ReadState(document, wasRunning);
        }
    }

    /// <summary>
    /// Starts Lossless Scaling when needed and presses its hotkey, which
    /// scales the window in front: the game the Quick Access menu was opened in.
    /// </summary>
    public LosslessScalingState ScaleForegroundGame()
    {
        lock (_gate)
        {
            var state = GetState();
            if (!state.Installed)
            {
                return state;
            }

            var foreground = GetForegroundProcessName();
            if (foreground.Length == 0 ||
                foreground.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
                foreground.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                foreground.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            {
                return state with { Message = "Start a game first: Lossless Scaling scales the game in front." };
            }

            if (!state.Running)
            {
                StartMinimized(_findExecutable()!);
                // Give it time to register its hotkey.
                for (var waited = 0; waited < 40 && !HasMainWindow(); waited++)
                {
                    Thread.Sleep(250);
                }

                Thread.Sleep(1500);
            }

            var document = XDocument.Load(_settingsPath);
            var (modifiers, key) = ParseHotkey(
                document.Root?.Element("HotkeyModifierKeys")?.Value,
                document.Root?.Element("Hotkey")?.Value);
            if (key == 0)
            {
                return state with { Message = "Lossless Scaling's hotkey could not be read." };
            }

            PressHotkey(modifiers, key);
            return GetState() with { Message = $"Scaling {foreground}." };
        }
    }

    internal static LosslessScalingState ReadState(XDocument document, bool running)
    {
        var profile = DefaultProfile(document);
        var frameGeneration = profile?.Element("FrameGeneration")?.Value ?? "Off";
        var mode = profile?.Element("LSFG3Mode1")?.Value ?? "FIXED";
        var effective = frameGeneration == "LSFG3" && mode.Equals("ADAPTIVE", StringComparison.OrdinalIgnoreCase)
            ? "LSFG3Adaptive"
            : frameGeneration == "LSFG3" ? "LSFG3" : frameGeneration is "Off" or "" ? "Off" : frameGeneration;
        var hotkey = string.Join(
            "+",
            new[]
            {
                (document.Root?.Element("HotkeyModifierKeys")?.Value ?? string.Empty).Replace(' ', '+'),
                document.Root?.Element("Hotkey")?.Value ?? string.Empty,
            }.Where(part => part.Length > 0));
        return new LosslessScalingState(
            true,
            running,
            effective,
            ReadInt(profile, "LSFG3Multiplier", 2),
            ReadInt(profile, "LSFG3Target", 60),
            profile?.Element("ScalingType")?.Value ?? "Off",
            hotkey,
            string.Empty);
    }

    internal static void ApplyUpdate(XDocument document, LosslessScalingUpdate update)
    {
        var profile = DefaultProfile(document) ?? throw new InvalidOperationException("Lossless Scaling has no Default profile.");
        if (update.FrameGeneration is { } frameGeneration && FrameGenerationModes.Contains(frameGeneration))
        {
            SetValue(profile, "FrameGeneration", frameGeneration == "Off" ? "Off" : "LSFG3");
            if (frameGeneration != "Off")
            {
                SetValue(profile, "LSFG3Mode1", frameGeneration == "LSFG3Adaptive" ? "ADAPTIVE" : "FIXED");
            }
        }

        if (update.Multiplier is { } multiplier)
        {
            SetValue(profile, "LSFG3Multiplier", Math.Clamp(multiplier, 2, 20).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (update.Target is { } target)
        {
            SetValue(profile, "LSFG3Target", Math.Clamp(target, 30, 360).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (update.ScalingType is { } scaling && ScalingTypes.Contains(scaling))
        {
            SetValue(profile, "ScalingType", scaling);
        }
    }

    internal static (ushort Modifiers, ushort Key) ParseHotkey(string? modifiers, string? key)
    {
        ushort keyCode = 0;
        var trimmed = (key ?? string.Empty).Trim();
        if (trimmed.Length == 1 && char.IsLetterOrDigit(trimmed[0]))
        {
            keyCode = char.ToUpperInvariant(trimmed[0]);
        }
        else if (trimmed.Length is 2 or 3 && trimmed[0] is 'F' && int.TryParse(trimmed[1..], out var function) && function is >= 1 and <= 24)
        {
            keyCode = (ushort)(0x70 + function - 1);
        }
        else if (trimmed.StartsWith('D') && trimmed.Length == 2 && char.IsDigit(trimmed[1]))
        {
            keyCode = trimmed[1];
        }

        ushort flags = 0;
        foreach (var part in (modifiers ?? string.Empty).Split([' ', ',', '+'], StringSplitOptions.RemoveEmptyEntries))
        {
            flags |= part.ToLowerInvariant() switch
            {
                "alt" => 1,
                "control" or "ctrl" => 2,
                "shift" => 4,
                "windows" or "win" => 8,
                _ => 0,
            };
        }

        return (flags, keyCode);
    }

    private static XElement? DefaultProfile(XDocument document)
    {
        return document.Root?.Element("GameProfiles")?.Elements("Profile")
            .FirstOrDefault(profile => profile.Element("Title")?.Value == "Default")
            ?? document.Root?.Element("GameProfiles")?.Elements("Profile").FirstOrDefault();
    }

    private static void SetValue(XElement profile, string name, string value)
    {
        var element = profile.Element(name);
        if (element is null)
        {
            profile.Add(new XElement(name, value));
        }
        else
        {
            element.Value = value;
        }
    }

    private static int ReadInt(XElement? profile, string name, int fallback)
    {
        return int.TryParse(profile?.Element(name)?.Value, out var value) ? value : fallback;
    }

    private static bool IsRunning()
    {
        var processes = Process.GetProcessesByName(ProcessName);
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static bool HasMainWindow()
    {
        var processes = Process.GetProcessesByName(ProcessName);
        try
        {
            return processes.Any(process => process.MainWindowHandle != IntPtr.Zero);
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static bool CloseRunning(TimeSpan timeout)
    {
        var processes = Process.GetProcessesByName(ProcessName);
        try
        {
            foreach (var process in processes)
            {
                // A normal close lets Lossless Scaling save its own settings first.
                process.CloseMainWindow();
            }

            var deadline = DateTime.UtcNow + timeout;
            foreach (var process in processes)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !process.WaitForExit(remaining))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static void StartMinimized(string executable)
    {
        using var _ = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? string.Empty,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Minimized,
        });
    }

    private static string? FindExecutable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var steamPath = key?.GetValue("SteamPath") as string;
            var libraries = new List<string>();
            if (!string.IsNullOrWhiteSpace(steamPath))
            {
                libraries.Add(steamPath.Replace('/', '\\'));
                var libraryFile = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
                if (File.Exists(libraryFile))
                {
                    foreach (var line in File.ReadLines(libraryFile))
                    {
                        var trimmed = line.Trim();
                        if (trimmed.StartsWith("\"path\"", StringComparison.OrdinalIgnoreCase))
                        {
                            var value = trimmed[6..].Trim().Trim('"').Replace(@"\\", @"\");
                            libraries.Add(value);
                        }
                    }
                }
            }

            return libraries
                .Select(library => Path.Combine(library, "steamapps", "common", "Lossless Scaling", "LosslessScaling.exe"))
                .FirstOrDefault(File.Exists);
        }
        catch
        {
            return null;
        }
    }

    private static string GetForegroundProcessName()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out var processId) == 0)
        {
            return string.Empty;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void PressHotkey(ushort modifiers, ushort key)
    {
        var keys = new List<ushort>();
        if ((modifiers & 2) != 0) keys.Add(0x11); // Ctrl
        if ((modifiers & 1) != 0) keys.Add(0x12); // Alt
        if ((modifiers & 4) != 0) keys.Add(0x10); // Shift
        if ((modifiers & 8) != 0) keys.Add(0x5B); // Win
        var inputs = new List<INPUT>();
        inputs.AddRange(keys.Select(code => KeyInput(code, false)));
        inputs.Add(KeyInput(key, false));
        inputs.Add(KeyInput(key, true));
        inputs.AddRange(keys.AsEnumerable().Reverse().Select(code => KeyInput(code, true)));
        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static INPUT KeyInput(ushort code, bool up) => new()
    {
        type = 1,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = code, dwFlags = up ? 0x0002u : 0u } },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
