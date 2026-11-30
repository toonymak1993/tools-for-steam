using SteamLoader.App.Infrastructure.Handheld;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class HybridGameProcessMonitorTests
{
    private static HandheldGameTdpProfile AppProfile(string executablePath, string title = "A Non-Steam Game") =>
        new(HybridGameProcessMonitor.KeyForExecutable(executablePath), string.Empty, title, executablePath, 15, DateTimeOffset.UtcNow);

    [Fact]
    public void Poll_DetectsStartedAppWithProfile()
    {
        var profile = AppProfile(@"C:\Games\Example\Game.exe");
        var monitor = new HybridGameProcessMonitor(
            null,
            () => [profile],
            _ => [new RunningProfileExecutable(4242, @"C:\Games\Example\Game.exe")],
            processId => processId == 4242);

        var running = monitor.Poll();

        Assert.NotNull(running);
        Assert.Equal(@"exe:c:\games\example\game.exe", running.Key);
        Assert.Equal(string.Empty, running.AppId);
        Assert.Equal("A Non-Steam Game", running.Title);
        Assert.Equal(4242, running.ProcessId);
    }

    [Fact]
    public void Poll_IgnoresRunningAppsWithoutProfile()
    {
        var scanned = false;
        var monitor = new HybridGameProcessMonitor(
            null,
            () => [],
            _ =>
            {
                scanned = true;
                return [new RunningProfileExecutable(4242, @"C:\Games\Example\Game.exe")];
            },
            _ => true);

        Assert.Null(monitor.Poll());
        Assert.False(scanned);
    }

    [Fact]
    public void Poll_KeepsStartedAppUntilItsProcessExits_WithoutRescanning()
    {
        var profile = AppProfile(@"C:\Games\Example\Game.exe");
        var scans = 0;
        var processAlive = true;
        var monitor = new HybridGameProcessMonitor(
            null,
            () => [profile],
            _ =>
            {
                scans++;
                return processAlive ? [new RunningProfileExecutable(4242, @"C:\Games\Example\Game.exe")] : [];
            },
            _ => processAlive);

        var started = monitor.Poll();
        var stillRunning = monitor.Poll();
        processAlive = false;
        var exited = monitor.Poll();

        Assert.NotNull(started);
        Assert.Same(started, stillRunning);
        Assert.Null(exited);
        Assert.Equal(2, scans);
    }

    [Fact]
    public void Poll_OnlyMatchesTheProfiledExecutablePath()
    {
        var profile = AppProfile(@"C:\Games\Example\Game.exe");
        var monitor = new HybridGameProcessMonitor(
            null,
            () => [profile],
            _ => [new RunningProfileExecutable(7, @"D:\Other\Game.exe")],
            _ => true);

        Assert.Null(monitor.Poll());
    }

    [Fact]
    public void KeyForExecutable_IsLowercaseFullPath()
    {
        Assert.Equal(
            @"exe:c:\program files\obs-studio\bin\64bit\obs64.exe",
            HybridGameProcessMonitor.KeyForExecutable(@"C:\Program Files\obs-studio\bin\64bit\obs64.exe"));
    }
}
