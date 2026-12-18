using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HAWinKiosk.Mqtt;

internal static class MonitorBrightnessNative
{
    private const byte LuminanceVcpCode = 0x10;

    internal readonly record struct Reading(string Id, string Description, int Percent);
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
    /// Used to avoid listing the same built-in panel twice when WMI already covers it.
    /// </param>
    internal static List<Reading> ReadMonitors(bool vcpOnly = false)
    {
        var readings = new List<Reading>();
        VisitMonitors(null, (id, monitor) =>
        {
            var ok = vcpOnly
                ? TryRead(monitor.Handle, id, true, out var range)
                : TryReadBrightness(monitor, id, out range);
            if (ok)
                readings.Add(new Reading(id, monitor.Description, BrightnessMath.ToPercent(range.Current, range.Maximum)));
            return false;
        });
        return readings;
    }

    internal static bool TryControl(string? monitorId, int? percent, out Reading reading)
    {
        Reading result = default;
        var success = false;
        VisitMonitors(monitorId, (id, monitor) =>
        {
            if (percent == null)
            {
                if (!TryReadBrightness(monitor, id, out var range))
                    return false;
                result = new Reading(id, monitor.Description, BrightnessMath.ToPercent(range.Current, range.Maximum));
                success = true;
                return true;
            }

            var highLevel = TryRead(monitor.Handle, id, false, out var highRange);
            var observed = 0;
            var highVerified = highLevel && TryApply(monitor.Handle, id, false, percent.Value, highRange, out observed);

            // Probe luminance directly. Capability strings and flags can omit
            // features that respond to the actual DDC/CI request.
            var vcp = TryRead(monitor.Handle, id, true, out var vcpRange);
            if (!highLevel && !vcp)
                return false;

            // Even a successful high-level no-op can disagree with direct luminance.
            // TryApply uses the VCP readback first and writes only when it differs.
            success = vcp
                ? TryApply(monitor.Handle, id, true, percent.Value, vcpRange, out observed)
                : highVerified;

            if (success)
                result = new Reading(id, monitor.Description, observed);

            // Stop only when the write verified. A readable-but-failed panel must not
            // block other monitors when no specific id was requested.
            return success;
        });
        reading = result;
        return success;
    }

    private static void VisitMonitors(string? monitorId, Func<string, PhysicalMonitor, bool> visit)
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
            // Windows names active desktop displays \\.\DISPLAYn. The physical index also
            // distinguishes multiple monitors that share one HMONITOR, including cloned displays.
            if (!display.Device.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase))
                continue;

            var device = display.Device[4..].ToLowerInvariant();
            if (monitorId != null && !monitorId.StartsWith(device + "_", StringComparison.OrdinalIgnoreCase))
                continue;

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

            // Acquisition success establishes handle validity. DXVA2 can return a
            // usable physical handle with numeric value zero.
            try
            {
                for (var i = 0; i < monitors.Length; i++)
                {
                    var id = $"{device}_{i + 1}";
                    if ((monitorId == null || string.Equals(id, monitorId, StringComparison.OrdinalIgnoreCase)) &&
                        visit(id, monitors[i]))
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

    private static bool TryApply(IntPtr handle, string id, bool vcp, int percent, Range range, out int actual)
    {
        actual = BrightnessMath.ToPercent(range.Current, range.Maximum);
        var target = BrightnessMath.ToNative(percent, range.Minimum, range.Maximum);
        if (range.Current == target)
            return true;

        var written = vcp ? SetVCPFeature(handle, LuminanceVcpCode, target) : SetMonitorBrightness(handle, target);
        if (!written)
        {
            LogNativeFailure(vcp ? "SetVCPFeature(0x10)" : nameof(SetMonitorBrightness), id);
            return false;
        }

        Range? lastRead = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Thread.Sleep(200);
            if (!TryRead(handle, id, vcp, out var observed))
                continue;

            lastRead = observed;
            if (observed.Current == target && observed.Maximum == range.Maximum)
            {
                actual = BrightnessMath.ToPercent(observed.Current, observed.Maximum);
                return true;
            }
        }

        Trace.TraceWarning($"Brightness {id}: {(vcp ? "VCP 0x10" : "DXVA2")} write of {target}/{range.Maximum} was not verified. Last read: {lastRead}.");
        return false;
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
