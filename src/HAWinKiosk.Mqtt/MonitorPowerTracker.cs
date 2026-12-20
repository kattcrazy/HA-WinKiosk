namespace HAWinKiosk.Mqtt;

/// <summary>
/// Display on/off for the MQTT monitor_on sensor. Updated from Windows session display power
/// notifications and from monitor sleep/wake MQTT commands.
/// </summary>
public static class MonitorPowerTracker
{
    private static bool _on = true;

    /// <summary>Raised when the display goes from off to on.</summary>
    public static event Action? TurnedOn;

    public static void SetOn(bool on)
    {
        var wasOn = _on;
        _on = on;
        if (on && !wasOn)
            TurnedOn?.Invoke();
    }

    public static string GetState() => _on ? "on" : "off";
}
