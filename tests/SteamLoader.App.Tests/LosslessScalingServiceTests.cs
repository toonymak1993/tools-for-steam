using System.Xml.Linq;
using SteamLoader.App.Infrastructure.PerfTab;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class LosslessScalingServiceTests
{
    private const string Settings = """
        <?xml version="1.0" encoding="utf-8"?>
        <Settings>
          <Hotkey>S</Hotkey>
          <HotkeyModifierKeys>Alt Control</HotkeyModifierKeys>
          <GameProfiles>
            <Profile>
              <Title>Default</Title>
              <ScalingType>Off</ScalingType>
              <LSFG3Mode1>FIXED</LSFG3Mode1>
              <LSFG3Multiplier>5</LSFG3Multiplier>
              <LSFG3Target>60</LSFG3Target>
              <FrameGeneration>LSFG3</FrameGeneration>
            </Profile>
            <Profile>
              <Title>Some Game</Title>
              <FrameGeneration>Off</FrameGeneration>
            </Profile>
          </GameProfiles>
        </Settings>
        """;

    [Fact]
    public void ReadsTheDefaultProfile()
    {
        var state = LosslessScalingService.ReadState(XDocument.Parse(Settings), running: true);

        Assert.True(state.Installed);
        Assert.True(state.Running);
        Assert.Equal("LSFG3", state.FrameGeneration);
        Assert.Equal(5, state.Multiplier);
        Assert.Equal("Off", state.ScalingType);
        Assert.Equal("Alt+Control+S", state.Hotkey);
    }

    [Fact]
    public void UpdatesOnlyTheDefaultProfile()
    {
        var document = XDocument.Parse(Settings);

        LosslessScalingService.ApplyUpdate(document, new LosslessScalingUpdate("LSFG3Adaptive", 3, 500, "FSR"));
        var state = LosslessScalingService.ReadState(document, running: false);

        Assert.Equal("LSFG3Adaptive", state.FrameGeneration);
        Assert.Equal(3, state.Multiplier);
        Assert.Equal(360, state.Target); // clamped
        Assert.Equal("FSR", state.ScalingType);
        var other = document.Root!.Element("GameProfiles")!.Elements("Profile").Last();
        Assert.Equal("Off", other.Element("FrameGeneration")!.Value);

        LosslessScalingService.ApplyUpdate(document, new LosslessScalingUpdate(FrameGeneration: "Off", ScalingType: "Bogus"));
        state = LosslessScalingService.ReadState(document, running: false);
        Assert.Equal("Off", state.FrameGeneration);
        Assert.Equal("FSR", state.ScalingType); // unknown types are ignored
    }

    [Theory]
    [InlineData("Alt Control", "S", 3, 'S')]
    [InlineData("Shift", "F11", 4, 0x7A)]
    [InlineData("Control", "D5", 2, '5')]
    [InlineData("", "", 0, 0)]
    public void ParsesLosslessScalingsHotkey(string modifiers, string key, int expectedModifiers, int expectedKey)
    {
        var (parsedModifiers, parsedKey) = LosslessScalingService.ParseHotkey(modifiers, key);

        Assert.Equal(expectedModifiers, parsedModifiers);
        Assert.Equal(expectedKey, parsedKey);
    }

    [Fact]
    public void ReportsNotInstalledWithoutTheApp()
    {
        var service = new LosslessScalingService(Path.Combine(Path.GetTempPath(), "missing-ls", "Settings.xml"), () => null);

        Assert.False(service.GetState().Installed);
    }
}
