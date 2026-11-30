using SteamLoader.App.Infrastructure.Egpu;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class EgpuServiceTests
{
    [Theory]
    [InlineData("", "egpu", "GpuPreference=2;")]
    [InlineData("AppStatus=0;", "egpu", "AppStatus=0;GpuPreference=2;")]
    [InlineData("AutoHDREnable=0;GpuPreference=2;", "igpu", "AutoHDREnable=0;GpuPreference=1;")]
    [InlineData("SwapEffectUpgradeEnable=1;GpuPreference=1;", "auto", "SwapEffectUpgradeEnable=1;")]
    [InlineData("GpuPreference=2;", "auto", "")]
    public void Merge_keeps_windows_flags_and_only_changes_the_gpu(string current, string preference, string expected)
    {
        Assert.Equal(expected, GpuPreferenceRegistry.Merge(current, preference));
    }

    [Theory]
    [InlineData("GpuPreference=2;", "egpu")]
    [InlineData("AutoHDREnable=1;GpuPreference=1;", "igpu")]
    [InlineData("GpuPreference=0;", "auto")]
    [InlineData("AppStatus=0;", "auto")]
    public void FromData_reads_the_windows_choice(string data, string expected)
    {
        Assert.Equal(expected, GpuPreferenceRegistry.FromData(data));
    }

    [Fact]
    public void Ids_are_read_from_the_pci_instance_id()
    {
        var (vendor, device, subsys) = EgpuNative.ParseHardwareIds(@"PCI\VEN_10DE&DEV_2C05&SUBSYS_41821458&REV_A1\9B7A55EA5D2DB04800");
        Assert.Equal("10DE", vendor);
        Assert.Equal("2C05", device);
        Assert.Equal("41821458", subsys);
    }

    [Fact]
    public void Tunneled_card_is_a_usb4_egpu_even_on_a_desktop()
    {
        var gpu = Gpu("10DE", tunneled: true);
        Assert.Equal("usb4", EgpuService.ClassifyExternal(gpu, null, portableChassis: false, knownExternal: false));
    }

    [Fact]
    public void Discrete_card_on_a_handheld_is_an_oculink_egpu()
    {
        // Ayaneo 3 + RTX 5070 Ti: not tunneled, straight on a root port.
        var gpu = Gpu("10DE");
        Assert.Equal("oculink", EgpuService.ClassifyExternal(gpu, null, portableChassis: true, knownExternal: false));
    }

    [Fact]
    public void Discrete_card_in_a_desktop_is_not_an_egpu()
    {
        Assert.Equal(string.Empty, EgpuService.ClassifyExternal(Gpu("10DE"), null, portableChassis: false, knownExternal: false));
    }

    [Fact]
    public void Remembered_external_card_stays_external()
    {
        Assert.Equal("oculink", EgpuService.ClassifyExternal(Gpu("1002"), null, portableChassis: false, knownExternal: true));
    }

    [Fact]
    public void Dxcore_integrated_flag_wins()
    {
        var dx = new DxAdapterInfo("1002", "150E", "01241002", 1, IsIntegrated: true, IsDetachable: false, IsHardware: true, 0);
        Assert.True(EgpuService.IsIntegrated(Gpu("1002", subClass: 0x80), dx, dxAvailable: true));
        Assert.False(EgpuService.IsIntegrated(Gpu("10DE"), dx with { IsIntegrated = false }, dxAvailable: true));
    }

    [Fact]
    public void Without_dxcore_amd_apu_and_intel_igpu_are_integrated()
    {
        Assert.True(EgpuService.IsIntegrated(Gpu("1002", subClass: 0x80), null, dxAvailable: true));
        Assert.True(EgpuService.IsIntegrated(Gpu("8086", location: "PCI bus 0, device 2, function 0"), null, dxAvailable: true));
        Assert.False(EgpuService.IsIntegrated(Gpu("10DE"), null, dxAvailable: true));
        Assert.False(EgpuService.IsIntegrated(Gpu("1002", present: false, subClass: 0x80), null, dxAvailable: true));
    }

    [Theory]
    [InlineData("USB4 Router (1.0), ASMedia - 246x", "ASMedia 246x")]
    [InlineData("Intel JHL9580", "Intel JHL9580")]
    public void Dock_names_are_shortened(string raw, string expected)
    {
        Assert.Equal(expected, EgpuService.CleanDockName(raw));
    }

    [Fact]
    public void Gpu_names_lose_trademark_marks()
    {
        Assert.Equal("AMD Radeon 890M Graphics", EgpuService.CleanGpuName("AMD Radeon(TM) 890M Graphics"));
    }

    private static GpuDevice Gpu(
        string vendor,
        bool tunneled = false,
        bool present = true,
        int subClass = 0,
        string location = "PCI bus 197, device 0, function 0") =>
        new(
            $@"PCI\VEN_{vendor}&DEV_0001&SUBSYS_00000000&REV_00\1",
            "Test GPU",
            vendor,
            "0001",
            "00000000",
            present,
            0,
            true,
            "1.0",
            "driver",
            string.Empty,
            tunneled,
            subClass,
            4,
            4,
            5,
            16,
            location);
}
