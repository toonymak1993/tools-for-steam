using SteamLoader.App.Services;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class ManualModeSteamExitTrackerTests
{
    private static readonly DateTime Start = new(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ShouldExit_OnlyAfterSteamWasGoneForTheWholeGrace()
    {
        var tracker = new ManualModeSteamExitTracker(Start);

        Assert.False(tracker.ShouldExit(steamRunning: true, Start.AddSeconds(5)));
        Assert.False(tracker.ShouldExit(steamRunning: false, Start.AddSeconds(10)));
        Assert.False(tracker.ShouldExit(steamRunning: false, Start.AddSeconds(30)));
        Assert.True(tracker.ShouldExit(
            steamRunning: false,
            Start.AddSeconds(10) + ManualModeSteamExitTracker.SteamGoneGrace));
    }

    [Fact]
    public void ShouldExit_ASteamRestartInBetweenStartsTheGraceOver()
    {
        var tracker = new ManualModeSteamExitTracker(Start);
        tracker.ShouldExit(steamRunning: true, Start);
        tracker.ShouldExit(steamRunning: false, Start.AddSeconds(5));

        // Steam is back before the grace ran out (TFS or an update restarted it).
        Assert.False(tracker.ShouldExit(steamRunning: true, Start.AddSeconds(20)));
        Assert.False(tracker.ShouldExit(steamRunning: false, Start.AddSeconds(25)));
        Assert.False(tracker.ShouldExit(steamRunning: false, Start.AddSeconds(60)));
        Assert.True(tracker.ShouldExit(
            steamRunning: false,
            Start.AddSeconds(25) + ManualModeSteamExitTracker.SteamGoneGrace));
    }

    [Fact]
    public void ShouldExit_WaitsLongerWhenSteamNeverStarted()
    {
        var tracker = new ManualModeSteamExitTracker(Start);

        Assert.False(tracker.ShouldExit(steamRunning: false, Start.AddMinutes(1)));
        Assert.False(tracker.ShouldExit(steamRunning: false, Start.AddMinutes(2)));
        Assert.True(tracker.ShouldExit(
            steamRunning: false,
            Start + ManualModeSteamExitTracker.SteamNeverStartedGrace));
    }

    [Fact]
    public void Reset_ForgetsAnEarlierSteamSession()
    {
        var tracker = new ManualModeSteamExitTracker(Start);
        tracker.ShouldExit(steamRunning: true, Start);
        tracker.ShouldExit(steamRunning: false, Start.AddSeconds(5));

        var resetAt = Start.AddSeconds(30);
        tracker.Reset(resetAt);

        Assert.False(tracker.ShouldExit(steamRunning: false, Start.AddMinutes(2)));
        Assert.True(tracker.ShouldExit(
            steamRunning: false,
            resetAt + ManualModeSteamExitTracker.SteamNeverStartedGrace));
    }
}
