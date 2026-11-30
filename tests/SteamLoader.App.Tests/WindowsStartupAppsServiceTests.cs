using SteamLoader.App.Infrastructure.SystemTools;
using Xunit;
using Xunit.Abstractions;

namespace SteamLoader.App.Tests;

public sealed class WindowsStartupAppsServiceTests
{
    private readonly ITestOutputHelper _output;

    public WindowsStartupAppsServiceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(new byte[] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0x04, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0x03, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 }, false)]
    [InlineData(new byte[] { 0x07, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, false)]
    public void ApprovedValueFollowsTaskManagerFormat(byte[]? value, bool expectedEnabled)
    {
        Assert.Equal(expectedEnabled, WindowsStartupAppsService.IsApprovedValue(value));
    }

    [Fact]
    public void CreatedApprovedValuesRoundTrip()
    {
        var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var disabled = WindowsStartupAppsService.CreateApprovedValue(false, now);
        var enabled = WindowsStartupAppsService.CreateApprovedValue(true, now);

        Assert.Equal(12, disabled.Length);
        Assert.Equal(0x03, disabled[0]);
        Assert.Equal(now.ToFileTimeUtc(), BitConverter.ToInt64(disabled, 4));
        Assert.False(WindowsStartupAppsService.IsApprovedValue(disabled));
        Assert.Equal(new byte[] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, enabled);
        Assert.True(WindowsStartupAppsService.IsApprovedValue(enabled));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\app.exe\" --background", "C:\\Program Files\\App\\app.exe")]
    [InlineData("C:\\Tools\\tray.exe -silent", "C:\\Tools\\tray.exe")]
    [InlineData("C:\\Program Files\\No Quotes\\tool.exe /autostart", "C:\\Program Files\\No Quotes\\tool.exe")]
    [InlineData("rundll32.exe C:\\Windows\\x.dll,Run", "rundll32.exe")]
    public void ExecutablePathIsTakenFromTheCommand(string command, string expected)
    {
        Assert.Equal(expected, WindowsStartupAppsService.ResolveExecutablePath(command));
    }

    [Theory]
    [InlineData(new[] { "--set-startup-apps-elevated", "0123456789abcdef0123456789abcdef" }, true, "0123456789abcdef0123456789abcdef")]
    [InlineData(new[] { "--set-startup-apps-elevated", "..\\evil" }, true, "")]
    [InlineData(new[] { "--set-startup-apps-elevated" }, true, "")]
    [InlineData(new[] { "--tray" }, false, "")]
    public void ElevatedWorkerOnlyAcceptsAToken(string[] args, bool expectedMatch, string expectedToken)
    {
        Assert.Equal(expectedMatch, WindowsStartupAppsElevatedWorker.TryParseArguments(args, out var token));
        Assert.Equal(expectedToken, token);
    }

    /// <summary>Reads this PC's startup entries (no writes) and checks TFS and Steam are never offered.</summary>
    [Fact]
    public void SnapshotNeverListsToolsForSteamOrSteam()
    {
        var snapshot = new WindowsStartupAppsService(message => _output.WriteLine(message)).GetSnapshot();

        foreach (var entry in snapshot.Entries)
        {
            _output.WriteLine(
                $"{entry.Group,-6} {(entry.Enabled ? "on " : "off")} {(entry.CanChange ? "" : "locked ")}{(entry.NeedsAdmin ? "admin " : "")}{entry.Name} | {entry.Publisher} | {entry.Id}");
            Assert.DoesNotMatch("(?i)(toolsforsteam|steamloader)\\.exe", entry.Command);
            Assert.DoesNotMatch("(?i)(^|[\\\\/\"\\s])steam\\.exe", entry.Command);
            Assert.False(entry.Id.StartsWith("task:\\ToolsForSteam\\", StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(snapshot.Entries.Count, snapshot.TotalCount);
    }
}
