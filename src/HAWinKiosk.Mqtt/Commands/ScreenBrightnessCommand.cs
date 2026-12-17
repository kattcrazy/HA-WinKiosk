using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace HAWinKiosk.Mqtt.Commands;

public static class ScreenBrightnessCommand
{
    private static readonly object BrightnessLock = new();
    private static string? _defaultNativeMonitor;
    private readonly record struct WmiBrightness(string InstanceName, int Current, byte[] Levels);

    public static int Execute(int percent) => Execute(percent, null);

    internal static int Execute(int percent, string? monitorId)
    {
        percent = Math.Clamp(percent, 0, 100);
        lock (BrightnessLock)
        {
            if (monitorId == null && _defaultNativeMonitor == null && TryReadWmiBrightness(null, out var wmi))
            {
                if (TrySetWmiBrightness(wmi, percent, out var actual))
                    return actual;

                Trace.TraceWarning($"Brightness WMI write for {wmi.InstanceName} could not be verified. Trying DXVA2.");
            }

            if (MonitorBrightnessNative.TryControl(monitorId ?? _defaultNativeMonitor, percent, out var reading))
            {
                if (monitorId == null)
                    _defaultNativeMonitor = reading.Id;
                return reading.Percent;
            }

            throw new InvalidOperationException(
                $"Brightness could not be changed and verified for {monitorId ?? _defaultNativeMonitor ?? "the default display"}.");
        }
    }

    public static bool TryGetCurrentBrightness(out int percent)
    {
        lock (BrightnessLock)
        {
            if (_defaultNativeMonitor == null && TryReadWmiBrightness(null, out var wmi))
            {
                percent = wmi.Current;
                return true;
            }

            var success = MonitorBrightnessNative.TryControl(_defaultNativeMonitor, null, out var reading);
            percent = reading.Percent;
            return success;
        }
    }

    internal static List<MonitorBrightnessNative.Reading> ReadPhysicalMonitors()
    {
        lock (BrightnessLock)
            return MonitorBrightnessNative.ReadMonitors();
    }

    private static bool TryReadWmiBrightness(string? instance, out WmiBrightness brightness)
    {
        brightness = default;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\WMI", "SELECT * FROM WmiMonitorBrightness WHERE Active = TRUE");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    if (mo["InstanceName"] is not string name ||
                        (instance != null && !string.Equals(name, instance, StringComparison.OrdinalIgnoreCase)) ||
                        mo["CurrentBrightness"] is not byte current || current > 100 ||
                        mo["Level"] is not byte[] levels || levels.Length == 0)
                        continue;

                    brightness = new WmiBrightness(name, current, levels);
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            Trace.TraceWarning($"Brightness WMI operation failed: {ex.Message} (0x{ex.HResult:X8}).");
        }
        return false;
    }

    private static bool TrySetWmiBrightness(WmiBrightness panel, int percent, out int actual)
    {
        actual = panel.Current;
        var target = BrightnessMath.NearestWmiLevel(percent, panel.Levels);
        if (target == null)
            return false;
        if (panel.Current == target.Value)
            return true;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods WHERE Active = TRUE");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    if (!string.Equals(mo["InstanceName"] as string, panel.InstanceName,
                        StringComparison.OrdinalIgnoreCase))
                        continue;

                    var result = mo.InvokeMethod("WmiSetBrightness", new object[] { 1u, target.Value });
                    if (result is not uint status || status != 0)
                        return false;

                    for (var attempt = 0; attempt < 5; attempt++)
                    {
                        Thread.Sleep(250);
                        if (TryReadWmiBrightness(panel.InstanceName, out var observed))
                        {
                            actual = observed.Current;
                            if (actual == target.Value)
                                return true;
                        }
                    }
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            Trace.TraceWarning($"Brightness WMI operation failed: {ex.Message} (0x{ex.HResult:X8}).");
        }
        return false;
    }
}
