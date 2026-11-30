using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using SteamLoader.App.Infrastructure.Display;
using SteamLoader.App.Infrastructure.Handheld;
using SteamLoader.App.Infrastructure.Helpers;

namespace SteamLoader.App.Infrastructure.Egpu;

// Windows port of the idea behind eGPU Manager for SteamOS,
// github.com/avishai0258/steamos-egpu-manager, Copyright (c) 2026 eGPU Manager
// contributors, MIT License (see ThirdParty\SteamosEgpuManager). No code is
// taken over: SteamOS restarts gamescope on the eGPU, while Windows can switch
// screens live and lets every game pick its GPU.

public sealed record EgpuMonitorState(bool Connected, bool Active, string Name);

public sealed record EgpuGpuState(
    string InstanceId,
    string Name,
    string Vendor,
    string State,
    string StateText,
    string Interface,
    string InterfaceText,
    string Dock,
    string LinkText,
    string LinkDetail,
    string DriverVersion,
    int ProblemCode,
    string MemoryText,
    EgpuMonitorState Monitor,
    bool GamesOnEgpu);

public sealed record EgpuGameState(string Title, string ExecutablePath, string AppId, string Preference);

public sealed record EgpuSettingsState(bool AutoSwitch, bool AutoReturn);

public sealed record EgpuSnapshot(
    bool Supported,
    string PortText,
    EgpuGpuState? Egpu,
    string BuiltInGpu,
    string DisplayMode,
    EgpuGameState? Game,
    IReadOnlyList<EgpuGameState> Games,
    EgpuSettingsState Settings,
    bool Busy,
    string BusyText,
    string Message,
    bool Elevated);

public sealed record EgpuCheck(string Id, string Status, string Title, string Detail, string FixId = "", string FixLabel = "");

public sealed record EgpuChecksSnapshot(IReadOnlyList<EgpuCheck> Checks, EgpuSnapshot State);

public sealed record EgpuSettingsUpdate(bool? AutoSwitch, bool? AutoReturn);

/// <summary>
/// eGPU support for Thunderbolt / USB4 docks and OcuLink: finds the card,
/// shows link, driver and monitor, switches the screens to the eGPU when it
/// is plugged in and back when it leaves, disconnects it safely and stores a
/// GPU choice per game in Windows' own graphics settings.
/// </summary>
public sealed class EgpuService : IDisposable
{
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MonitorWait = TimeSpan.FromSeconds(12);

    private readonly string _settingsPath;
    private readonly Func<string?> _steamRootPath;
    private readonly Func<bool> _isEnabled;
    private readonly DisplaySwitchService _display;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _actionGate = new(1, 1);
    private EgpuSettingsFile _settings;
    private HybridGameProcessMonitor? _gameMonitor;
    private string _gameMonitorRoot = string.Empty;
    private System.Threading.Timer? _watchTimer;
    private string _lastPresentSignature = string.Empty;
    private HashSet<string>? _lastExternalPresent;
    private string _busyText = string.Empty;
    private string _message = string.Empty;
    private int _watchRunning;
    private bool _disposed;

    public EgpuService(
        string dataDirectory,
        DisplaySwitchService display,
        Func<string?> steamRootPath,
        Func<bool> isEnabled,
        Action<string> log)
    {
        _settingsPath = Path.Combine(dataDirectory, "egpu.json");
        _display = display;
        _steamRootPath = steamRootPath;
        _isEnabled = isEnabled;
        _log = log;
        _settings = LoadSettings();
    }

    public void Start()
    {
        _watchTimer ??= new System.Threading.Timer(_ => Watch(), null, TimeSpan.FromSeconds(3), WatchInterval);
    }

    public void Dispose()
    {
        _disposed = true;
        _watchTimer?.Dispose();
        _watchTimer = null;
    }

    // ------------------------------------------------------------- snapshot

    public EgpuSnapshot GetSnapshot() => BuildSnapshot(Scan(), includeGame: true);

    private EgpuSnapshot BuildSnapshot(ScanResult scan, bool includeGame)
    {
        var egpu = scan.Egpu;
        EgpuGpuState? egpuState = null;
        if (egpu is not null)
        {
            var monitor = scan.EgpuMonitor;
            var (state, stateText) = DescribeState(egpu.Device);
            egpuState = new EgpuGpuState(
                egpu.Device.InstanceId,
                CleanGpuName(egpu.Device.Name),
                VendorName(egpu.Device.VendorId),
                state,
                stateText,
                egpu.Interface,
                egpu.Interface == "usb4" ? "USB4 / Thunderbolt" : "OcuLink (PCIe)",
                egpu.Interface == "usb4" ? scan.DockName : string.Empty,
                egpu.Device.Present ? LinkText(egpu) : string.Empty,
                egpu.Device.Present ? LinkDetail(egpu) : string.Empty,
                egpu.Device.DriverVersion,
                (int)egpu.Device.ProblemCode,
                egpu.Dx is { DedicatedMemory: > 0 } dx ? $"{Math.Round(dx.DedicatedMemory / 1073741824d)} GB" : string.Empty,
                new EgpuMonitorState(monitor is not null, monitor?.Active == true, monitor?.MonitorName ?? string.Empty),
                scan.GamesOnEgpu);
        }

        EgpuGameState? game = null;
        if (includeGame)
        {
            game = ReadCurrentGame();
        }

        List<EgpuGameState> games;
        lock (_gate)
        {
            games = _settings.Games
                .Select(entry => new EgpuGameState(entry.Value, entry.Key, string.Empty, SafeReadPreference(entry.Key)))
                .Where(entry => entry.Preference != "auto")
                .OrderBy(entry => entry.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        return new EgpuSnapshot(
            egpu is not null || scan.Usb4Ports > 0,
            scan.Usb4Ports > 0 ? "USB4 / Thunderbolt" : egpu?.Interface == "oculink" ? "OcuLink" : string.Empty,
            egpuState,
            scan.BuiltIn is null ? string.Empty : CleanGpuName(scan.BuiltIn.Device.Name),
            scan.DisplayMode,
            game,
            games,
            new EgpuSettingsState(_settings.AutoSwitch, _settings.AutoReturn),
            _busyText.Length > 0,
            _busyText,
            _message,
            ElevatedHelperTaskService.IsCurrentProcessElevated());
    }

    // --------------------------------------------------------------- actions

    public async Task<EgpuSnapshot> SwitchDisplayAsync(string target, CancellationToken cancellationToken)
    {
        var toEgpu = string.Equals(target, "egpu", StringComparison.OrdinalIgnoreCase);
        return await RunActionAsync(toEgpu ? "Switching to the eGPU screen..." : "Switching to the handheld screen...", async () =>
        {
            var scan = Scan();
            if (toEgpu && scan.EgpuMonitor is null)
            {
                return "No monitor is plugged into the eGPU.";
            }

            if (toEgpu)
            {
                _display.SwitchToExternalDisplay();
            }
            else
            {
                _display.SwitchToInternalDisplay();
            }

            _log($"switch target={(toEgpu ? "egpu" : "internal")} reason=user");
            await Task.Delay(2500, cancellationToken);
            return toEgpu
                ? "Games now start on the eGPU. Restart Steam once if Big Picture itself should also run on it."
                : "The handheld screen is the main screen again.";
        });
    }

    public async Task<EgpuSnapshot> DisconnectAsync(CancellationToken cancellationToken)
    {
        return await RunActionAsync("Disconnecting the eGPU...", async () =>
        {
            var scan = Scan();
            if (scan.Egpu is not { Device.Present: true } egpu)
            {
                return "No eGPU is connected.";
            }

            if (egpu.Device.ProblemCode == 22)
            {
                return "The eGPU is already disconnected. You can unplug it now.";
            }

            if (scan.EgpuMonitor?.Active == true || scan.GamesOnEgpu)
            {
                _display.SwitchToInternalDisplay();
                _log("disconnect: moved screens to the handheld");
                await Task.Delay(2500, cancellationToken);
            }

            var (exitCode, error) = await Task.Run(() => RunPnpUtil($"/disable-device \"{egpu.Device.InstanceId}\""), cancellationToken);
            _log($"disconnect pnputil exit={exitCode} error={error}");
            if (error.Length > 0)
            {
                return error;
            }

            await Task.Delay(800, cancellationToken);
            var after = EgpuNative.ReadGpu(egpu.Device.InstanceId);
            if (exitCode == 3010)
            {
                return "Windows still uses the eGPU. Close games and apps on it, or restart Windows, before you unplug it.";
            }

            return after is { ProblemCode: 22 } || after?.Present == false
                ? "Safe to unplug the eGPU now."
                : $"Windows could not release the eGPU (code {exitCode}). Close apps that use it and try again.";
        });
    }

    public async Task<EgpuSnapshot> ConnectAsync(CancellationToken cancellationToken)
    {
        return await RunActionAsync("Connecting the eGPU...", async () =>
        {
            var scan = Scan();
            if (scan.Egpu is { Device.Present: true, Device.ProblemCode: 22 } disabled)
            {
                var (exitCode, error) = await Task.Run(() => RunPnpUtil($"/enable-device \"{disabled.Device.InstanceId}\""), cancellationToken);
                _log($"connect enable exit={exitCode} error={error}");
                if (error.Length > 0)
                {
                    return error;
                }
            }
            else if (!EgpuNative.RescanDevices())
            {
                var (exitCode, error) = await Task.Run(() => RunPnpUtil("/scan-devices"), cancellationToken);
                _log($"connect scan exit={exitCode} error={error}");
                if (error.Length > 0)
                {
                    return error;
                }
            }

            for (var attempt = 0; attempt < 16; attempt++)
            {
                await Task.Delay(500, cancellationToken);
                scan = Scan();
                if (scan.Egpu is { Device.Present: true } egpu && egpu.Device.ProblemCode == 0)
                {
                    RememberExternal(egpu);
                    return $"{CleanGpuName(egpu.Device.Name)} is ready.";
                }
            }

            return scan.Egpu is { Device.Present: true } stuck
                ? DescribeState(stuck.Device).Text
                : "No eGPU found. Check that it is powered on and the cable sits firmly, then try again.";
        });
    }

    public EgpuSnapshot SaveSettings(EgpuSettingsUpdate update)
    {
        lock (_gate)
        {
            if (update.AutoSwitch is { } autoSwitch)
            {
                _settings.AutoSwitch = autoSwitch;
            }

            if (update.AutoReturn is { } autoReturn)
            {
                _settings.AutoReturn = autoReturn;
            }

            SaveSettingsFile();
        }

        return GetSnapshot();
    }

    public EgpuSnapshot SetGameGpu(string executablePath, string title, string preference)
    {
        var path = NormalizeExecutablePath(executablePath);
        if (path.Length == 0 || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The game's program file is unknown.");
        }

        var normalizedPreference = preference is "egpu" or "igpu" ? preference : "auto";
        GpuPreferenceRegistry.Write(path, normalizedPreference);
        lock (_gate)
        {
            if (normalizedPreference == "auto")
            {
                _settings.Games.Remove(path);
            }
            else
            {
                _settings.Games[path] = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(path) : title.Trim();
            }

            SaveSettingsFile();
        }

        _log($"game gpu path=\"{path}\" preference={normalizedPreference}");
        _message = normalizedPreference switch
        {
            "egpu" => "Saved. The game uses the eGPU from its next start on.",
            "igpu" => "Saved. The game uses the built-in GPU from its next start on.",
            _ => "Saved. Windows picks the GPU again: the one that drives the main screen.",
        };
        return GetSnapshot();
    }

    // ---------------------------------------------------------------- checks

    public EgpuChecksSnapshot RunChecks()
    {
        var scan = Scan();
        var checks = new List<EgpuCheck>();
        var egpu = scan.Egpu;

        checks.Add(scan.Usb4Ports > 0
            ? new EgpuCheck("port", "ok", "Port", $"{scan.Usb4Ports} USB4 / Thunderbolt port{(scan.Usb4Ports == 1 ? "" : "s")} ready." +
                (scan.DockName.Length > 0 ? $" Dock: {scan.DockName}." : string.Empty))
            : egpu?.Interface == "oculink"
                ? new EgpuCheck("port", "ok", "Port", "OcuLink: the eGPU sits directly on a PCIe port.")
                : new EgpuCheck("port", "info", "Port", "No USB4 or Thunderbolt port found. An OcuLink eGPU shows up here once it is connected."));

        if (egpu is null || !egpu.Device.Present)
        {
            checks.Add(new EgpuCheck(
                "gpu",
                "fail",
                "eGPU",
                egpu is null
                    ? "No eGPU found. Plug it in, switch the dock on, then press Connect."
                    : $"{CleanGpuName(egpu.Device.Name)} is known but not connected. Plug it in and switch the dock on.",
                "connect",
                "Connect"));
        }
        else
        {
            var device = egpu.Device;
            checks.Add(new EgpuCheck("gpu", "ok", "eGPU", $"{CleanGpuName(device.Name)} via {(egpu.Interface == "usb4" ? "USB4 / Thunderbolt" : "OcuLink")}."));
            checks.Add(device.ProblemCode switch
            {
                0 when device.HasDriver => new EgpuCheck("driver", "ok", "Driver", $"{VendorName(device.VendorId)} driver {device.DriverVersion} is running.".Trim()),
                22 => new EgpuCheck("driver", "warn", "Driver", "The eGPU is switched off (Disconnect safely).", "connect", "Connect"),
                28 => new EgpuCheck("driver", "fail", "Driver", $"No driver installed. Install the {VendorName(device.VendorId)} graphics driver."),
                14 => new EgpuCheck("driver", "warn", "Driver", "Windows needs a restart before the eGPU works.", "reboot", "Restart Windows"),
                _ => new EgpuCheck("driver", "fail", "Driver", $"Driver error (code {device.ProblemCode}). Reconnect the eGPU or restart Windows.", "reboot", "Restart Windows"),
            });

            if (egpu.Interface == "oculink")
            {
                var good = device.CurrentLinkSpeed >= 3 && device.CurrentLinkWidth >= 4;
                checks.Add(new EgpuCheck(
                    "link",
                    good ? "ok" : "warn",
                    "PCIe link",
                    good
                        ? $"{LinkText(egpu)}. That is all OcuLink can carry."
                        : $"Only {LinkText(egpu)}. Reseat the OcuLink cable or try a shorter one."));
            }
            else
            {
                checks.Add(new EgpuCheck("link", "info", "PCIe link", "PCIe runs tunneled through USB4 / Thunderbolt (up to 40 Gb/s, 80 Gb/s with USB4 v2 / Thunderbolt 5)."));
            }

            checks.Add(scan.EgpuMonitor is { } monitor
                ? new EgpuCheck("monitor", "ok", "Monitor", $"{(monitor.MonitorName.Length > 0 ? monitor.MonitorName : "A monitor")} is plugged into the eGPU.")
                : new EgpuCheck("monitor", "warn", "Monitor", "No monitor on the eGPU. Plug the display into the graphics card itself; a picture sent back to the handheld costs performance."));

            checks.Add(scan.GamesOnEgpu
                ? new EgpuCheck("games", "ok", "Games", "The eGPU drives the main screen, so games start on it.")
                : scan.EgpuMonitor is not null
                    ? new EgpuCheck("games", "info", "Games", "The handheld screen is the main screen, so games start on the built-in GPU.", "switch-egpu", "Switch to eGPU")
                    : new EgpuCheck("games", "info", "Games", "Without a monitor on the eGPU, choose the eGPU per game; the picture then comes back to the handheld screen."));
        }

        var aspm = ReadAspm();
        if (aspm is { } values && egpu is not null)
        {
            var off = values.Ac == 0 && values.Dc == 0;
            checks.Add(off
                ? new EgpuCheck("aspm", "ok", "PCIe power saving", "Link State Power Management is off, so the eGPU link stays stable.")
                : new EgpuCheck("aspm", "warn", "PCIe power saving", "Link State Power Management is on. It can make an eGPU drop out under load.", "aspm-off", "Turn off"));
        }

        return new EgpuChecksSnapshot(checks, BuildSnapshot(scan, includeGame: false));
    }

    public async Task<EgpuChecksSnapshot> FixAsync(string fixId, CancellationToken cancellationToken)
    {
        switch (fixId)
        {
            case "connect":
                await ConnectAsync(cancellationToken);
                break;
            case "switch-egpu":
                await SwitchDisplayAsync("egpu", cancellationToken);
                break;
            case "aspm-off":
                await Task.Run(TurnOffAspm, cancellationToken);
                break;
            default:
                throw new InvalidOperationException("Unknown fix.");
        }

        return RunChecks();
    }

    // --------------------------------------------------------------- watcher

    private void Watch()
    {
        if (_disposed || Interlocked.Exchange(ref _watchRunning, 1) == 1)
        {
            return;
        }

        try
        {
            if (!_isEnabled())
            {
                return;
            }

            var present = EgpuNative.ListDisplayAdapterIds(presentOnly: true);
            var signature = string.Join('|', present.Order(StringComparer.OrdinalIgnoreCase));
            if (signature == _lastPresentSignature && _lastExternalPresent is not null)
            {
                return;
            }

            _lastPresentSignature = signature;
            var scan = Scan();
            var externalNow = scan.Externals
                .Where(entry => entry.Device.Present)
                .Select(entry => entry.Device.InstanceId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var previous = _lastExternalPresent;
            _lastExternalPresent = externalNow;
            if (previous is null)
            {
                // First look after TFS starts: remember, never switch screens on our own.
                foreach (var entry in scan.Externals.Where(entry => entry.Device.Present))
                {
                    RememberExternal(entry);
                }

                return;
            }

            foreach (var arrived in scan.Externals.Where(entry => entry.Device.Present && !previous.Contains(entry.Device.InstanceId)))
            {
                _log($"arrived name=\"{arrived.Device.Name}\" interface={arrived.Interface} link={LinkText(arrived)} problem={arrived.Device.ProblemCode}");
                RememberExternal(arrived);
                if (_settings.AutoSwitch)
                {
                    _ = Task.Run(() => AutoSwitchAfterArrivalAsync(arrived.Device.InstanceId));
                }
            }

            foreach (var gone in previous.Where(id => !externalNow.Contains(id)))
            {
                _log($"removed id=\"{gone}\"");
                if (_settings.AutoReturn)
                {
                    _ = Task.Run(EnsureScreenAfterRemovalAsync);
                }
            }
        }
        catch (Exception exception)
        {
            _log($"watch failed error={exception.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _watchRunning, 0);
        }
    }

    private async Task AutoSwitchAfterArrivalAsync(string instanceId)
    {
        // The monitor wakes up a few seconds after the card; wait for it.
        var deadline = DateTime.UtcNow + MonitorWait;
        while (DateTime.UtcNow < deadline && !_disposed)
        {
            await Task.Delay(1000);
            var scan = Scan();
            if (scan.Egpu?.Device.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase) != true)
            {
                continue;
            }

            if (scan.EgpuMonitor is null)
            {
                continue;
            }

            if (scan.GamesOnEgpu)
            {
                _log("auto switch skipped: the eGPU already drives the main screen");
                return;
            }

            if (_actionGate.CurrentCount == 0)
            {
                return;
            }

            _display.SwitchToExternalDisplay();
            _message = $"{CleanGpuName(scan.Egpu.Device.Name)} connected. Games now start on the eGPU.";
            _log($"switch target=egpu reason=plugged-in monitor=\"{scan.EgpuMonitor.MonitorName}\"");
            return;
        }

        _log("auto switch skipped: no monitor on the eGPU");
        _message = "eGPU connected. Plug a monitor into it to switch screens, or pick the eGPU per game.";
    }

    private async Task EnsureScreenAfterRemovalAsync()
    {
        await Task.Delay(3000);
        if (EgpuNative.ListDisplayTargets().Any(target => target.Active))
        {
            return;
        }

        _display.SwitchToInternalDisplay();
        _log("switch target=internal reason=removed-without-screen");
        _message = "The eGPU left. The handheld screen is back.";
    }

    // ------------------------------------------------------------------ scan

    private sealed record Classified(GpuDevice Device, DxAdapterInfo? Dx, string Interface);

    private sealed record ScanResult(
        Classified? Egpu,
        IReadOnlyList<Classified> Externals,
        Classified? BuiltIn,
        DisplayTarget? EgpuMonitor,
        bool GamesOnEgpu,
        string DisplayMode,
        int Usb4Ports,
        string DockName);

    private ScanResult Scan()
    {
        var devices = EgpuNative.ListDisplayAdapterIds(presentOnly: false)
            .Select(EgpuNative.ReadGpu)
            .Where(device => device is not null)
            .Cast<GpuDevice>()
            .ToList();
        var dxAdapters = EgpuNative.ListDxAdapters();
        var portable = IsPortableChassis();
        HashSet<string> known;
        lock (_gate)
        {
            known = _settings.KnownExternal.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var integrated = new List<Classified>();
        var externals = new List<Classified>();
        var candidates = new List<(GpuDevice Device, DxAdapterInfo? Dx)>();
        foreach (var device in devices)
        {
            var dx = device.Present ? MatchDx(device, dxAdapters) : null;
            if (IsIntegrated(device, dx, dxAdapters.Count > 0))
            {
                integrated.Add(new Classified(device, dx, "integrated"));
            }
            else
            {
                candidates.Add((device, dx));
            }
        }

        foreach (var (device, dx) in candidates)
        {
            // A remembered copy of the built-in GPU (driver reinstall) is not an eGPU.
            if (!device.Present && integrated.Any(entry =>
                    entry.Device.VendorId == device.VendorId && entry.Device.DeviceId == device.DeviceId))
            {
                continue;
            }

            var interfaceId = ClassifyExternal(device, dx, portable, known.Contains(device.InstanceId));
            if (interfaceId.Length > 0)
            {
                externals.Add(new Classified(device, dx, interfaceId));
            }
        }

        var egpu = externals
            .OrderByDescending(entry => entry.Device.Present)
            .ThenByDescending(entry => entry.Device.ProblemCode == 0)
            .FirstOrDefault();
        var builtIn = integrated.OrderByDescending(entry => entry.Device.Present).FirstOrDefault();

        var targets = EgpuNative.ListDisplayTargets();
        var egpuLuid = egpu?.Dx?.Luid;
        var egpuTargets = egpuLuid is { } luid ? targets.Where(target => target.AdapterLuid == luid && !target.Internal).ToList() : [];
        var monitor = egpuTargets.OrderByDescending(target => target.Active).FirstOrDefault();
        var primary = targets.FirstOrDefault(target => target.Primary);
        var gamesOnEgpu = egpuLuid is not null && primary is not null && primary.AdapterLuid == egpuLuid;
        var internalActive = targets.Any(target => target.Internal && target.Active);
        var egpuActive = egpuTargets.Any(target => target.Active);
        var displayMode = egpuActive && internalActive ? "both" : egpuActive ? "egpu" : internalActive ? "internal" : "other";

        var usb4Ports = 0;
        var dock = string.Empty;
        try
        {
            var usb4 = EgpuNative.ListPresentDevices("USB4\\");
            usb4Ports = usb4.Count(entry => entry.InstanceId.StartsWith("USB4\\ROOT_DEVICE_ROUTER", StringComparison.OrdinalIgnoreCase));
            dock = usb4
                .Where(entry => entry.InstanceId.StartsWith("USB4\\VID_", StringComparison.OrdinalIgnoreCase))
                .Select(entry => CleanDockName(entry.Name))
                .FirstOrDefault(name => name.Length > 0) ?? string.Empty;
        }
        catch
        {
        }

        return new ScanResult(egpu, externals, builtIn, monitor, gamesOnEgpu, displayMode, usb4Ports, dock);
    }

    private static DxAdapterInfo? MatchDx(GpuDevice device, IReadOnlyList<DxAdapterInfo> adapters)
    {
        var matches = adapters.Where(adapter =>
            adapter.IsHardware &&
            adapter.VendorId.EndsWith(device.VendorId, StringComparison.OrdinalIgnoreCase) &&
            adapter.DeviceId.EndsWith(device.DeviceId, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.FirstOrDefault(adapter => adapter.SubsysId.Equals(device.SubsysId, StringComparison.OrdinalIgnoreCase))
            ?? (matches.Count == 1 ? matches[0] : null);
    }

    internal static bool IsIntegrated(GpuDevice device, DxAdapterInfo? dx, bool dxAvailable)
    {
        if (dx is not null)
        {
            return dx.IsIntegrated;
        }

        if (!device.Present)
        {
            // The built-in GPU never leaves; a remembered card that is gone is external.
            return false;
        }

        // Without DXCore: Intel's iGPU sits at bus 0, device 2; AMD APUs report
        // display class "other" (0x80). Discrete cards report VGA (0x00).
        var intelIgpu = device.VendorId == "8086" &&
            device.LocationInfo.Contains("bus 0, device 2,", StringComparison.OrdinalIgnoreCase);
        var amdApu = device.VendorId == "1002" && device.SubClass == 0x80;
        return intelIgpu || amdApu || (!dxAvailable && device.VendorId is "8086" && !device.IsTunneled);
    }

    /// <summary>"usb4", "oculink" or "" (an internal desktop / laptop card, not an eGPU).</summary>
    internal static string ClassifyExternal(GpuDevice device, DxAdapterInfo? dx, bool portableChassis, bool knownExternal)
    {
        if (device.IsTunneled)
        {
            return "usb4";
        }

        if (dx?.IsDetachable == true)
        {
            return "usb4";
        }

        // Not tunneled: on a handheld or laptop a discrete card that is (or was)
        // plugged in comes through OcuLink, i.e. straight on a PCIe root port.
        if (knownExternal || (portableChassis && device.VendorId is "10DE" or "1002" or "8086"))
        {
            return "oculink";
        }

        return string.Empty;
    }

    private static bool IsPortableChassis()
    {
        try
        {
            var status = System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus;
            return !status.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) &&
                status != System.Windows.Forms.BatteryChargeStatus.Unknown;
        }
        catch
        {
            return false;
        }
    }

    private void RememberExternal(Classified entry)
    {
        lock (_gate)
        {
            if (_settings.KnownExternal.TryGetValue(entry.Device.InstanceId, out var existing) && existing == entry.Interface)
            {
                return;
            }

            _settings.KnownExternal[entry.Device.InstanceId] = entry.Interface;
            SaveSettingsFile();
        }
    }

    // --------------------------------------------------------------- helpers

    private async Task<EgpuSnapshot> RunActionAsync(string busyText, Func<Task<string>> action)
    {
        if (!await _actionGate.WaitAsync(0))
        {
            return GetSnapshot();
        }

        try
        {
            _busyText = busyText;
            _message = string.Empty;
            try
            {
                _message = await action();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _message = exception.Message;
                _log($"action failed busy=\"{busyText}\" error={exception.Message}");
            }
        }
        finally
        {
            _busyText = string.Empty;
            _actionGate.Release();
        }

        return GetSnapshot();
    }

    private EgpuGameState? ReadCurrentGame()
    {
        try
        {
            var root = _steamRootPath() ?? string.Empty;
            if (_gameMonitor is null || !string.Equals(root, _gameMonitorRoot, StringComparison.OrdinalIgnoreCase))
            {
                _gameMonitor = new HybridGameProcessMonitor(root);
                _gameMonitorRoot = root;
            }

            var game = _gameMonitor.Poll();
            var path = NormalizeExecutablePath(game?.ExecutablePath ?? string.Empty);
            if (game is null || path.Length == 0)
            {
                return null;
            }

            return new EgpuGameState(game.Title, path, game.AppId, SafeReadPreference(path));
        }
        catch
        {
            return null;
        }
    }

    private static string SafeReadPreference(string path)
    {
        try
        {
            return GpuPreferenceRegistry.Read(path);
        }
        catch
        {
            return "auto";
        }
    }

    /// <summary>pnputil, elevated through the Windows admin prompt when TFS runs without admin rights.</summary>
    private static (int ExitCode, string Error) RunPnpUtil(string arguments)
    {
        var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        try
        {
            var elevated = ElevatedHelperTaskService.IsCurrentProcessElevated();
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = pnputil,
                Arguments = arguments,
                UseShellExecute = !elevated,
                Verb = elevated ? string.Empty : "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process is null)
            {
                return (-1, "Windows could not start pnputil.");
            }

            if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
            {
                return (-1, "The Windows admin prompt was not answered in time.");
            }

            return process.ExitCode is 0 or 3010
                ? (process.ExitCode, string.Empty)
                : (process.ExitCode, $"Windows refused the change (code {process.ExitCode}).");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            return (-1, "The Windows admin prompt was cancelled.");
        }
        catch (Exception exception)
        {
            return (-1, exception.Message);
        }
    }

    private static (int Ac, int Dc)? ReadAspm()
    {
        try
        {
            var output = RunPowerCfg("/q SCHEME_CURRENT SUB_PCIEXPRESS ASPM");
            var values = Regex.Matches(output, @"0x([0-9a-fA-F]{8})")
                .Select(match => Convert.ToInt32(match.Groups[1].Value, 16))
                .ToList();
            return values.Count >= 2 ? (values[^2], values[^1]) : null;
        }
        catch
        {
            return null;
        }
    }

    private void TurnOffAspm()
    {
        RunPowerCfg("/setacvalueindex SCHEME_CURRENT SUB_PCIEXPRESS ASPM 0");
        RunPowerCfg("/setdcvalueindex SCHEME_CURRENT SUB_PCIEXPRESS ASPM 0");
        RunPowerCfg("/setactive SCHEME_CURRENT");
        _log("aspm turned off for the current power plan");
    }

    private static string RunPowerCfg(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("powercfg could not be started.");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(10000);
        return output;
    }

    private static (string State, string Text) DescribeState(GpuDevice device)
    {
        if (!device.Present)
        {
            return ("not-connected", "Not connected");
        }

        return device.ProblemCode switch
        {
            0 => device.HasDriver ? ("connected", "Connected") : ("no-driver", "No driver loaded"),
            22 => ("disabled", "Safe to unplug"),
            47 => ("disabled", "Safe to unplug"),
            28 => ("no-driver", "No driver installed"),
            14 => ("restart", "Restart Windows to finish"),
            _ => ("error", $"Driver error (code {device.ProblemCode})"),
        };
    }

    internal static string PcieGeneration(int speed) => speed switch
    {
        1 => "1.1",
        2 => "2.0",
        3 => "3.0",
        4 => "4.0",
        5 => "5.0",
        6 => "6.0",
        _ => string.Empty,
    };

    private static string LinkText(Classified entry)
    {
        var device = entry.Device;
        if (entry.Interface == "usb4")
        {
            return "Tunneled through USB4";
        }

        var generation = PcieGeneration(device.CurrentLinkSpeed);
        return generation.Length == 0 || device.CurrentLinkWidth <= 0 ? string.Empty : $"PCIe {generation} x{device.CurrentLinkWidth}";
    }

    private static string LinkDetail(Classified entry)
    {
        var device = entry.Device;
        var generation = PcieGeneration(device.MaxLinkSpeed);
        return entry.Interface == "usb4" || generation.Length == 0 || device.MaxLinkWidth <= 0
            ? string.Empty
            : $"Card supports PCIe {generation} x{device.MaxLinkWidth}";
    }

    private static string VendorName(string vendorId) => vendorId switch
    {
        "10DE" => "NVIDIA",
        "1002" => "AMD",
        "8086" => "Intel",
        _ => "graphics",
    };

    internal static string CleanGpuName(string name) =>
        Regex.Replace(name ?? string.Empty, @"\((TM|R)\)", string.Empty, RegexOptions.IgnoreCase).Replace("  ", " ").Trim();

    /// <summary>"USB4 Router (1.0), ASMedia - 246x" becomes "ASMedia 246x".</summary>
    internal static string CleanDockName(string name)
    {
        var text = name ?? string.Empty;
        var comma = text.IndexOf(',');
        if (comma >= 0)
        {
            text = text[(comma + 1)..];
        }

        return Regex.Replace(text, @"\s*-\s*", " ").Trim();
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

    private EgpuSettingsFile LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath) &&
                JsonSerializer.Deserialize<EgpuSettingsFile>(File.ReadAllText(_settingsPath)) is { } loaded)
            {
                loaded.KnownExternal = new Dictionary<string, string>(loaded.KnownExternal ?? [], StringComparer.OrdinalIgnoreCase);
                loaded.Games = new Dictionary<string, string>(loaded.Games ?? [], StringComparer.OrdinalIgnoreCase);
                return loaded;
            }
        }
        catch (Exception exception)
        {
            _log($"settings could not be read error={exception.Message}");
        }

        return new EgpuSettingsFile();
    }

    private void SaveSettingsFile()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var temporary = _settingsPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, _settingsPath, overwrite: true);
        }
        catch (Exception exception)
        {
            _log($"settings could not be saved error={exception.Message}");
        }
    }

    private sealed class EgpuSettingsFile
    {
        public bool AutoSwitch { get; set; } = true;

        public bool AutoReturn { get; set; } = true;

        /// <summary>Instance id -> "usb4" / "oculink" for cards that were seen as external.</summary>
        public Dictionary<string, string> KnownExternal { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Exe path -> game title for games TFS gave their own GPU.</summary>
        public Dictionary<string, string> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
