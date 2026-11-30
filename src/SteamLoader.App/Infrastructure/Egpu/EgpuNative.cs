using System.Runtime.InteropServices;
using System.Text;

namespace SteamLoader.App.Infrastructure.Egpu;

/// <summary>One display adapter Windows knows, present or remembered (phantom).</summary>
internal sealed record GpuDevice(
    string InstanceId,
    string Name,
    string VendorId,
    string DeviceId,
    string SubsysId,
    bool Present,
    uint ProblemCode,
    bool HasDriver,
    string DriverVersion,
    string Service,
    string ParentInstanceId,
    bool IsTunneled,
    int SubClass,
    int CurrentLinkSpeed,
    int CurrentLinkWidth,
    int MaxLinkSpeed,
    int MaxLinkWidth,
    string LocationInfo);

/// <summary>What DXCore says about a running adapter.</summary>
internal sealed record DxAdapterInfo(
    string VendorId,
    string DeviceId,
    string SubsysId,
    long Luid,
    bool IsIntegrated,
    bool IsDetachable,
    bool IsHardware,
    ulong DedicatedMemory);

/// <summary>One monitor path from QueryDisplayConfig.</summary>
internal sealed record DisplayTarget(
    long AdapterLuid,
    uint TargetId,
    string MonitorName,
    bool Internal,
    bool Active,
    bool Available,
    bool Primary);

/// <summary>
/// Windows plumbing for the eGPU page: Configuration Manager (device list, PCIe
/// properties, enable state), DXCore (integrated / detachable flags) and
/// QueryDisplayConfig (which GPU a monitor hangs on). No admin rights needed.
/// </summary>
internal static class EgpuNative
{
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const uint CmGetIdListFilterClass = 0x00000200;
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint CmLocateDevnodePhantom = 0x00000001;
    private const uint CrSuccess = 0;
    private const uint DnHasProblem = 0x00000400;
    private const uint DnDriverLoaded = 0x00000002;

    private static readonly Guid DeviceGuid = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly Guid RelationsGuid = new("4340a6c5-93fa-4706-972c-7b648008a5a7");
    private static readonly Guid DriverGuid = new("a8b865dd-2e3d-4094-ad97-e593a70c75d6");
    private static readonly Guid PciGuid = new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");

    private static readonly DevPropKey DeviceDesc = new(DeviceGuid, 2);
    private static readonly DevPropKey Service = new(DeviceGuid, 6);
    private static readonly DevPropKey FriendlyName = new(DeviceGuid, 14);
    private static readonly DevPropKey LocationInfo = new(DeviceGuid, 15);
    private static readonly DevPropKey Parent = new(RelationsGuid, 8);
    private static readonly DevPropKey DriverVersion = new(DriverGuid, 3);
    private static readonly DevPropKey PciSubClass = new(PciGuid, 4);
    private static readonly DevPropKey PciCurrentLinkSpeed = new(PciGuid, 9);
    private static readonly DevPropKey PciCurrentLinkWidth = new(PciGuid, 10);
    private static readonly DevPropKey PciMaxLinkSpeed = new(PciGuid, 11);
    private static readonly DevPropKey PciMaxLinkWidth = new(PciGuid, 12);
    private static readonly DevPropKey PciIsTunneled = new(PciGuid, 47);

    // ---------------------------------------------------------------- devices

    /// <summary>Instance ids of display adapters; present only, or every remembered one.</summary>
    public static IReadOnlyList<string> ListDisplayAdapterIds(bool presentOnly)
    {
        var flags = CmGetIdListFilterClass | (presentOnly ? CmGetIdListFilterPresent : 0);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out var length, DisplayClassGuid, flags) != CrSuccess || length == 0)
            {
                return [];
            }

            var buffer = new char[length];
            var result = CM_Get_Device_ID_ListW(DisplayClassGuid, buffer, length, flags);
            if (result == 0x1A /* CR_BUFFER_SMALL: list grew between the calls */)
            {
                continue;
            }

            if (result != CrSuccess)
            {
                return [];
            }

            return new string(buffer)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(id => id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        return [];
    }

    public static GpuDevice? ReadGpu(string instanceId)
    {
        if (CM_Locate_DevNodeW(out var devInst, instanceId, CmLocateDevnodePhantom) != CrSuccess)
        {
            return null;
        }

        var present = CM_Get_DevNode_Status(out var status, out var problem, devInst, 0) == CrSuccess;
        var (vendor, device, subsys) = ParseHardwareIds(instanceId);
        var name = ReadString(devInst, FriendlyName);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = ReadString(devInst, DeviceDesc);
        }

        return new GpuDevice(
            instanceId,
            string.IsNullOrWhiteSpace(name) ? "Graphics card" : name.Trim(),
            vendor,
            device,
            subsys,
            present,
            present && (status & DnHasProblem) != 0 ? problem : 0,
            present && (status & DnDriverLoaded) != 0,
            ReadString(devInst, DriverVersion),
            ReadString(devInst, Service),
            ReadString(devInst, Parent),
            ReadBool(devInst, PciIsTunneled),
            (int)ReadUInt32(devInst, PciSubClass, uint.MaxValue),
            (int)ReadUInt32(devInst, PciCurrentLinkSpeed),
            (int)ReadUInt32(devInst, PciCurrentLinkWidth),
            (int)ReadUInt32(devInst, PciMaxLinkSpeed),
            (int)ReadUInt32(devInst, PciMaxLinkWidth),
            ReadString(devInst, LocationInfo));
    }

    /// <summary>Friendly names of present devices whose instance id starts with the prefix (e.g. USB4 routers).</summary>
    public static IReadOnlyList<(string InstanceId, string Name)> ListPresentDevices(string enumeratorPrefix)
    {
        if (CM_Get_Device_ID_List_SizeW(out var length, null, CmGetIdListFilterPresent) != CrSuccess || length == 0)
        {
            return [];
        }

        var buffer = new char[length];
        if (CM_Get_Device_ID_ListW(null, buffer, length, CmGetIdListFilterPresent) != CrSuccess)
        {
            return [];
        }

        var found = new List<(string, string)>();
        foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!id.StartsWith(enumeratorPrefix, StringComparison.OrdinalIgnoreCase) ||
                CM_Locate_DevNodeW(out var devInst, id, 0) != CrSuccess)
            {
                continue;
            }

            var name = ReadString(devInst, FriendlyName);
            found.Add((id, string.IsNullOrWhiteSpace(name) ? ReadString(devInst, DeviceDesc) : name));
        }

        return found;
    }

    /// <summary>"Scan for hardware changes" from the device tree root. Usually needs no admin rights.</summary>
    public static bool RescanDevices()
    {
        if (CM_Locate_DevNodeW(out var root, null, 0) != CrSuccess)
        {
            return false;
        }

        return CM_Reenumerate_DevNode(root, 0) == CrSuccess;
    }

    internal static (string Vendor, string Device, string Subsys) ParseHardwareIds(string instanceId)
    {
        static string Part(string text, string key)
        {
            var index = text.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return string.Empty;
            }

            var start = index + key.Length;
            var end = start;
            while (end < text.Length && Uri.IsHexDigit(text[end]))
            {
                end++;
            }

            return text[start..end].ToUpperInvariant();
        }

        return (Part(instanceId, "VEN_"), Part(instanceId, "DEV_"), Part(instanceId, "SUBSYS_"));
    }

    private static string ReadString(uint devInst, DevPropKey key)
    {
        var bytes = ReadProperty(devInst, key, out var type);
        if (bytes is null || (type != 0x12 /* STRING */ && type != 0x2012 /* STRING_LIST */))
        {
            return string.Empty;
        }

        var text = Encoding.Unicode.GetString(bytes);
        var end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    private static uint ReadUInt32(uint devInst, DevPropKey key, uint fallback = 0)
    {
        var bytes = ReadProperty(devInst, key, out var type);
        return bytes is { Length: >= 4 } && type == 0x07 /* UINT32 */ ? BitConverter.ToUInt32(bytes, 0) : fallback;
    }

    private static bool ReadBool(uint devInst, DevPropKey key)
    {
        var bytes = ReadProperty(devInst, key, out var type);
        return bytes is { Length: >= 1 } && type == 0x11 /* BOOLEAN */ && bytes[0] != 0;
    }

    private static byte[]? ReadProperty(uint devInst, DevPropKey key, out uint type)
    {
        uint size = 0;
        var result = CM_Get_DevNode_PropertyW(devInst, ref key, out type, null, ref size, 0);
        if (result != 0x1A /* CR_BUFFER_SMALL */ || size == 0 || size > 64 * 1024)
        {
            return null;
        }

        var buffer = new byte[size];
        return CM_Get_DevNode_PropertyW(devInst, ref key, out type, buffer, ref size, 0) == CrSuccess ? buffer : null;
    }

    // ----------------------------------------------------------------- DXCore

    private static readonly Guid DxCoreGraphicsAttribute = new("8c47866b-7583-450d-f0f0-6bada895af4b");
    private static readonly Guid IidAdapterFactory = new("78ee5945-c36e-4b13-a669-005dd11c0f06");
    private static readonly Guid IidAdapterList = new("526c7776-40e9-459b-b711-f32ad76dfc28");
    private static readonly Guid IidAdapter = new("f0db4c7f-fe5a-42a2-bd62-f2a6cf6fc83e");

    /// <summary>Running graphics adapters with DXCore's integrated / detachable flags. Empty if DXCore is missing.</summary>
    public static IReadOnlyList<DxAdapterInfo> ListDxAdapters()
    {
        var result = new List<DxAdapterInfo>();
        IntPtr factoryPointer = IntPtr.Zero;
        try
        {
            var factoryIid = IidAdapterFactory;
            if (DXCoreCreateAdapterFactory(ref factoryIid, out factoryPointer) < 0 || factoryPointer == IntPtr.Zero)
            {
                return result;
            }

            var factory = (IDXCoreAdapterFactory)Marshal.GetObjectForIUnknown(factoryPointer);
            var attributes = new[] { DxCoreGraphicsAttribute };
            var listIid = IidAdapterList;
            if (factory.CreateAdapterList(1, attributes, ref listIid, out var listPointer) < 0 || listPointer == IntPtr.Zero)
            {
                return result;
            }

            try
            {
                var list = (IDXCoreAdapterList)Marshal.GetObjectForIUnknown(listPointer);
                var count = list.GetAdapterCount();
                for (uint index = 0; index < count; index++)
                {
                    var adapterIid = IidAdapter;
                    if (list.GetAdapter(index, ref adapterIid, out var adapterPointer) < 0 || adapterPointer == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        var adapter = (IDXCoreAdapter)Marshal.GetObjectForIUnknown(adapterPointer);
                        var hardwareId = new byte[16];
                        if (!TryGetProperty(adapter, 3 /* HardwareID */, hardwareId))
                        {
                            continue;
                        }

                        var luid = new byte[8];
                        TryGetProperty(adapter, 0 /* InstanceLuid */, luid);
                        var memory = new byte[8];
                        TryGetProperty(adapter, 7 /* DedicatedAdapterMemory */, memory);
                        result.Add(new DxAdapterInfo(
                            BitConverter.ToUInt32(hardwareId, 0).ToString("X4"),
                            BitConverter.ToUInt32(hardwareId, 4).ToString("X4"),
                            BitConverter.ToUInt32(hardwareId, 8).ToString("X8"),
                            BitConverter.ToInt64(luid, 0),
                            ReadFlag(adapter, 12 /* IsIntegrated */),
                            ReadFlag(adapter, 13 /* IsDetachable */),
                            ReadFlag(adapter, 11 /* IsHardware */, fallback: true),
                            BitConverter.ToUInt64(memory, 0)));
                    }
                    finally
                    {
                        Marshal.Release(adapterPointer);
                    }
                }
            }
            finally
            {
                Marshal.Release(listPointer);
            }
        }
        catch
        {
            // DXCore exists from Windows 10 2004 on; without it the page falls back to PCI hints.
        }
        finally
        {
            if (factoryPointer != IntPtr.Zero)
            {
                Marshal.Release(factoryPointer);
            }
        }

        return result;
    }

    private static bool ReadFlag(IDXCoreAdapter adapter, uint property, bool fallback = false)
    {
        var buffer = new byte[1];
        return TryGetProperty(adapter, property, buffer) ? buffer[0] != 0 : fallback;
    }

    private static bool TryGetProperty(IDXCoreAdapter adapter, uint property, byte[] buffer)
    {
        try
        {
            if (!adapter.IsPropertySupported(property) ||
                adapter.GetPropertySize(property, out var size) < 0 ||
                size == 0 || (int)size > buffer.Length)
            {
                return false;
            }

            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                return adapter.GetProperty(property, size, handle.AddrOfPinnedObject()) >= 0;
            }
            finally
            {
                handle.Free();
            }
        }
        catch
        {
            return false;
        }
    }

    // -------------------------------------------------------------- displays

    private const uint QdcAllPaths = 0x00000001;
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const uint DisplayConfigPathActive = 0x00000001;
    private const uint DisplayConfigModeInfoTypeSource = 1;
    private const uint OutputTechnologyInternal = 0x80000000;
    private const uint OutputTechnologyDisplayPortEmbedded = 11;
    private const uint OutputTechnologyUdiEmbedded = 13;

    /// <summary>Every monitor Windows can drive right now, with the GPU it is plugged into.</summary>
    public static IReadOnlyList<DisplayTarget> ListDisplayTargets()
    {
        var active = QueryPaths(QdcOnlyActivePaths);
        var all = QueryPaths(QdcAllPaths);
        var targets = new Dictionary<(long, uint), DisplayTarget>();
        foreach (var path in active.Concat(all))
        {
            var key = (path.Target.AdapterLuid, path.Target.Id);
            if (targets.ContainsKey(key) || path.Target.TargetAvailable == 0)
            {
                continue;
            }

            var isActive = (path.Flags & DisplayConfigPathActive) != 0;
            var technology = path.Target.OutputTechnology;
            var name = ReadMonitorName(path.Target.AdapterLuid, path.Target.Id, out var reportedTechnology);
            technology = reportedTechnology ?? technology;
            targets[key] = new DisplayTarget(
                path.Target.AdapterLuid,
                path.Target.Id,
                name,
                technology == OutputTechnologyInternal ||
                technology == OutputTechnologyDisplayPortEmbedded ||
                technology == OutputTechnologyUdiEmbedded,
                isActive,
                true,
                isActive && path.SourceIsPrimary);
        }

        return targets.Values.ToArray();
    }

    private sealed record PathRow(PathTarget Target, uint Flags, bool SourceIsPrimary);

    private sealed record PathTarget(long AdapterLuid, uint Id, uint OutputTechnology, int TargetAvailable);

    private static IReadOnlyList<PathRow> QueryPaths(uint flags)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(flags, out var pathCount, out var modeCount) != 0)
            {
                return [];
            }

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            var result = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result == 122 /* ERROR_INSUFFICIENT_BUFFER */)
            {
                continue;
            }

            if (result != 0)
            {
                return [];
            }

            var rows = new List<PathRow>((int)pathCount);
            for (var index = 0; index < pathCount; index++)
            {
                var path = paths[index];
                var primary = false;
                var modeIndex = path.sourceInfo.modeInfoIdx;
                if ((path.flags & DisplayConfigPathActive) != 0 && modeIndex < modeCount &&
                    modes[modeIndex].infoType == DisplayConfigModeInfoTypeSource)
                {
                    primary = modes[modeIndex].sourcePositionX == 0 && modes[modeIndex].sourcePositionY == 0;
                }

                rows.Add(new PathRow(
                    new PathTarget(
                        ToLong(path.targetInfo.adapterId),
                        path.targetInfo.id,
                        path.targetInfo.outputTechnology,
                        path.targetInfo.targetAvailable),
                    path.flags,
                    primary));
            }

            return rows;
        }

        return [];
    }

    private static string ReadMonitorName(long adapterLuid, uint targetId, out uint? outputTechnology)
    {
        outputTechnology = null;
        var request = new DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = 2, // DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                adapterId = FromLong(adapterLuid),
                id = targetId,
            },
        };

        if (DisplayConfigGetDeviceInfo(ref request) != 0)
        {
            return string.Empty;
        }

        outputTechnology = request.outputTechnology;
        return request.monitorFriendlyDeviceName?.Trim() ?? string.Empty;
    }

    private static long ToLong(LUID luid) => ((long)luid.HighPart << 32) | luid.LowPart;

    private static LUID FromLong(long value) => new() { LowPart = (uint)(value & 0xFFFFFFFF), HighPart = (int)(value >> 32) };

    // ------------------------------------------------------------- interop

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey(Guid fmtid, uint pid)
    {
        public Guid Fmtid = fmtid;
        public uint Pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public uint refreshNumerator;
        public uint refreshDenominator;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    /// <summary>64 bytes; only the source-mode position is read from the union.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        [FieldOffset(0)] public uint infoType;
        [FieldOffset(4)] public uint id;
        [FieldOffset(8)] public LUID adapterId;
        [FieldOffset(28)] public int sourcePositionX;
        [FieldOffset(32)] public int sourcePositionY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_TARGET_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint flags;
        public uint outputTechnology;
        public ushort edidManufactureId;
        public ushort edidProductCodeId;
        public uint connectorInstance;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string monitorFriendlyDeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string monitorDevicePath;
    }

    [ComImport, Guid("78ee5945-c36e-4b13-a669-005dd11c0f06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXCoreAdapterFactory
    {
        [PreserveSig]
        int CreateAdapterList(
            uint numAttributes,
            [MarshalAs(UnmanagedType.LPArray)] Guid[] filterAttributes,
            ref Guid riid,
            out IntPtr ppvAdapterList);
    }

    [ComImport, Guid("526c7776-40e9-459b-b711-f32ad76dfc28"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXCoreAdapterList
    {
        [PreserveSig]
        int GetAdapter(uint index, ref Guid riid, out IntPtr ppvAdapter);

        [PreserveSig]
        uint GetAdapterCount();
    }

    [ComImport, Guid("f0db4c7f-fe5a-42a2-bd62-f2a6cf6fc83e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXCoreAdapter
    {
        [PreserveSig]
        [return: MarshalAs(UnmanagedType.U1)]
        bool IsValid();

        [PreserveSig]
        [return: MarshalAs(UnmanagedType.U1)]
        bool IsAttributeSupported(ref Guid attributeGuid);

        [PreserveSig]
        [return: MarshalAs(UnmanagedType.U1)]
        bool IsPropertySupported(uint property);

        [PreserveSig]
        int GetProperty(uint property, nuint bufferSize, IntPtr propertyData);

        [PreserveSig]
        int GetPropertySize(uint property, out nuint bufferSize);
    }

    [DllImport("dxcore.dll", ExactSpelling = true)]
    private static extern int DXCoreCreateAdapterFactory(ref Guid riid, out IntPtr ppvFactory);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Reenumerate_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint devInst,
        ref DevPropKey propertyKey,
        out uint propertyType,
        [Out] byte[]? buffer,
        ref uint bufferSize,
        uint flags);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);
}
