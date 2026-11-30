using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SteamLoader.App.Infrastructure.SystemInfo;

/// <summary>
/// Battery and temperature readings for the system section in Steam's Performance tab.
/// Everything here works without admin rights: the battery comes from Windows' power status
/// and the battery class WMI provider (charge rate, capacity), temperatures and fan speeds from
/// the graphics driver's performance data (the same source as Task Manager's GPU temperature).
/// On an APU that is the temperature of the whole chip.
/// </summary>
public sealed class SystemSensorReader
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMilliseconds(1500);
    private readonly object _gate = new();
    private SystemSensorSnapshot? _cached;
    private DateTimeOffset _cachedAt;
    private string? _cpuName;

    public SystemSensorSnapshot Read()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_cached is not null && now - _cachedAt < CacheDuration)
            {
                return _cached;
            }

            _cpuName ??= ReadCpuName();
            var adapters = GraphicsAdapterSensors.Read();
            _cached = new SystemSensorSnapshot(
                ReadBattery(),
                BuildTemperatures(adapters, _cpuName),
                adapters.Where(adapter => adapter.FanRpm > 0)
                    .Select(adapter => new SystemFanReading(adapter.Name, adapter.FanRpm))
                    .ToArray(),
                now);
            _cachedAt = now;
            return _cached;
        }
    }

    internal static IReadOnlyList<SystemTemperatureReading> BuildTemperatures(
        IReadOnlyList<GraphicsAdapterReading> adapters,
        string cpuName)
    {
        var withTemperature = adapters.Where(adapter => adapter.TemperatureCelsius is > 0 and < 150).ToArray();
        return withTemperature
            .Select(adapter => new SystemTemperatureReading(
                IsApuGraphics(adapter.Name, cpuName, withTemperature.Length) ? "apu" : "gpu",
                adapter.Name,
                Math.Round(adapter.TemperatureCelsius, 1)))
            .ToArray();
    }

    /// <summary>"AMD Ryzen AI 9 HX 370 w/ Radeon 890M" + "AMD Radeon(TM) 890M Graphics": one chip.</summary>
    internal static bool IsApuGraphics(string adapterName, string cpuName, int adapterCount)
    {
        if (adapterCount != 1 || string.IsNullOrWhiteSpace(adapterName) || string.IsNullOrWhiteSpace(cpuName))
        {
            return false;
        }

        var cpu = cpuName.ToUpperInvariant();
        var gpu = adapterName.ToUpperInvariant();
        if (cpu.Contains("RADEON", StringComparison.Ordinal) && gpu.Contains("RADEON", StringComparison.Ordinal))
        {
            return true;
        }

        // Intel Core Ultra / Arc iGPU and Lunar Lake handhelds (MSI Claw).
        return cpu.Contains("INTEL", StringComparison.Ordinal) &&
               gpu.Contains("INTEL", StringComparison.Ordinal);
    }

    internal static SystemBatteryReading ReadBattery()
    {
        try
        {
            var status = SystemInformation.PowerStatus;
            if (status.BatteryChargeStatus.HasFlag(BatteryChargeStatus.NoSystemBattery) ||
                status.BatteryChargeStatus == BatteryChargeStatus.Unknown && status.BatteryLifePercent > 1)
            {
                return new SystemBatteryReading(false, -1, status.PowerLineStatus != PowerLineStatus.Offline, false, 0, -1, -1, -1);
            }

            var percent = status.BatteryLifePercent is >= 0 and <= 1
                ? (int)Math.Round(status.BatteryLifePercent * 100)
                : -1;
            var pluggedIn = status.PowerLineStatus != PowerLineStatus.Offline;
            var details = ReadBatteryDetails();
            var charging = details?.Charging ?? (pluggedIn && status.BatteryChargeStatus.HasFlag(BatteryChargeStatus.Charging));
            var rateMilliwatts = details is null ? 0 : charging ? details.ChargeRate : -details.DischargeRate;

            var minutesRemaining = status.BatteryLifeRemaining > 0 && !pluggedIn ? status.BatteryLifeRemaining / 60 : -1;
            if (minutesRemaining < 0 && !pluggedIn && details is { DischargeRate: > 0, RemainingCapacity: > 0 })
            {
                minutesRemaining = (int)Math.Round(details.RemainingCapacity * 60.0 / details.DischargeRate);
            }

            var minutesToFull = -1;
            if (charging && details is { ChargeRate: > 0, FullCapacity: > 0 } && details.FullCapacity > details.RemainingCapacity)
            {
                minutesToFull = (int)Math.Round((details.FullCapacity - details.RemainingCapacity) * 60.0 / details.ChargeRate);
            }

            return new SystemBatteryReading(
                true,
                percent,
                pluggedIn,
                charging,
                Math.Round(rateMilliwatts / 1000.0, 1),
                minutesRemaining,
                minutesToFull,
                details?.FullCapacity > 0 ? Math.Round(details.FullCapacity / 1000.0, 1) : -1);
        }
        catch
        {
            return new SystemBatteryReading(false, -1, true, false, 0, -1, -1, -1);
        }
    }

    private sealed record BatteryDetails(bool Charging, int ChargeRate, int DischargeRate, int RemainingCapacity, int FullCapacity);

    private static BatteryDetails? ReadBatteryDetails()
    {
        try
        {
            var options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(1) };
            using var statusSearcher = new ManagementObjectSearcher(
                new ManagementScope(@"root\wmi"),
                new ObjectQuery("SELECT Charging, ChargeRate, DischargeRate, RemainingCapacity FROM BatteryStatus"),
                options);
            var charging = false;
            var chargeRate = 0;
            var dischargeRate = 0;
            var remaining = 0;
            var found = false;
            foreach (var item in statusSearcher.Get())
            {
                using (item)
                {
                    found = true;
                    charging |= item["Charging"] is true;
                    chargeRate += ToInt(item["ChargeRate"]);
                    dischargeRate += ToInt(item["DischargeRate"]);
                    remaining += ToInt(item["RemainingCapacity"]);
                }
            }

            if (!found)
            {
                return null;
            }

            var full = 0;
            try
            {
                using var capacitySearcher = new ManagementObjectSearcher(
                    new ManagementScope(@"root\wmi"),
                    new ObjectQuery("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"),
                    options);
                foreach (var item in capacitySearcher.Get())
                {
                    using (item)
                    {
                        full += ToInt(item["FullChargedCapacity"]);
                    }
                }
            }
            catch
            {
            }

            return new BatteryDetails(charging, chargeRate, dischargeRate, remaining, full);
        }
        catch
        {
            return null;
        }
    }

    private static int ToInt(object? value)
    {
        try
        {
            var number = Convert.ToInt64(value);
            // Unknown rates are reported as 0x80000000 by some firmware.
            return number is < 0 or > 1_000_000 ? 0 : (int)number;
        }
        catch
        {
            return 0;
        }
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

public sealed record SystemSensorSnapshot(
    SystemBatteryReading Battery,
    IReadOnlyList<SystemTemperatureReading> Temperatures,
    IReadOnlyList<SystemFanReading> Fans,
    DateTimeOffset UpdatedAt);

/// <param name="RateWatts">Positive while charging, negative while discharging, 0 if unknown.</param>
/// <param name="FullCapacityWh">Current full charge capacity, -1 if unknown.</param>
public sealed record SystemBatteryReading(
    bool Present,
    int Percent,
    bool PluggedIn,
    bool Charging,
    double RateWatts,
    int MinutesRemaining,
    int MinutesToFull,
    double FullCapacityWh);

/// <param name="Kind">"apu" (CPU and graphics on one chip) or "gpu".</param>
public sealed record SystemTemperatureReading(string Kind, string Name, double Celsius);

public sealed record SystemFanReading(string Name, int Rpm);

internal sealed record GraphicsAdapterReading(string Name, double TemperatureCelsius, int FanRpm);

/// <summary>D3DKMT adapter performance data (WDDM 2.4+), no admin rights needed.</summary>
internal static class GraphicsAdapterSensors
{
    private const int AdapterRegistryInfoType = 8; // KMTQAITYPE_ADAPTERREGISTRYINFO
    private const int AdapterPerfDataType = 62; // KMTQAITYPE_ADAPTERPERFDATA

    public static IReadOnlyList<GraphicsAdapterReading> Read()
    {
        var result = new List<GraphicsAdapterReading>();
        try
        {
            var enumeration = new EnumAdapters2();
            if (D3DKMTEnumAdapters2(ref enumeration) != 0 || enumeration.NumAdapters == 0)
            {
                return result;
            }

            var size = Marshal.SizeOf<AdapterInfo>();
            var buffer = Marshal.AllocHGlobal(size * (int)enumeration.NumAdapters);
            try
            {
                enumeration.Adapters = buffer;
                if (D3DKMTEnumAdapters2(ref enumeration) != 0)
                {
                    return result;
                }

                for (var index = 0; index < enumeration.NumAdapters; index++)
                {
                    var adapter = Marshal.PtrToStructure<AdapterInfo>(buffer + (index * size));
                    try
                    {
                        if (!TryQuery(adapter.Handle, AdapterPerfDataType, out AdapterPerfData perf))
                        {
                            continue;
                        }

                        var name = TryQuery(adapter.Handle, AdapterRegistryInfoType, out AdapterRegistryInfo registry)
                            ? (registry.AdapterString ?? string.Empty).Trim()
                            : string.Empty;
                        if (perf.Temperature == 0 && perf.FanRpm == 0)
                        {
                            continue;
                        }

                        result.Add(new GraphicsAdapterReading(
                            string.IsNullOrWhiteSpace(name) ? "GPU" : name,
                            perf.Temperature / 10.0,
                            (int)Math.Min(perf.FanRpm, 20000)));
                    }
                    finally
                    {
                        var close = new CloseAdapter { Handle = adapter.Handle };
                        _ = D3DKMTCloseAdapter(ref close);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
        }

        return result;
    }

    private static bool TryQuery<T>(uint adapter, int type, out T value) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(default(T), buffer, false);
            var query = new QueryAdapterInfo
            {
                Adapter = adapter,
                Type = type,
                PrivateDriverData = buffer,
                PrivateDriverDataSize = (uint)size
            };
            if (D3DKMTQueryAdapterInfo(ref query) != 0)
            {
                value = default;
                return false;
            }

            value = Marshal.PtrToStructure<T>(buffer);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterInfo
    {
        public uint Handle;
        public uint LuidLowPart;
        public int LuidHighPart;
        public uint NumOfSources;
        public int PrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumAdapters2
    {
        public uint NumAdapters;
        public IntPtr Adapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo
    {
        public uint Adapter;
        public int Type;
        public IntPtr PrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CloseAdapter
    {
        public uint Handle;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct AdapterPerfData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOc;
        public ulong MemoryBandwidth;
        public ulong PcieBandwidth;
        public uint FanRpm;
        public uint Power;
        public uint Temperature; // deci-degrees Celsius
        public byte PowerStateOverride;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterRegistryInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string AdapterString;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string BiosString;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DacType;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ChipType;
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 enumeration);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo query);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref CloseAdapter close);
}
