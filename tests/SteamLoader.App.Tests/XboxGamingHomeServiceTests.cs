using System.IO.Compression;
using Microsoft.Win32;
using SteamLoader.App.Services;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class XboxGamingHomeServiceTests : IDisposable
{
    private const string OwnAumid = "ToolsForSteam.GamingHome_cg9w5rrjq6tpc!App";
    private readonly string _root = $@"Software\SteamLoaderTests\{Guid.NewGuid():N}";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tfs-gaming-home-tests", Guid.NewGuid().ToString("N"));
    private readonly FakePackageStore _store = new();
    private readonly FakePlatform _platform = new();

    private string ConfigurationPath => $@"{_root}\GamingConfiguration";

    private string StatePath => $@"{_root}\State";

    private string BundledPath => Path.Combine(_directory, "GamingHome", XboxGamingHomeService.BundledPackageFileName);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void StaysHiddenWithoutTheWindowsFullScreenExperience()
    {
        SetConfiguration(homeApp: "Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App", startup: 0);

        _platform.HasApi = false;
        Assert.False(CreateService().GetSnapshot(refresh: true).Available);

        _platform.HasApi = true;
        _platform.WindowsBuild = 22631;
        Assert.False(CreateService().GetSnapshot(refresh: true).Available);

        _platform.WindowsBuild = 26200;
        _platform.DisabledByPolicy = true;
        Assert.False(CreateService().GetSnapshot(refresh: true).Available);
    }

    [Fact]
    public void ApiAloneIsNotEnoughWhenWindowsNeverOfferedTheFeature()
    {
        Assert.False(CreateService().GetSnapshot(refresh: true).Available);

        SetConfiguration(homeApp: null, startup: 0);
        Assert.True(CreateService().GetSnapshot(refresh: true).Available);
    }

    [Fact]
    public void SelectedOnlyWhenRegisteredAndChosenInWindows()
    {
        SetConfiguration(homeApp: OwnAumid, startup: 1);
        var service = CreateService();

        var unregistered = service.GetSnapshot(refresh: true);
        Assert.True(unregistered.Available);
        Assert.False(unregistered.Registered);
        Assert.False(unregistered.Selected);

        _store.Installed = new GamingHomePackageInfo("full", "ToolsForSteam.GamingHome_cg9w5rrjq6tpc", new Version(0, 2, 0, 0));
        var registered = service.GetSnapshot(refresh: true);
        Assert.True(registered.Registered);
        Assert.True(registered.Selected);
        Assert.True(registered.StartsAtSignIn);
        Assert.True(service.IsTfsHomeAppStartingAtSignIn());

        SetConfiguration(homeApp: "ORBIT.GamingHome_cg9w5rrjq6tpc!ORBIT", startup: 1);
        Assert.False(service.GetSnapshot(refresh: true).Selected);
        Assert.False(service.IsTfsHomeAppStartingAtSignIn());
    }

    [Theory]
    [InlineData(OwnAumid, true)]
    [InlineData("toolsforsteam.gaminghome_abc!app", true)]
    [InlineData("GCM.ToolsForSteam.XboxHost_kpg9gzy2ksp2j!App", false)]
    [InlineData("ToolsForSteam.GamingHome_cg9w5rrjq6tpc!Other", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RecognizesOnlyItsOwnHomeApp(string? homeApp, bool expected)
    {
        Assert.Equal(expected, XboxGamingHomeService.IsOwnHomeApp(homeApp));
    }

    [Fact]
    public async Task EnableRefusesABuildWithoutThePackage()
    {
        SetConfiguration(homeApp: null, startup: 0);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().EnableAsync(@"C:\TFS\ToolsForSteam.exe", CancellationToken.None));

        Assert.Contains("does not include the home app package", error.Message);
        Assert.Empty(_store.Added);
    }

    [Fact]
    public async Task EnableStopsWhenDeveloperModeIsDeclined()
    {
        SetConfiguration(homeApp: null, startup: 0);
        WriteBundledPackage("0.2.0.0");
        _platform.DeveloperMode = false;
        _platform.ApproveDeveloperMode = false;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().EnableAsync(@"C:\TFS\ToolsForSteam.exe", CancellationToken.None));

        Assert.Equal(1, _platform.DeveloperModeRequests);
        Assert.Empty(_store.Added);
    }

    [Fact]
    public async Task EnableTurnsDeveloperModeOnRegistersAndRecordsTheTarget()
    {
        SetConfiguration(homeApp: null, startup: 0);
        WriteBundledPackage("0.2.0.0");
        _platform.DeveloperMode = false;
        _platform.ApproveDeveloperMode = true;

        var snapshot = await CreateService().EnableAsync(@"C:\TFS\ToolsForSteam.exe", CancellationToken.None);

        Assert.Equal(1, _platform.DeveloperModeRequests);
        Assert.Equal(new[] { BundledPath }, _store.Added);
        Assert.True(snapshot.Registered);
        Assert.False(snapshot.Selected);
        Assert.Equal(@"C:\TFS\ToolsForSteam.exe", ReadState(XboxGamingHomeService.ExecutableValueName));
        // Windows Settings stays the owner of the home app choice.
        Assert.Null(ReadConfiguration("GamingHomeApp"));
    }

    [Fact]
    public async Task EnableDoesNotReregisterACurrentPackage()
    {
        SetConfiguration(homeApp: null, startup: 0);
        WriteBundledPackage("0.2.0.0");
        _store.Installed = new GamingHomePackageInfo("full", "family", new Version(0, 2, 0, 0));

        await CreateService().EnableAsync(@"C:\TFS\ToolsForSteam.exe", CancellationToken.None);

        Assert.Empty(_store.Added);
    }

    [Fact]
    public async Task DisableIsRefusedDuringASessionThatUsesTfs()
    {
        SetConfiguration(homeApp: OwnAumid, startup: 1);
        _store.Installed = new GamingHomePackageInfo("full", "family", new Version(0, 2, 0, 0));
        _platform.Active = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().DisableAsync(CancellationToken.None));

        Assert.Empty(_store.Removed);
        Assert.Equal(OwnAumid, ReadConfiguration("GamingHomeApp"));
    }

    [Fact]
    public async Task DisableRemovesThePackageAndOnlyItsOwnHomeAppChoice()
    {
        SetConfiguration(homeApp: OwnAumid, startup: 1);
        _store.Installed = new GamingHomePackageInfo("full-name", "family", new Version(0, 2, 0, 0));
        WriteState(XboxGamingHomeService.ExecutableValueName, @"C:\TFS\ToolsForSteam.exe");

        var snapshot = await CreateService().DisableAsync(CancellationToken.None);

        Assert.Equal(new[] { "full-name" }, _store.Removed);
        Assert.False(snapshot.Registered);
        Assert.Null(ReadConfiguration("GamingHomeApp"));
        // The startup choice belongs to the user; TFS never changes it.
        Assert.Equal(1, ReadConfiguration("StartupToGamingHome"));
        Assert.Null(ReadState(XboxGamingHomeService.ExecutableValueName));

        SetConfiguration(homeApp: "ORBIT.GamingHome_cg9w5rrjq6tpc!ORBIT", startup: 1);
        _store.Installed = new GamingHomePackageInfo("full-name", "family", new Version(0, 2, 0, 0));
        await CreateService().DisableAsync(CancellationToken.None);
        Assert.Equal("ORBIT.GamingHome_cg9w5rrjq6tpc!ORBIT", ReadConfiguration("GamingHomeApp"));
    }

    [Fact]
    public async Task SyncUpdatesAnOlderPackageButKeepsAnExistingTarget()
    {
        var existingTarget = Path.Combine(_directory, "installed", "ToolsForSteam.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(existingTarget)!);
        File.WriteAllText(existingTarget, string.Empty);
        WriteState(XboxGamingHomeService.ExecutableValueName, existingTarget);
        WriteBundledPackage("0.2.1.0");
        _store.Installed = new GamingHomePackageInfo("full", "family", new Version(0, 2, 0, 0));

        await CreateService().SyncRegisteredPackageAsync(@"C:\dev\bin\Debug\ToolsForSteam.exe", CancellationToken.None);

        Assert.Equal(new[] { BundledPath }, _store.Added);
        Assert.Equal(existingTarget, ReadState(XboxGamingHomeService.ExecutableValueName));
    }

    [Fact]
    public async Task SyncNeverRegistersWhatTheUserDidNotTurnOn()
    {
        WriteBundledPackage("0.2.1.0");

        await CreateService().SyncRegisteredPackageAsync(@"C:\TFS\ToolsForSteam.exe", CancellationToken.None);

        Assert.Empty(_store.Added);
        Assert.Null(ReadState(XboxGamingHomeService.ExecutableValueName));
    }

    [Fact]
    public void UninstallLeavesAHomeAppOfAnotherInstallAlone()
    {
        _store.Installed = new GamingHomePackageInfo("full", "family", new Version(0, 2, 0, 0));
        WriteState(XboxGamingHomeService.ExecutableValueName, @"C:\Other\ToolsForSteam.exe");

        CreateService().RemoveForUninstall(@"C:\TFS\ToolsForSteam.exe");
        Assert.Empty(_store.Removed);

        CreateService().RemoveForUninstall(@"C:\Other\ToolsForSteam.exe");
        Assert.Equal(new[] { "full" }, _store.Removed);
    }

    private XboxGamingHomeService CreateService()
    {
        return new XboxGamingHomeService(_store, _platform, BundledPath, ConfigurationPath, StatePath);
    }

    private void SetConfiguration(string? homeApp, int startup)
    {
        using var key = Registry.CurrentUser.CreateSubKey(ConfigurationPath);
        if (homeApp is null)
        {
            key.DeleteValue("GamingHomeApp", throwOnMissingValue: false);
        }
        else
        {
            key.SetValue("GamingHomeApp", homeApp, RegistryValueKind.String);
        }

        key.SetValue("StartupToGamingHome", startup, RegistryValueKind.DWord);
    }

    private object? ReadConfiguration(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(ConfigurationPath);
        return key?.GetValue(name);
    }

    private void WriteState(string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(StatePath);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private object? ReadState(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(StatePath);
        return key?.GetValue(name);
    }

    private void WriteBundledPackage(string version)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(BundledPath)!);
        if (File.Exists(BundledPath))
        {
            File.Delete(BundledPath);
        }

        using var archive = ZipFile.Open(BundledPath, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("AppxManifest.xml");
        using var writer = new StreamWriter(entry.Open());
        writer.Write(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
            $"<Identity Name=\"{XboxGamingHomeService.PackageName}\" Version=\"{version}\" />" +
            "</Package>");
    }

    private sealed class FakePackageStore : IGamingHomePackageStore
    {
        public GamingHomePackageInfo? Installed { get; set; }

        public List<string> Added { get; } = new();

        public List<string> Removed { get; } = new();

        public GamingHomePackageInfo? FindInstalled() => Installed;

        public Task AddAsync(string packagePath, CancellationToken cancellationToken)
        {
            Added.Add(packagePath);
            Installed = new GamingHomePackageInfo("added", "ToolsForSteam.GamingHome_cg9w5rrjq6tpc", new Version(9, 9, 9, 9));
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string packageFullName, CancellationToken cancellationToken)
        {
            Removed.Add(packageFullName);
            Installed = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FakePlatform : IGamingHomePlatform
    {
        public int WindowsBuild { get; set; } = 26200;

        public bool HasApi { get; set; } = true;

        public bool Active { get; set; }

        public bool DisabledByPolicy { get; set; }

        public bool DeveloperMode { get; set; } = true;

        public bool ApproveDeveloperMode { get; set; }

        public int DeveloperModeRequests { get; private set; }

        public bool HasFullScreenExperienceApi() => HasApi;

        public bool IsFullScreenExperienceActive() => Active;

        public bool IsDisabledByPolicy() => DisabledByPolicy;

        public bool IsDeveloperModeEnabled() => DeveloperMode;

        public Task<bool> EnableDeveloperModeAsync(CancellationToken cancellationToken)
        {
            DeveloperModeRequests++;
            if (ApproveDeveloperMode)
            {
                DeveloperMode = true;
            }

            return Task.FromResult(ApproveDeveloperMode);
        }

        public void OpenWindowsSettings()
        {
        }
    }
}
