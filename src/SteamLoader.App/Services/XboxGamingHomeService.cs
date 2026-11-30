using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace SteamLoader.App.Services;

/// <summary>
/// What the Quick Access settings show about the optional Xbox full screen
/// experience integration (Windows' "Xbox mode"). The option is only offered
/// when <see cref="Available"/> is true.
/// </summary>
public sealed record XboxGamingHomeSnapshot(
    // Windows on this PC has the Xbox full screen experience.
    bool Available,
    // This TFS build ships the home app package (release builds only).
    bool PackageBundled,
    // The TFS home app package is registered for this Windows user.
    bool Registered,
    // Windows uses Tools for Steam as the home app.
    bool Selected,
    // Windows opens the full screen experience at sign-in.
    bool StartsAtSignIn,
    // A full screen experience session is running right now.
    bool Active,
    bool DeveloperModeEnabled)
{
    public static XboxGamingHomeSnapshot Unavailable { get; } = new(false, false, false, false, false, false, false);
}

internal sealed record GamingHomePackageInfo(string FullName, string FamilyName, Version Version);

internal interface IGamingHomePackageStore
{
    GamingHomePackageInfo? FindInstalled();

    Task AddAsync(string packagePath, CancellationToken cancellationToken);

    Task RemoveAsync(string packageFullName, CancellationToken cancellationToken);
}

internal interface IGamingHomePlatform
{
    int WindowsBuild { get; }

    bool HasFullScreenExperienceApi();

    bool IsFullScreenExperienceActive();

    bool IsDisabledByPolicy();

    bool IsDeveloperModeEnabled();

    /// <summary>Asks for administrator approval once and turns Developer Mode on.</summary>
    Task<bool> EnableDeveloperModeAsync(CancellationToken cancellationToken);

    void OpenWindowsSettings();
}

/// <summary>
/// Optional integration with the Windows Xbox full screen experience, built
/// like ORBIT's: a small signed package (src/ToolsForSteam.GamingHome) carries
/// the windows.gamingApp extension, so Windows lists Tools for Steam as a home
/// app. TFS registers it for the current user only when the user turns the
/// option on; the user picks the home app in Windows Settings, which stays the
/// owner of that choice. When Windows opens the home app, its launcher starts
/// ToolsForSteam.exe --xbox-mode (splash, then Steam Big Picture).
/// TFS never turns the full screen experience itself on or off.
/// </summary>
public sealed class XboxGamingHomeService
{
    public const string PackageName = "ToolsForSteam.GamingHome";
    public const string ApplicationId = "App";
    public const string PackagePublisher =
        "CN=Open Source Developer Luis Antonio Garcia Roque, O=Open Source Developer, L=Alfdorf, S=Baden-Württemberg, C=DE";
    public const string BundledPackageFileName = "ToolsForSteam.GamingHome.msix";
    public const string BundledPackageDirectoryName = "GamingHome";
    public const string ExecutableValueName = "GamingHomeExecutable";
    internal const int MinimumWindowsBuild = 26100;

    private const string DefaultGamingConfigurationKeyPath = @"Software\Microsoft\Windows\CurrentVersion\GamingConfiguration";
    private const string DefaultStateKeyPath = @"Software\GCM\SteamTools";
    private const string GamingHomeAppValueName = "GamingHomeApp";
    private const string StartupToGamingHomeValueName = "StartupToGamingHome";
    private static readonly TimeSpan PackageCacheLifetime = TimeSpan.FromSeconds(5);

    private readonly IGamingHomePackageStore _packageStore;
    private readonly IGamingHomePlatform _platform;
    private readonly string _bundledPackagePath;
    private readonly string _gamingConfigurationKeyPath;
    private readonly string _stateKeyPath;
    private readonly SemaphoreSlim _changeGate = new(1, 1);
    private readonly object _cacheGate = new();
    private GamingHomePackageInfo? _cachedPackage;
    private DateTime _cachedPackageExpiresUtc = DateTime.MinValue;
    private bool _backgroundLookupRunning;
    private (string Path, DateTime WriteTimeUtc, Version? Version)? _bundledVersionCache;

    public XboxGamingHomeService()
        : this(
            new WindowsGamingHomePackageStore(),
            new WindowsGamingHomePlatform(),
            Path.Combine(AppContext.BaseDirectory, BundledPackageDirectoryName, BundledPackageFileName),
            DefaultGamingConfigurationKeyPath,
            DefaultStateKeyPath)
    {
    }

    internal XboxGamingHomeService(
        IGamingHomePackageStore packageStore,
        IGamingHomePlatform platform,
        string bundledPackagePath,
        string gamingConfigurationKeyPath,
        string stateKeyPath)
    {
        _packageStore = packageStore;
        _platform = platform;
        _bundledPackagePath = bundledPackagePath;
        _gamingConfigurationKeyPath = gamingConfigurationKeyPath;
        _stateKeyPath = stateKeyPath;
    }

    /// <summary>Shared instance for the settings snapshot (caches the package lookup).</summary>
    public static XboxGamingHomeService Shared { get; } = new();

    /// <summary>
    /// Read-only and silent: never throws, never prompts. Unknown or
    /// unreadable state means "not available", so the option stays hidden.
    /// </summary>
    public XboxGamingHomeSnapshot GetSnapshot(bool refresh = false)
    {
        try
        {
            var configuration = ReadConfiguration();
            var package = FindInstalledPackage(refresh);
            var active = SafeCall(_platform.IsFullScreenExperienceActive);
            var platformSupported =
                _platform.WindowsBuild >= MinimumWindowsBuild &&
                SafeCall(_platform.HasFullScreenExperienceApi) &&
                !SafeCall(_platform.IsDisabledByPolicy);
            // The Windows API exists on every 24H2+ build, also where Microsoft
            // has not rolled the feature out. Windows writes its home app /
            // startup values once the full screen experience is offered, so
            // they (or a running session, or our registered package) are the
            // silent sign that the Settings page exists on this PC.
            var offeredByWindows = configuration.HomeAppValuePresent ||
                configuration.StartupValuePresent ||
                active ||
                package is not null;
            var available = platformSupported && offeredByWindows;

            return new XboxGamingHomeSnapshot(
                Available: available,
                PackageBundled: File.Exists(_bundledPackagePath),
                Registered: package is not null,
                Selected: package is not null && IsOwnHomeApp(configuration.HomeApp),
                StartsAtSignIn: configuration.StartsAtSignIn,
                Active: active,
                DeveloperModeEnabled: SafeCall(_platform.IsDeveloperModeEnabled));
        }
        catch (Exception exception)
        {
            SteamStartupDiagnostics.Write($"Xbox full screen experience state could not be read: {exception.Message}");
            return XboxGamingHomeSnapshot.Unavailable;
        }
    }

    /// <summary>
    /// True when Windows will open the full screen experience at sign-in with
    /// Tools for Steam as its home app. The Console Mode sign-in task then
    /// leaves the start to Windows. Registry only, no package lookup.
    /// </summary>
    public bool IsTfsHomeAppStartingAtSignIn()
    {
        try
        {
            var configuration = ReadConfiguration();
            return configuration.StartsAtSignIn && IsOwnHomeApp(configuration.HomeApp);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Registers the home app package (turning Developer Mode on first, with
    /// one administrator prompt, when it is off). Throws
    /// <see cref="InvalidOperationException"/> with a user-facing message.
    /// </summary>
    public async Task<XboxGamingHomeSnapshot> EnableAsync(string executablePath, CancellationToken cancellationToken)
    {
        await _changeGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = GetSnapshot(refresh: true);
            if (!snapshot.Available)
            {
                throw new InvalidOperationException("This PC does not offer the Windows Xbox full screen experience.");
            }

            if (!snapshot.PackageBundled)
            {
                throw new InvalidOperationException(
                    "This Tools for Steam build does not include the home app package. Install the release build to use the Xbox full screen experience.");
            }

            WriteExecutablePath(executablePath);

            if (!_platform.IsDeveloperModeEnabled())
            {
                SteamStartupDiagnostics.Write("Xbox full screen experience: asking for approval to turn Windows Developer Mode on");
                var approved = await _platform.EnableDeveloperModeAsync(cancellationToken);
                if (!approved || !_platform.IsDeveloperModeEnabled())
                {
                    throw new InvalidOperationException(
                        "Windows Developer Mode is needed so Windows accepts the Tools for Steam home app. Approve the administrator prompt to continue.");
                }
            }

            var installed = _packageStore.FindInstalled();
            var bundledVersion = ReadBundledVersion();
            if (installed is null || (bundledVersion is not null && installed.Version < bundledVersion))
            {
                try
                {
                    await _packageStore.AddAsync(_bundledPackagePath, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    SteamStartupDiagnostics.Write($"Xbox full screen experience: home app registration failed: {exception}");
                    throw new InvalidOperationException(
                        $"Windows did not register the Tools for Steam home app: {exception.Message}");
                }

                SteamStartupDiagnostics.Write(
                    $"Xbox full screen experience: home app registered (bundled={bundledVersion?.ToString() ?? "unknown"} previous={installed?.Version.ToString() ?? "none"})");
            }

            InvalidatePackageCache();
            return GetSnapshot(refresh: true);
        }
        finally
        {
            _changeGate.Release();
        }
    }

    /// <summary>
    /// Removes the home app package. When Windows used it as home app, its
    /// own default home app takes over again. Refused while a session runs
    /// with TFS as home app, so nobody is pulled out of a running session.
    /// </summary>
    public async Task<XboxGamingHomeSnapshot> DisableAsync(CancellationToken cancellationToken)
    {
        await _changeGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = GetSnapshot(refresh: true);
            var installed = _packageStore.FindInstalled();
            if (installed is not null)
            {
                if (snapshot.Selected && snapshot.Active)
                {
                    throw new InvalidOperationException(
                        "Tools for Steam is the home app of the running Xbox full screen experience. Leave the full screen experience first, then turn this off.");
                }

                try
                {
                    await _packageStore.RemoveAsync(installed.FullName, cancellationToken);
                    ForgetOwnHomeAppSelection();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    SteamStartupDiagnostics.Write($"Xbox full screen experience: home app removal failed: {exception}");
                    throw new InvalidOperationException(
                        $"Windows did not remove the Tools for Steam home app: {exception.Message}");
                }

                SteamStartupDiagnostics.Write("Xbox full screen experience: home app removed");
            }

            DeleteExecutablePath();
            InvalidatePackageCache();
            return GetSnapshot(refresh: true);
        }
        finally
        {
            _changeGate.Release();
        }
    }

    public void OpenWindowsSettings() => _platform.OpenWindowsSettings();

    /// <summary>
    /// After a TFS update: brings an already registered home app package up
    /// to the bundled version, and repairs a launcher target that no longer
    /// exists. Never registers anything the user did not turn on, never runs
    /// during a session, never throws.
    /// </summary>
    public async Task SyncRegisteredPackageAsync(string executablePath, CancellationToken cancellationToken)
    {
        if (!await _changeGate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            var installed = _packageStore.FindInstalled();
            if (installed is null)
            {
                return;
            }

            // A dev build next to the installed one must not steal the target.
            var currentTarget = ReadExecutablePath();
            if (string.IsNullOrWhiteSpace(currentTarget) || !File.Exists(currentTarget))
            {
                WriteExecutablePath(executablePath);
            }

            var bundledVersion = ReadBundledVersion();
            if (bundledVersion is null ||
                installed.Version >= bundledVersion ||
                SafeCall(_platform.IsFullScreenExperienceActive) ||
                !SafeCall(_platform.IsDeveloperModeEnabled))
            {
                return;
            }

            await _packageStore.AddAsync(_bundledPackagePath, cancellationToken);
            InvalidatePackageCache();
            SteamStartupDiagnostics.Write($"Xbox full screen experience: home app updated {installed.Version} -> {bundledVersion}");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SteamStartupDiagnostics.Write($"Xbox full screen experience: home app update skipped: {exception.Message}");
        }
        finally
        {
            _changeGate.Release();
        }
    }

    /// <summary>
    /// Uninstall: removes the home app package when it starts this TFS
    /// install (or no install is recorded). Never throws.
    /// </summary>
    public void RemoveForUninstall(string executablePath)
    {
        try
        {
            var target = ReadExecutablePath();
            if (!string.IsNullOrWhiteSpace(target) && !PathsEqual(target, executablePath))
            {
                SteamStartupDiagnostics.Write("uninstall left the Xbox home app alone: it starts another TFS install");
                return;
            }

            var installed = _packageStore.FindInstalled();
            if (installed is not null)
            {
                _packageStore.RemoveAsync(installed.FullName, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(60))
                    .GetAwaiter()
                    .GetResult();
                ForgetOwnHomeAppSelection();
                SteamStartupDiagnostics.Write("uninstall removed the Xbox home app package");
            }

            DeleteExecutablePath();
        }
        catch (Exception exception)
        {
            SteamStartupDiagnostics.Write($"uninstall could not remove the Xbox home app package: {exception.Message}");
        }
    }

    internal static bool IsOwnHomeApp(string? homeApp)
    {
        var value = homeApp?.Trim() ?? string.Empty;
        return value.StartsWith(PackageName + "_", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("!" + ApplicationId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The first Windows package lookup in a process costs ~100 ms. A plain
    /// snapshot (also built on the console start path) never waits for it:
    /// it returns the last known result and refreshes in the background.
    /// Only refresh=true (setting changes, sign-in decision) waits.
    /// </summary>
    private GamingHomePackageInfo? FindInstalledPackage(bool refresh)
    {
        if (!refresh)
        {
            lock (_cacheGate)
            {
                if (DateTime.UtcNow >= _cachedPackageExpiresUtc && !_backgroundLookupRunning)
                {
                    _backgroundLookupRunning = true;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            LookUpInstalledPackage();
                        }
                        finally
                        {
                            lock (_cacheGate)
                            {
                                _backgroundLookupRunning = false;
                            }
                        }
                    });
                }

                return _cachedPackage;
            }
        }

        return LookUpInstalledPackage();
    }

    private GamingHomePackageInfo? LookUpInstalledPackage()
    {
        GamingHomePackageInfo? package;
        try
        {
            package = _packageStore.FindInstalled();
        }
        catch (Exception exception)
        {
            SteamStartupDiagnostics.Write($"Xbox home app package lookup failed: {exception.Message}");
            package = null;
        }

        lock (_cacheGate)
        {
            _cachedPackage = package;
            _cachedPackageExpiresUtc = DateTime.UtcNow + PackageCacheLifetime;
        }

        return package;
    }

    private void InvalidatePackageCache()
    {
        lock (_cacheGate)
        {
            _cachedPackageExpiresUtc = DateTime.MinValue;
        }
    }

    private Version? ReadBundledVersion()
    {
        try
        {
            var info = new FileInfo(_bundledPackagePath);
            if (!info.Exists)
            {
                return null;
            }

            if (_bundledVersionCache is { } cache &&
                cache.Path == info.FullName &&
                cache.WriteTimeUtc == info.LastWriteTimeUtc)
            {
                return cache.Version;
            }

            using var archive = ZipFile.OpenRead(info.FullName);
            var entry = archive.GetEntry("AppxManifest.xml");
            Version? version = null;
            if (entry is not null)
            {
                using var stream = entry.Open();
                var document = XDocument.Load(stream);
                var identity = document.Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "Identity");
                if (Version.TryParse(identity?.Attribute("Version")?.Value, out var parsed))
                {
                    version = parsed;
                }
            }

            _bundledVersionCache = (info.FullName, info.LastWriteTimeUtc, version);
            return version;
        }
        catch (Exception exception)
        {
            SteamStartupDiagnostics.Write($"Xbox home app package version could not be read: {exception.Message}");
            return null;
        }
    }

    private GamingConfiguration ReadConfiguration()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_gamingConfigurationKeyPath, writable: false);
        var homeAppValue = key?.GetValue(GamingHomeAppValueName);
        var startupValue = key?.GetValue(StartupToGamingHomeValueName);
        return new GamingConfiguration(
            HomeApp: homeAppValue as string,
            HomeAppValuePresent: homeAppValue is not null,
            StartupValuePresent: startupValue is not null,
            StartsAtSignIn: startupValue is int startup && startup != 0);
    }

    /// <summary>
    /// Only when TFS is the selected home app: drop that choice so Windows
    /// uses its own default home app instead of a removed package.
    /// </summary>
    private void ForgetOwnHomeAppSelection()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_gamingConfigurationKeyPath, writable: true);
            if (key is not null && IsOwnHomeApp(key.GetValue(GamingHomeAppValueName) as string))
            {
                key.DeleteValue(GamingHomeAppValueName, throwOnMissingValue: false);
                SteamStartupDiagnostics.Write("Xbox full screen experience: TFS is no longer the selected home app");
            }
        }
        catch (Exception exception)
        {
            SteamStartupDiagnostics.Write($"Xbox home app selection could not be cleared: {exception.Message}");
        }
    }

    private string? ReadExecutablePath()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_stateKeyPath, writable: false);
        return key?.GetValue(ExecutableValueName) as string;
    }

    private void WriteExecutablePath(string executablePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(_stateKeyPath, writable: true);
        key.SetValue(ExecutableValueName, executablePath, RegistryValueKind.String);
    }

    private void DeleteExecutablePath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_stateKeyPath, writable: true);
            key?.DeleteValue(ExecutableValueName, throwOnMissingValue: false);
        }
        catch
        {
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left.Trim().Trim('"')),
                Path.GetFullPath(right.Trim().Trim('"')),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeCall(Func<bool> probe)
    {
        try
        {
            return probe();
        }
        catch
        {
            return false;
        }
    }

    private sealed record GamingConfiguration(
        string? HomeApp,
        bool HomeAppValuePresent,
        bool StartupValuePresent,
        bool StartsAtSignIn);
}

/// <summary>Per-user package registration through the Windows deployment API (no PowerShell).</summary>
internal sealed class WindowsGamingHomePackageStore : IGamingHomePackageStore
{
    public GamingHomePackageInfo? FindInstalled()
    {
        var packageManager = new PackageManager();
        GamingHomePackageInfo? newest = null;
        foreach (var package in packageManager.FindPackagesForUser(
                     string.Empty,
                     XboxGamingHomeService.PackageName,
                     XboxGamingHomeService.PackagePublisher))
        {
            var id = package.Id;
            var version = new Version(id.Version.Major, id.Version.Minor, id.Version.Build, id.Version.Revision);
            if (newest is null || version > newest.Version)
            {
                newest = new GamingHomePackageInfo(id.FullName, id.FamilyName, version);
            }
        }

        return newest;
    }

    public async Task AddAsync(string packagePath, CancellationToken cancellationToken)
    {
        var packageManager = new PackageManager();
        var result = await packageManager
            .AddPackageAsync(new Uri(packagePath), null, DeploymentOptions.ForceTargetApplicationShutdown)
            .AsTask(cancellationToken);
        if (result.ExtendedErrorCode is not null)
        {
            throw new InvalidOperationException(result.ErrorText, result.ExtendedErrorCode);
        }
    }

    public async Task RemoveAsync(string packageFullName, CancellationToken cancellationToken)
    {
        var packageManager = new PackageManager();
        var result = await packageManager
            .RemovePackageAsync(packageFullName)
            .AsTask(cancellationToken);
        if (result.ExtendedErrorCode is not null)
        {
            throw new InvalidOperationException(result.ErrorText, result.ExtendedErrorCode);
        }
    }
}

internal sealed class WindowsGamingHomePlatform : IGamingHomePlatform
{
    private const string GamingExperienceLibrary = "api-ms-win-gaming-experience-l1-1-0.dll";
    private const string PolicyKeyPath = @"SOFTWARE\Microsoft\PolicyManager\current\device\Games";
    private const string DeveloperModeKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock";
    private const string DeveloperModeValueName = "AllowDevelopmentWithoutDevLicense";

    private static readonly Lazy<IsActiveDelegate?> IsActiveExport =
        new(LoadIsActiveExport, LazyThreadSafetyMode.ExecutionAndPublication);

    public int WindowsBuild => Environment.OSVersion.Version.Build;

    public bool HasFullScreenExperienceApi() => IsActiveExport.Value is not null;

    public bool IsFullScreenExperienceActive() => IsActiveExport.Value?.Invoke() == true;

    public bool IsDisabledByPolicy()
    {
        using var key = Registry.LocalMachine.OpenSubKey(PolicyKeyPath, writable: false);
        return key?.GetValue("DisableGamingFullScreenExperience") is int value && value != 0;
    }

    public bool IsDeveloperModeEnabled() => ReadDeveloperMode();

    public async Task<bool> EnableDeveloperModeAsync(CancellationToken cancellationToken)
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        Process? process;
        try
        {
            process = Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = SteamLoaderRuntime.EnableGamingHomeDeveloperModeArgument,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            SteamStartupDiagnostics.Write("Xbox full screen experience: administrator prompt was declined");
            return false;
        }

        if (process is null)
        {
            return false;
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0;
        }
    }

    public void OpenWindowsSettings()
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "ms-settings:gaming-fullscreen",
            UseShellExecute = true
        });
    }

    internal static bool ReadDeveloperMode()
    {
        using var key = Registry.LocalMachine.OpenSubKey(DeveloperModeKeyPath, writable: false);
        return key?.GetValue(DeveloperModeValueName) is int value && value == 1;
    }

    /// <summary>
    /// Elevated helper (--enable-gaming-home-developer-mode): the same value
    /// Windows Settings > System > For developers writes.
    /// </summary>
    internal static int EnableDeveloperModeElevated()
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(DeveloperModeKeyPath, writable: true);
            key.SetValue(DeveloperModeValueName, 1, RegistryValueKind.DWord);
            return ReadDeveloperMode() ? 0 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static IsActiveDelegate? LoadIsActiveExport()
    {
        // Older Windows builds have no full screen experience; the library or
        // export is simply missing there. The library stays loaded.
        if (!NativeLibrary.TryLoad(GamingExperienceLibrary, out var library) ||
            !NativeLibrary.TryGetExport(library, "IsGamingFullScreenExperienceActive", out var export))
        {
            return null;
        }

        return Marshal.GetDelegateForFunctionPointer<IsActiveDelegate>(export);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool IsActiveDelegate();
}
