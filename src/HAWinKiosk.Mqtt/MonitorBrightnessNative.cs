using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HAWinKiosk.Mqtt;

internal static class MonitorBrightnessNative
{
    private const byte LuminanceVcpCode = 0x10;

    internal readonly record struct Reading(string Id, string Description, int Percent, bool IsInternal);
    private readonly record struct Range(uint Minimum, uint Current, uint Maximum);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count,
        [Out] PhysicalMonitor[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitor(IntPtr monitor);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code,
        IntPtr codeType, out uint current, out uint maximum);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr monitor, out uint minimum, out uint current, out uint maximum);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr monitor, uint value);

    /// <param name="vcpOnly">
    /// When true, only include monitors that answer DDC/CI VCP 0x10 (typical external panels).
    /// </param>
    internal static List<Reading> ReadMonitors(bool vcpOnly = false)
    {
        var readings = new List<Reading>();
        var topology = DisplayTopology.Snapshot();
        VisitMonitors(null, topology, (id, monitor, meta) =>
        {
            var ok = vcpOnly
                ? TryRead(monitor.Handle, id, true, out var range)
                : TryReadBrightness(monitor, id, out range);
            if (ok)
            {
                readings.Add(new Reading(
                    id,
                    meta.Description,
                    BrightnessMath.ToPercent(range.Current, range.Maximum),
                    meta.IsInternal));
            }

            return false;
        });
        return readings;
    }

    internal static bool TryControl(string? monitorId, int? percent, out Reading reading)
    {
        Reading result = default;
        var success = false;
        var topology = DisplayTopology.Snapshot();

        VisitMonitors(monitorId, topology, (id, monitor, meta) =>
        {
            if (percent == null)
            {
                if (!TryReadBrightness(monitor, id, out var readRange))
                    return false;
                result = new Reading(id, meta.Description, BrightnessMath.ToPercent(readRange.Current, readRange.Maximum), meta.IsInternal);
                success = true;
                return true;
            }

            var highLevel = TryRead(monitor.Handle, id, false, out var highRange);
            var vcp = TryRead(monitor.Handle, id, true, out var vcpRange);
            if (!highLevel && !vcp)
                return false;

            // Prefer VCP when available so a failed VCP verify cannot leave a high-level write unreported.
            var writeRange = vcp ? vcpRange : highRange;
            if (!TryWrite(monitor.Handle, id, vcp, percent.Value, writeRange))
                return false;

            result = new Reading(id, meta.Description, percent.Value, meta.IsInternal);
            success = true;
            return true;
        });

        reading = result;
        return success;
    }

    /// <summary>Re-read after a write. Call outside long sleeps held under higher locks when possible.</summary>
    internal static bool TryVerify(string monitorId, int requestedPercent, out Reading reading)
    {
        reading = default;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (TryControl(monitorId, null, out var observed)
                && Math.Abs(observed.Percent - requestedPercent) <= 2)
            {
                reading = observed;
                return true;
            }
        }

        if (TryControl(monitorId, null, out reading))
            return Math.Abs(reading.Percent - requestedPercent) <= 2;
        return false;
    }

    private readonly record struct VisitMeta(string Description, bool IsInternal);

    private static void VisitMonitors(
        string? monitorId,
        Dictionary<string, DisplayTopology.TargetInfo> topology,
        Func<string, PhysicalMonitor, VisitMeta, bool> visit)
    {
        var displays = new List<(IntPtr Handle, string Device, bool Primary)>();
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (handle, _, _, _) =>
        {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(handle, ref info))
                displays.Add((handle, info.Device, (info.Flags & 1) != 0));
            else
                LogNativeFailure(nameof(GetMonitorInfo), $"HMONITOR {handle}");
            return true;
        }, IntPtr.Zero))
        {
            LogNativeFailure(nameof(EnumDisplayMonitors), "desktop");
            return;
        }

        foreach (var display in displays.OrderByDescending(d => d.Primary).ThenBy(d => d.Device, StringComparer.Ordinal))
        {
            if (!display.Device.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase))
                continue;

            var device = display.Device[4..].ToLowerInvariant();
            topology.TryGetValue(device, out var target);
            var baseId = string.IsNullOrWhiteSpace(target.StableId) ? device : target.StableId;

            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(display.Handle, out var count))
            {
                LogNativeFailure(nameof(GetNumberOfPhysicalMonitorsFromHMONITOR), device);
                continue;
            }

            if (count == 0)
                continue;

            var monitors = new PhysicalMonitor[count];
            if (!GetPhysicalMonitorsFromHMONITOR(display.Handle, count, monitors))
            {
                LogNativeFailure(nameof(GetPhysicalMonitorsFromHMONITOR), device);
                continue;
            }

            try
            {
                for (var i = 0; i < monitors.Length; i++)
                {
                    var id = count == 1 && !string.IsNullOrWhiteSpace(target.StableId)
                        ? target.StableId
                        : $"{baseId}_{i + 1}";
                    // Legacy compatibility: also accept displayN_M when resolving by monitorId.
                    var legacyId = $"{device}_{i + 1}";
                    if (monitorId != null
                        && !string.Equals(id, monitorId, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(legacyId, monitorId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var description = !string.IsNullOrWhiteSpace(target.FriendlyName)
                        ? target.FriendlyName!
                        : (string.IsNullOrWhiteSpace(monitors[i].Description)
                            ? legacyId
                            : monitors[i].Description);
                    var isInternal = target.IsInternal || (target.IsPrimary && string.IsNullOrWhiteSpace(target.StableId));
                    if (visit(id, monitors[i], new VisitMeta(description, isInternal)))
                        return;
                }
            }
            finally
            {
                foreach (var monitor in monitors)
                {
                    if (!DestroyPhysicalMonitor(monitor.Handle))
                        LogNativeFailure(nameof(DestroyPhysicalMonitor), device);
                }
            }
        }
    }

    private static bool TryReadBrightness(PhysicalMonitor monitor, string id, out Range range) =>
        TryRead(monitor.Handle, id, true, out range) || TryRead(monitor.Handle, id, false, out range);

    private static bool TryWrite(IntPtr handle, string id, bool vcp, int percent, Range range)
    {
        var target = BrightnessMath.ToNative(percent, range.Minimum, range.Maximum);
        if (range.Current == target)
            return true;

        var written = vcp ? SetVCPFeature(handle, LuminanceVcpCode, target) : SetMonitorBrightness(handle, target);
        if (!written)
        {
            LogNativeFailure(vcp ? "SetVCPFeature(0x10)" : nameof(SetMonitorBrightness), id);
            return false;
        }

        return true;
    }

    private static bool TryRead(IntPtr monitor, string id, bool vcp, out Range range)
    {
        uint minimum = 0;
        var ok = vcp
            ? GetVCPFeatureAndVCPFeatureReply(monitor, LuminanceVcpCode, IntPtr.Zero, out var current, out var maximum)
            : GetMonitorBrightness(monitor, out minimum, out current, out maximum);
        var api = vcp ? "GetVCPFeatureAndVCPFeatureReply(0x10)" : nameof(GetMonitorBrightness);
        range = new Range(minimum, current, maximum);
        if (!ok)
        {
            LogNativeFailure(api, id);
            return false;
        }

        if (BrightnessMath.IsValidRange(minimum, current, maximum))
            return true;

        Trace.TraceWarning($"Brightness {id}: {api} returned an invalid range {range}.");
        return false;
    }

    private static void LogNativeFailure(string api, string monitor)
    {
        var error = Marshal.GetLastWin32Error();
        Trace.TraceWarning($"Brightness {monitor}: {api} failed with Win32 error 0x{error:X8} ({error}).");
    }
}
