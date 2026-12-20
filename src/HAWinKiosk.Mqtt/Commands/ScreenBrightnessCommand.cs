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
    /// When WMI works, that panel is "Built-in display"; internal VCP duplicates are skipped.
    /// </summary>
    public static List<MonitorInfo> ListMonitors()
    {
        lock (BrightnessLock)
            return ListMonitorsUnlocked();
    }

    private static List<MonitorInfo> ListMonitorsUnlocked()
    {
        var list = new List<MonitorInfo>();
        var hasWmi = TryReadWmiBrightness(null, out var wmi);
        if (hasWmi)
            list.Add(new MonitorInfo(BuiltinMonitorId, "Built-in display", wmi.Current));

        foreach (var reading in MonitorBrightnessNative.ReadMonitors(vcpOnly: hasWmi))
        {
            // Avoid WMI + VCP for the same laptop LCD.
            if (hasWmi && reading.IsInternal)
                continue;

            list.Add(new MonitorInfo(reading.Id, DisplayName(reading.Id, reading.Description), reading.Percent));
        }

        return list;
    }

    public static int Execute(string monitorId, int percent)
    {
        if (string.IsNullOrWhiteSpace(monitorId))
            throw new ArgumentException("Monitor id is required.", nameof(monitorId));

        percent = Math.Clamp(percent, 0, 100);

        if (string.Equals(monitorId, BuiltinMonitorId, StringComparison.OrdinalIgnoreCase))
            return ExecuteBuiltin(percent);

        string? writtenId;
        lock (BrightnessLock)
        {
            if (!MonitorBrightnessNative.TryControl(monitorId, percent, out var written))
                throw new InvalidOperationException($"Could not change brightness for {monitorId}.");
            writtenId = written.Id;
        }

        // Settle without holding the lock so ListMonitors / other commands can proceed.
        Thread.Sleep(200);
        lock (BrightnessLock)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (MonitorBrightnessNative.TryVerify(writtenId, percent, out var verified))
                    return verified.Percent;
                Monitor.Wait(BrightnessLock, 200);
            }

            if (MonitorBrightnessNative.TryControl(writtenId, null, out var last))
                return last.Percent;

            throw new InvalidOperationException($"Could not verify the brightness change for {monitorId}.");
        }
    }

    private static int ExecuteBuiltin(int percent)
    {
        WmiBrightness panel;
        lock (BrightnessLock)
        {
            if (!TryReadWmiBrightness(null, out panel))
                throw new InvalidOperationException("Built-in display brightness is not available.");
            var nearest = BrightnessMath.NearestWmiLevel(percent, panel.Levels);
            if (nearest != null && panel.Current == nearest.Value)
                return panel.Current;
            if (!TryWriteWmiBrightness(panel, percent))
                throw new InvalidOperationException("Could not change brightness for the built-in display.");
        }

        Thread.Sleep(250);
        lock (BrightnessLock)
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                if (!TryReadWmiBrightness(panel.InstanceName, out var observed))
                {
                    Monitor.Wait(BrightnessLock, 250);
                    continue;
                }

                var target = BrightnessMath.NearestWmiLevel(percent, panel.Levels);
                if (target != null && observed.Current == target.Value)
                    return observed.Current;
                if (target != null
                    && Math.Sign(observed.Current - panel.Current) == Math.Sign(target.Value - panel.Current)
                    && (percent == 0 || observed.Current > 0)
                    && attempt >= 2)
                    return observed.Current;

                Monitor.Wait(BrightnessLock, 250);
            }

            if (TryReadWmiBrightness(panel.InstanceName, out var last))
                return last.Current;

            throw new InvalidOperationException("Could not verify the brightness change for the built-in display.");
        }
    }

    internal static string DisplayName(string id, string? description)
    {
        if (string.Equals(id, BuiltinMonitorId, StringComparison.OrdinalIgnoreCase))
            return "Built-in display";

        if (!string.IsNullOrWhiteSpace(description)
            && !description.StartsWith("display", StringComparison.OrdinalIgnoreCase)
            && !description.StartsWith("edid_", StringComparison.OrdinalIgnoreCase))
            return description.Trim();

        var match = Regex.Match(id, @"^display(\d+)_(\d+)$", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            var display = match.Groups[1].Value;
            var index = match.Groups[2].Value;
            return index == "1" ? $"Display {display}" : $"Display {display} ({index})";
        }

        var edid = Regex.Match(id, @"^edid_[a-f0-9]+(?:_(\d+))?$", RegexOptions.IgnoreCase);
        if (edid.Success)
        {
            var index = edid.Groups[1].Success ? edid.Groups[1].Value : "1";
            return index == "1" ? "Monitor" : $"Monitor ({index})";
        }

        return "Monitor";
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

    private static bool TryWriteWmiBrightness(WmiBrightness panel, int percent)
    {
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
                    var ok = status is 0 or 0u;
                    if (!ok)
                    {
                        Trace.TraceWarning($"Brightness WMI write for {panel.InstanceName} returned {status ?? "no status"}.");
                        return false;
                    }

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
}
