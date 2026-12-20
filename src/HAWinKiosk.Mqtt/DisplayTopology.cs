using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace HAWinKiosk.Mqtt;

/// <summary>
/// Maps GDI device names (<c>\\.\DISPLAYn</c>) to stabler monitor keys and internal/external hints.
/// </summary>
internal static class DisplayTopology
{
    private const uint EddGetDeviceInterfaceName = 0x00000001;
    private const int DisplayDeviceActive = 0x1;
    private const int DisplayDevicePrimaryDevice = 0x4;
    private const int QdcOnlyActivePaths = 0x00000002;
    private const uint DisplayConfigDeviceInfoGetTargetName = 2;
    private const uint DisplayConfigOutputTechnologyInternal = 0x80000000;
    private const uint DisplayConfigTargetNameFlagInternal = 0x2;

    internal readonly record struct TargetInfo(string StableId, string? FriendlyName, bool IsInternal, bool IsPrimary);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DisplayConfigRational refreshRate;
        public uint scanLineOrdering;
        public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo sourceInfo;
        public DisplayConfigPathTargetInfo targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public uint infoType;
        public uint id;
        public Luid adapterId;
        // Enough padding for the largest mode union member used by QueryDisplayConfig.
        public ulong a, b, c, d, e, f, g, h;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigTargetDeviceName
    {
        public DisplayConfigDeviceInfoHeader header;
        public uint flags;
        public ushort edidManufactureId;
        public ushort edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string monitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public uint type;
        public uint size;
        public Luid adapterId;
        public uint id;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DisplayConfigPathInfo[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DisplayConfigModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigTargetDeviceName requestPacket);

    /// <summary>Lookup by GDI name without the <c>\\.\</c> prefix, lowercased (e.g. <c>display1</c>).</summary>
    internal static bool TryGet(string gdiDeviceKey, out TargetInfo info)
    {
        info = default;
        return Snapshot().TryGetValue(gdiDeviceKey, out info);
    }

    internal static Dictionary<string, TargetInfo> Snapshot()
    {
        var byGdi = new Dictionary<string, TargetInfo>(StringComparer.OrdinalIgnoreCase);
        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var internalPaths = LoadInternalDevicePaths();

        for (uint adapter = 0; ; adapter++)
        {
            var adapterDev = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, adapter, ref adapterDev, 0))
                break;

            for (uint mon = 0; ; mon++)
            {
                var monitor = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(adapterDev.DeviceName, mon, ref monitor, EddGetDeviceInterfaceName))
                    break;
                if (string.IsNullOrWhiteSpace(monitor.DeviceName))
                    continue;

                // Callers look up by adapter (display1), not monitor (display1\monitor0).
                // Prefer the first active monitor on each adapter.
                var gdiKey = NormalizeGdiKey(adapterDev.DeviceName);
                var isActive = (monitor.StateFlags & DisplayDeviceActive) != 0;
                if (byGdi.ContainsKey(gdiKey) && (!isActive || activeKeys.Contains(gdiKey)))
                    continue;
                if (isActive)
                    activeKeys.Add(gdiKey);

                var isPrimary = (adapterDev.StateFlags & DisplayDevicePrimaryDevice) != 0;
                var deviceId = monitor.DeviceID ?? "";
                var isInternal = internalPaths.Any(p =>
                    !string.IsNullOrEmpty(p) &&
                    (!string.IsNullOrEmpty(deviceId) &&
                     (deviceId.Contains(p, StringComparison.OrdinalIgnoreCase)
                      || p.Contains(deviceId, StringComparison.OrdinalIgnoreCase))));

                var raw = !string.IsNullOrWhiteSpace(deviceId)
                    ? deviceId
                    : (!string.IsNullOrWhiteSpace(monitor.DeviceKey) ? monitor.DeviceKey : monitor.DeviceName);
                var friendly = string.IsNullOrWhiteSpace(monitor.DeviceString) ? null : monitor.DeviceString.Trim();
                byGdi[gdiKey] = new TargetInfo(ToStableId(raw), friendly, isInternal, isPrimary);
            }
        }

        return byGdi;
    }

    private static HashSet<string> LoadInternalDevicePaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0
                || pathCount == 0)
                return paths;

            var pathArray = new DisplayConfigPathInfo[pathCount];
            var modeArray = new DisplayConfigModeInfo[modeCount];
            var pathCountRef = pathCount;
            var modeCountRef = modeCount;
            if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCountRef, pathArray, ref modeCountRef, modeArray, IntPtr.Zero) != 0)
                return paths;

            for (var i = 0; i < (int)pathCountRef; i++)
            {
                var path = pathArray[i];
                var isInternal = path.targetInfo.outputTechnology == DisplayConfigOutputTechnologyInternal;
                var name = new DisplayConfigTargetDeviceName
                {
                    header = new DisplayConfigDeviceInfoHeader
                    {
                        type = DisplayConfigDeviceInfoGetTargetName,
                        size = (uint)Marshal.SizeOf<DisplayConfigTargetDeviceName>(),
                        adapterId = path.targetInfo.adapterId,
                        id = path.targetInfo.id
                    }
                };
                if (DisplayConfigGetDeviceInfo(ref name) != 0)
                    continue;

                isInternal = isInternal || (name.flags & DisplayConfigTargetNameFlagInternal) != 0;
                if (!isInternal || string.IsNullOrWhiteSpace(name.monitorDevicePath))
                    continue;
                paths.Add(name.monitorDevicePath);
            }
        }
        catch
        {
            // Best-effort; callers fall back to DISPLAY indices / primary heuristic.
        }

        return paths;
    }

    private static string NormalizeGdiKey(string deviceName) =>
        deviceName.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? deviceName[4..].ToLowerInvariant()
            : deviceName.ToLowerInvariant();

    internal static string ToStableId(string raw)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw.Trim()));
        var hex = Convert.ToHexString(bytes.AsSpan(0, 8)).ToLowerInvariant();
        return "edid_" + hex;
    }
}
