using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace HAWinKiosk.Mqtt.Commands;

public static class ScreenBrightnessCommand
{
    public const string BuiltinMonitorId = "builtin";

    private static readonly object BrightnessLock = new();
    private readonly record struct WmiBrightness(string InstanceName, int Current, byte[] Levels);

    public readonly record struct MonitorInfo(string Id, string Name, int Percent);

    /// <summary>
    /// Controllable monitors for Settings and HA.
    /// When WMI works, that panel is "Built-in display" and only DDC/CI (VCP) externals are listed
    /// so the same laptop LCD is not duplicated via DXVA2.
    /// </summary>
    public static List<MonitorInfo> ListMonitors()
    {
        lock (BrightnessLock)
        {
            var list = new List<MonitorInfo>();
            var hasWmi = TryReadWmiBrightness(null, out var wmi);
            if (hasWmi)
                list.Add(new MonitorInfo(BuiltinMonitorId, "Built-in display", wmi.Current));

            // With WMI, skip high-level-only DXVA2 hits (usually the same built-in panel).
            foreach (var reading in MonitorBrightnessNative.ReadMonitors(vcpOnly: hasWmi))
                list.Add(new MonitorInfo(reading.Id, DisplayName(reading.Id, reading.Description), reading.Percent));

            return list;
        }
    }

    public static int Execute(string monitorId, int percent)
    {
        if (string.IsNullOrWhiteSpace(monitorId))
            throw new ArgumentException("Monitor id is required.", nameof(monitorId));

        percent = Math.Clamp(percent, 0, 100);
        lock (BrightnessLock)
        {
            if (string.Equals(monitorId, BuiltinMonitorId, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadWmiBrightness(null, out var wmi))
                    throw new InvalidOperationException("Built-in display brightness is not available.");
                if (!TrySetWmiBrightness(wmi, percent, out var actual))
                    throw new InvalidOperationException("Could not verify the brightness change for the built-in display.");
                return actual;
            }

            if (MonitorBrightnessNative.TryControl(monitorId, percent, out var reading))
                return reading.Percent;

            throw new InvalidOperationException($"Could not verify the brightness change for {monitorId}.");
        }
    }

    internal static string DisplayName(string id, string? description)
    {
        if (string.Equals(id, BuiltinMonitorId, StringComparison.OrdinalIgnoreCase))
            return "Built-in display";

        var match = Regex.Match(id, @"^display(\d+)_(\d+)$", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            var display = match.Groups[1].Value;
            var index = match.Groups[2].Value;
            return index == "1" ? $"Display {display}" : $"Display {display} ({index})";
        }

        if (!string.IsNullOrWhiteSpace(description))
            return description.Trim();

        return id;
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

                    using var parameters = mo.GetMethodParameters("WmiSetBrightness");
                    parameters["Timeout"] = 1u;
                    parameters["Brightness"] = target.Value;
                    using var result = mo.InvokeMethod("WmiSetBrightness", parameters, null);
                    var status = result?["ReturnValue"];
                    if (!Equals(status, 0u))
                        Trace.TraceWarning($"Brightness WMI write for {panel.InstanceName} returned {status ?? "no status"}. Checking the panel.");

                    // Some panels settle at a nearby level. Require two consecutive
                    // matching reads at the end of the polling window in that case.
                    var stableReads = 0;
                    for (var attempt = 0; attempt < 8; attempt++)
                    {
                        Thread.Sleep(250);
                        if (!TryReadWmiBrightness(panel.InstanceName, out var observed))
                        {
                            stableReads = 0;
                            continue;
                        }

                        stableReads = observed.Current == actual ? stableReads + 1 : 1;
                        actual = observed.Current;
                        if (actual == target.Value)
                            return true;
                    }

                    return stableReads >= 2 &&
                        Math.Sign(actual - panel.Current) == Math.Sign(target.Value - panel.Current) &&
                        (percent == 0 || actual > 0);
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
