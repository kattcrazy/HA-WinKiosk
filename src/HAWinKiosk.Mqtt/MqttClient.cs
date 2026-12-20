using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using HAWinKiosk.Mqtt.Commands;
using HAWinKiosk.Mqtt.Models;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace HAWinKiosk.Mqtt;

/// <summary>
/// MQTT connect, discovery, command subscription, and sensor publish loop. For HASS.Agent-style discovery
/// and command routing, compare with <c>HASS-AGENT-2-REFERENCE/…/Mqtt/IMqttManager.cs</c> and related Home Assistant models
/// (not a port; our topic layout follows the HA WinKiosk plan).
/// </summary>
public class MqttClientService : IDisposable
{
    /// <summary>All command slugs that may have a retained <c>homeassistant/button/.../config</c> topic.</summary>
    private static readonly string[] AllKnownCommandSlugs =
    [
        "shutdown", "restart", "sleep", "monitorsleep", "monitorwake",
        "refresh", "clearcache", "opensettings", "closesettings", "windowsupdate",
        "powershellcommand", "monitorbrightness", "nav", "updatesensors"
    ];

    private const string NavigateCommandSlug = "nav";
    private const string LegacyNavigateCommandSlug = "navigate";

    /// <summary>Retired switch - retained discovery is always cleared on connect.</summary>
    private static readonly string[] LegacySwitchSlugs = ["monitor"];

    /// <summary>All sensor slugs that may have a retained <c>homeassistant/sensor/.../config</c> topic.</summary>
    private static readonly string[] AllKnownSensorSlugs = ["battery", "cpu", "memory", "gpu", "current_url", "last_active", "updates_pending"];

    /// <summary>Always published; not user-configurable in settings.</summary>
    private const string AlwaysEnabledSensorSlug = "release_info";

    /// <summary>All binary sensor slugs that may have a retained <c>homeassistant/binary_sensor/.../config</c> topic.</summary>
    private static readonly string[] AllKnownBinarySensorSlugs = ["monitor_on"];

    private const int StandardSensorUpdateIntervalSeconds = 30;

    private static readonly Dictionary<string, string> CommandDisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["shutdown"] = "Shutdown",
        ["restart"] = "Restart",
        ["sleep"] = "System sleep",
        ["monitorsleep"] = "Monitor sleep",
        ["monitorwake"] = "Monitor wake",
        ["refresh"] = "Refresh kiosk",
        ["clearcache"] = "Clear kiosk cache",
        ["opensettings"] = "Open settings",
        ["closesettings"] = "Close settings",
        ["windowsupdate"] = "Run Windows updates",
        ["powershellcommand"] = "PowerShell command"
    };

    private IMqttClient? _client;
    private MqttClientOptions? _options;
    private AppSettings _settings = new();
    private IKioskHostActions? _host;
    private string _deviceName = "living-room-kiosk";
    private string _devId = "living_room_kiosk";
    private string _prefix = "homeassistant";
    private string _availabilityTopic = "";
    private CancellationTokenSource? _sensorCts;
    private Task? _sensorLoopTask;
    private Task? _lastActiveLoopTask;
    private bool _disposed;
    private bool _intentionalShutdown;
    private bool _messageHandlerAttached;
    private readonly SemaphoreSlim _reconnectGate = new(1, 1);
    // Keep periodic reads and command readbacks in publication order.
    private readonly SemaphoreSlim _brightnessPublishGate = new(1, 1);
    private const string PhysicalBrightnessPrefix = "monitor_brightness_";
    private static readonly string BrightnessSlugCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "HA-WinKiosk",
        "mqtt-brightness-slugs.json");
    private string? _lastBrightnessDiscoveryKey;
    private readonly Dictionary<string, int> _brightnessSlugMisses = new(StringComparer.Ordinal);
    private const int BrightnessMissesBeforeRemoval = 3;
    private bool _powerHandlerAttached;

    private static readonly HashSet<string> PersistedSettingsSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        "page_zoom"
    };

    public bool IsConnected => _client?.IsConnected ?? false;

    public event EventHandler? Connected;
    public event EventHandler<string>? Disconnected;
    public event EventHandler<Exception>? Error;

    public async Task ConnectAsync(AppSettings settings, IKioskHostActions? host, CancellationToken ct = default)
    {
        _intentionalShutdown = false;
        _messageHandlerAttached = false;
        _settings = settings;
        _host = host;
        if (!_powerHandlerAttached)
        {
            MonitorPowerTracker.TurnedOn += OnMonitorTurnedOn;
            _powerHandlerAttached = true;
        }

        var mqtt = settings.Mqtt;
        _deviceName = MqttDiscovery.NormalizeDeviceDisplayName(mqtt.DeviceName);
        _devId = MqttDiscovery.SanitizeId(_deviceName);
        _prefix = string.IsNullOrWhiteSpace(mqtt.DiscoveryPrefix) ? "homeassistant" : mqtt.DiscoveryPrefix.Trim();
        _availabilityTopic = MqttDiscovery.GetAvailabilityTopic(_prefix, _deviceName);

        var factory = new MqttClientFactory();
        _client = factory.CreateMqttClient();

        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(mqtt.Host, mqtt.Port)
            .WithClientId($"HA-WinKiosk_{_devId}_{Environment.MachineName}")
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithWillTopic(_availabilityTopic)
            .WithWillPayload(Encoding.UTF8.GetBytes("offline"))
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        var hasCreds = !string.IsNullOrWhiteSpace(mqtt.Username) || !string.IsNullOrEmpty(mqtt.Password);
        if (hasCreds)
            builder.WithCredentials(mqtt.Username?.Trim() ?? "", mqtt.Password ?? "");

        _options = builder.Build();

        _client.ConnectedAsync += OnConnectedAsync;

        _client.DisconnectedAsync += args =>
        {
            Disconnected?.Invoke(this, args.Reason.ToString());
            if (_intentionalShutdown || _disposed)
                return Task.CompletedTask;
            _ = Task.Run(TryReconnectLoopAsync);
            return Task.CompletedTask;
        };

        Exception? connectErr = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                var result = await _client.ConnectAsync(_options, ct);
                if (result.ResultCode != MqttClientConnectResultCode.Success)
                    throw new InvalidOperationException($"MQTT connect failed: {result.ResultCode}");
                connectErr = null;
                break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                connectErr = ex;
                var sec = Math.Min(60, 1 << Math.Min(attempt, 5));
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(sec), ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
        }

        if (connectErr != null)
            throw connectErr;

        // First connect: ConnectedAsync may have run before we get here; ensure subscription exists.
        await EnsureCommandSubscriptionAsync(CancellationToken.None);
        StartSensorLoop();
    }

    private async Task OnConnectedAsync(MqttClientConnectedEventArgs _)
    {
        try
        {
            Connected?.Invoke(this, EventArgs.Empty);
            await PublishDiscoveryAndAvailabilityAsync(online: true, CancellationToken.None);
            await PublishPersistedSettingsStatesAsync(CancellationToken.None);
            await EnsureCommandSubscriptionAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, ex);
        }
    }

    private async Task EnsureCommandSubscriptionAsync(CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;

        var filter = $"{_prefix}/command/{_devId}/+/set";
        await _client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic(filter).Build(), ct);
        if (IsNavigateCommandEnabled())
        {
            await _client.SubscribeAsync(
                new MqttTopicFilterBuilder().WithTopic(MqttDiscovery.NavigateTopic(_prefix, _devId)).Build(),
                ct);
        }
        if (!_messageHandlerAttached)
        {
            _client.ApplicationMessageReceivedAsync += OnMessageReceivedAsync;
            _messageHandlerAttached = true;
        }
    }

    private async Task TryReconnectLoopAsync()
    {
        if (!await _reconnectGate.WaitAsync(0))
            return;
        try
        {
            var delaySec = 1;
            while (!_disposed && !_intentionalShutdown && _client != null)
            {
                if (_client.IsConnected)
                    return;

                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, delaySec)));
                delaySec = Math.Min(60, delaySec * 2);
                if (_disposed || _intentionalShutdown)
                    return;

                try
                {
                    var result = await _client.ConnectAsync(_options!, CancellationToken.None);
                    if (result.ResultCode != MqttClientConnectResultCode.Success)
                        continue;
                    return;
                }
                catch
                {
                    // keep backing off until success or shutdown
                }
            }
        }
        finally
        {
            try
            {
                _reconnectGate.Release();
            }
            catch
            {
                // ignore
            }
        }
    }

    private void StartSensorLoop()
    {
        _sensorCts?.Cancel();
        _sensorCts?.Dispose();
        _sensorCts = new CancellationTokenSource();
        var token = _sensorCts.Token;

        var enabled = EnabledSensorSlugs();
        var hasLastActive = enabled.Contains("last_active");
        var hasOther = enabled.Any(k => k != "last_active");

        _lastActiveLoopTask = null;
        if (hasLastActive)
        {
            _lastActiveLoopTask = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (_client?.IsConnected == true)
                            await PublishSensorStatesAsync(token, lastActiveOnly: true);
                    }
                    catch (Exception ex)
                    {
                        Error?.Invoke(this, ex);
                    }

                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }, token);
        }

        _sensorLoopTask = null;
        if (hasOther)
        {
            _sensorLoopTask = Task.Run(async () =>
            {
                var interval = TimeSpan.FromSeconds(StandardSensorUpdateIntervalSeconds);
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (_client?.IsConnected == true)
                            await PublishSensorStatesAsync(token, lastActiveOnly: false);
                    }
                    catch (Exception ex)
                    {
                        Error?.Invoke(this, ex);
                    }

                    try
                    {
                        await Task.Delay(interval, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }, token);
        }
    }

    private async Task PublishSensorStatesAsync(CancellationToken ct, bool lastActiveOnly)
    {
        if (_client == null || !_client.IsConnected) return;

        var enabled = EnabledSensorSlugs();
        foreach (var key in enabled)
        {
            if (lastActiveOnly)
            {
                if (key != "last_active") continue;
            }
            else
            {
                if (key == "last_active") continue;
            }

            var objectId = $"{_devId}_{key}";
            var topic = key == "monitor_on"
                ? MqttDiscovery.BinarySensorStateTopic(_prefix, objectId)
                : MqttDiscovery.SensorStateTopic(_prefix, objectId);
            var state = key switch
            {
                "battery" => SensorReader.BatteryPercentOrUnavailable(),
                "cpu" => SensorReader.CpuLoadPercent(),
                "memory" => SensorReader.MemoryUsagePercent(),
                "gpu" => SensorReader.GpuLoadPercent(),
                "current_url" => _host?.GetCurrentUrl(),
                "monitor_on" => SensorReader.MonitorOnOrOff(),
                "release_info" => ReleaseInfo.GetSensorValue(),
                "last_active" => SensorReader.LastActiveSeconds(),
                "updates_pending" => SensorReader.UpdatesPendingCount(),
                _ => null
            };
            if (state == null) continue;

            await _client.PublishAsync(
                new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(state).Build(),
                ct);
        }

        // Normal sensor refreshes also detect changes made with physical monitor controls.
        if (!lastActiveOnly)
            await PublishMonitorBrightnessStateAsync(ct);
    }

    private async Task PublishPersistedSettingsDiscoveryAsync(CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;

        var (topic, payload) = MqttDiscovery.MqttNumber(_prefix, _deviceName, _availabilityTopic, _devId, "page_zoom", "Page zoom",
            KioskConfig.ZoomPercentMin, KioskConfig.ZoomPercentMax, 1, "%");
        await _client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).WithRetainFlag().Build(), ct);
        // Brightness configs are re-published by the state pass that follows (only while awake).
        _lastBrightnessDiscoveryKey = null;
    }

    private async Task PublishPersistedSettingsStatesAsync(CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;

        await PublishMonitorBrightnessStateAsync(ct);
        await PublishNumberStateAsync("page_zoom",
            KioskConfig.ClampZoomPercent(_settings.Kiosk.ZoomPercent).ToString(CultureInfo.InvariantCulture), ct);
    }

    private void OnMonitorTurnedOn()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // DDC/CI often needs a moment after wake before reads succeed.
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (_disposed || _client?.IsConnected != true) return;
                await PublishMonitorBrightnessStateAsync(CancellationToken.None);
            }
            catch (ObjectDisposedException)
            {
                // Client shut down while waiting.
            }
            catch (Exception ex)
            {
                Error?.Invoke(this, ex);
            }
        });
    }

    /// <summary>Immediate brightness state/discovery publish (e.g. after Settings Save).</summary>
    public Task RequestBrightnessStatePublishAsync(CancellationToken ct = default) =>
        PublishMonitorBrightnessStateAsync(ct);

    private async Task PublishMonitorBrightnessStateAsync(CancellationToken ct)
    {
        // Home Assistant MQTT number's reset payload is "None". Do not report a value
        // when the monitor is sleeping, disconnected or unreadable.
        // Runs on the normal sensor update interval (not a faster dedicated loop).
        await _brightnessPublishGate.WaitAsync(ct);
        try
        {
            var powerOn = MonitorPowerTracker.GetState() == "on";
            List<ScreenBrightnessCommand.MonitorInfo> monitors = [];
            if (powerOn)
            {
                try
                {
                    monitors = ScreenBrightnessCommand.ListMonitors();
                }
                catch (Exception ex)
                {
                    Error?.Invoke(this, ex);
                }

                // Only update discovery while awake. Sleep keeps configs and publishes None states.
                await PublishMonitorBrightnessDiscoveryAsync(monitors, ct);
            }

            await PublishPhysicalBrightnessStatesAsync(monitors, ct);
        }
        finally
        {
            _brightnessPublishGate.Release();
        }
    }

    private async Task PublishMonitorBrightnessDiscoveryAsync(
        IReadOnlyList<ScreenBrightnessCommand.MonitorInfo> monitors, CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;

        var min = _settings.ScreenBrightness.AllowZeroBrightness ? 0 : 1;
        var activeSlugs = new HashSet<string>(StringComparer.Ordinal);
        var nameBySlug = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var monitor in monitors)
        {
            var slug = PhysicalBrightnessPrefix + monitor.Id;
            activeSlugs.Add(slug);
            nameBySlug[slug] = monitor.Name;
        }

        // A monitor must be missing from several awake reads before its retained config is cleared,
        // so one flaky DDC/WMI read (or a just-woken display) does not delete the HA entity.
        var cached = LoadCachedBrightnessSlugs();
        var removed = new List<string>();
        foreach (var slug in cached)
        {
            if (activeSlugs.Contains(slug))
                continue;
            var misses = _brightnessSlugMisses.GetValueOrDefault(slug) + 1;
            if (misses >= BrightnessMissesBeforeRemoval)
            {
                removed.Add(slug);
                _brightnessSlugMisses.Remove(slug);
            }
            else
            {
                _brightnessSlugMisses[slug] = misses;
            }
        }

        foreach (var slug in activeSlugs)
            _brightnessSlugMisses.Remove(slug);

        var discoveryKey = string.Join(",", activeSlugs.OrderBy(s => s, StringComparer.Ordinal))
            + $"|min={min}|"
            + string.Join(",", nameBySlug.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key + "=" + kv.Value));
        var discoveryChanged = !string.Equals(discoveryKey, _lastBrightnessDiscoveryKey, StringComparison.Ordinal);
        if (!discoveryChanged && removed.Count == 0)
            return;

        if (discoveryChanged)
        {
            foreach (var slug in activeSlugs)
            {
                var (topic, payload) = MqttDiscovery.MqttNumber(
                    _prefix, _deviceName, _availabilityTopic, _devId, slug, nameBySlug[slug], min, 100, 1, "%");
                await _client.PublishAsync(
                    new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).WithRetainFlag().Build(),
                    ct);
            }
        }

        foreach (var slug in removed)
            await PublishEmptyRetainedConfigAsync($"{_prefix}/number/{_devId}_{slug}/config", ct);

        cached.UnionWith(activeSlugs);
        cached.ExceptWith(removed);
        SaveCachedBrightnessSlugs(cached);
        _lastBrightnessDiscoveryKey = discoveryKey;
    }

    private async Task PublishPhysicalBrightnessStatesAsync(
        IReadOnlyList<ScreenBrightnessCommand.MonitorInfo> monitors, CancellationToken ct)
    {
        var readings = MonitorPowerTracker.GetState() == "on"
            ? monitors.ToDictionary(m => PhysicalBrightnessPrefix + m.Id, StringComparer.Ordinal)
            : new Dictionary<string, ScreenBrightnessCommand.MonitorInfo>(StringComparer.Ordinal);

        var slugs = LoadCachedBrightnessSlugs();
        slugs.UnionWith(readings.Keys);
        foreach (var slug in slugs)
        {
            var value = readings.TryGetValue(slug, out var reading)
                ? FormatBrightness(reading.Percent)
                : "None";
            await PublishNumberStateAsync(slug, value, ct);
        }
    }

    private string FormatBrightness(int percent) =>
        percent >= (_settings.ScreenBrightness.AllowZeroBrightness ? 0 : 1)
            ? percent.ToString(CultureInfo.InvariantCulture)
            : "None";

    private async Task HandlePhysicalBrightnessAsync(string slug, int percent, CancellationToken ct)
    {
        await _brightnessPublishGate.WaitAsync(ct);
        try
        {
            var monitorId = slug[PhysicalBrightnessPrefix.Length..];
            int? actual = null;
            try
            {
                actual = ScreenBrightnessCommand.Execute(monitorId, ClampBrightnessPercent(percent));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                Error?.Invoke(this, ex);
                var reading = ScreenBrightnessCommand.ListMonitors()
                    .Find(m => string.Equals(m.Id, monitorId, StringComparison.OrdinalIgnoreCase));
                if (reading.Id != null)
                    actual = reading.Percent;
            }

            await PublishNumberStateAsync(slug, actual is { } a ? FormatBrightness(a) : "None", ct);
            try
            {
                if (actual is { } shown)
                    _host?.NotifyBrightnessChangedFromMqtt(monitorId, shown);
            }
            catch (Exception ex)
            {
                Error?.Invoke(this, ex);
            }
        }
        finally
        {
            _brightnessPublishGate.Release();
        }
    }

    private static HashSet<string> LoadCachedBrightnessSlugs()
    {
        try
        {
            if (!File.Exists(BrightnessSlugCachePath))
                return new HashSet<string>(StringComparer.Ordinal);
            var json = File.ReadAllText(BrightnessSlugCachePath);
            var arr = JsonSerializer.Deserialize<string[]>(json) ?? [];
            return arr.Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.Ordinal);
        }
        catch
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private static void SaveCachedBrightnessSlugs(IEnumerable<string> slugs)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BrightnessSlugCachePath)!);
            var arr = slugs.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            File.WriteAllText(BrightnessSlugCachePath, JsonSerializer.Serialize(arr));
        }
        catch
        {
            // Best-effort cache for clearing stale HA discovery.
        }
    }

    private int ClampBrightnessPercent(int pct)
    {
        pct = Math.Clamp(pct, 0, 100);
        if (!_settings.ScreenBrightness.AllowZeroBrightness && pct < 1)
            return 1;
        return pct;
    }

    private async Task PublishNumberStateAsync(string slug, string value, CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;
        var topic = MqttDiscovery.NumberStateTopic(_prefix, _devId, slug);
        await _client.PublishAsync(
            new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(value).Build(),
            ct);
    }

    private async Task PersistSettingsFromMqttAsync(CancellationToken ct)
    {
        SettingsManager.Save(_settings);
        _settings = SettingsManager.Load();
        await PublishPersistedSettingsStatesAsync(ct);
        try
        {
            _host?.NotifySettingsChangedFromMqtt();
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, ex);
        }
    }

    private async Task HandlePersistedSettingsEntityAsync(string slug, string payload, CancellationToken ct)
    {
        var p = payload.Trim();
        switch (slug.ToLowerInvariant())
        {
            case "page_zoom":
                if (double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var zoomRaw))
                {
                    _settings.Kiosk.ZoomPercent = KioskConfig.ClampZoomPercent((int)Math.Round(zoomRaw));
                    await PersistSettingsFromMqttAsync(ct);
                }

                return;
        }
    }

    private async Task PublishDiscoveryAndAvailabilityAsync(bool online, CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;

        var availPayload = online ? "online" : "offline";

        await ClearStaleMqttDiscoveryAsync(ct);

        foreach (var slug in _settings.Commands.Enabled.Select(s => s.ToLowerInvariant()))
        {
            // Brightness is a number entity; navigate is mqtt.publish-only (no button entity).
            // PowerShell master toggle publishes one button per row instead of a single entity.
            if (slug is "monitorbrightness" or "nav" or "navigate" or "powershellcommand")
                continue;
            if (!CommandDisplayNames.TryGetValue(slug, out var title))
                title = slug;
            var (t, p) = MqttDiscovery.GenericButton(_prefix, _deviceName, _availabilityTopic, _devId, slug, title);
            await _client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(t).WithPayload(p).WithRetainFlag().Build(), ct);
        }

        await PublishPowerShellCommandDiscoveryAsync(ct);

        foreach (var slug in EnabledSensorSlugs())
        {
            if (slug == "monitor_on")
            {
                var (binaryTopic, binaryPayload) = MqttDiscovery.BinarySensor(
                    _prefix, _deviceName, _availabilityTopic, _devId, slug, "Monitor state");
                await _client.PublishAsync(
                    new MqttApplicationMessageBuilder().WithTopic(binaryTopic).WithPayload(binaryPayload).WithRetainFlag().Build(),
                    ct);
                continue;
            }

            var (t, p) = slug switch
            {
                "battery" => MqttDiscovery.NumericSensor(_prefix, _deviceName, _availabilityTopic, _devId, slug, "Battery level", "%", "battery"),
                "cpu" => MqttDiscovery.NumericSensor(_prefix, _deviceName, _availabilityTopic, _devId, slug, "CPU usage", "%", null),
                "memory" => MqttDiscovery.NumericSensor(_prefix, _deviceName, _availabilityTopic, _devId, slug, "Memory usage", "%", null),
                "gpu" => MqttDiscovery.NumericSensor(_prefix, _deviceName, _availabilityTopic, _devId, slug, "GPU usage", "%", null),
                "current_url" => MqttDiscovery.StringSensor(_prefix, _deviceName, _availabilityTopic, _devId, slug, "Current URL"),
                "release_info" => MqttDiscovery.StringSensor(_prefix, _deviceName, _availabilityTopic, _devId, slug, "Release info"),
                "last_active" => MqttDiscovery.NumericSensor(_prefix, _deviceName, _availabilityTopic, _devId, slug, "Last Active", "s", null),
                "updates_pending" => MqttDiscovery.NumericSensor(_prefix, _deviceName, _availabilityTopic, _devId, slug, "Windows updates pending", null, null),
                _ => (null, null)!
            };
            if (t == null) continue;
            await _client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(t).WithPayload(p).WithRetainFlag().Build(), ct);
        }

        var (updateTopic, updatePayload) = MqttDiscovery.GenericButton(
            _prefix, _deviceName, _availabilityTopic, _devId, "updatesensors", "Update sensors");
        await _client.PublishAsync(
            new MqttApplicationMessageBuilder().WithTopic(updateTopic).WithPayload(updatePayload).WithRetainFlag().Build(),
            ct);

        await PublishPersistedSettingsDiscoveryAsync(ct);

        // HA MQTT camera entity removed; always clear retained discovery from older builds.
        await PublishEmptyRetainedConfigAsync($"{_prefix}/camera/{_devId}_camera/config", ct);

        await _client.PublishAsync(
            new MqttApplicationMessageBuilder().WithTopic(_availabilityTopic).WithPayload(availPayload).WithRetainFlag().Build(),
            ct);
    }

    /// <summary>
    /// Remove retained discovery for disabled entities and for features that were removed from the app.
    /// Prevents Home Assistant from keeping orphan configs that can split entities across duplicate devices.
    /// </summary>
    private async Task ClearStaleMqttDiscoveryAsync(CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;

        var enabledCmds = _settings.Commands.Enabled.Select(s => s.ToLowerInvariant()).ToHashSet();
        var enabledSensors = EnabledSensorSlugs();

        foreach (var slug in AllKnownCommandSlugs)
        {
            if (slug == "updatesensors")
                continue;

            // Legacy single PowerShell button is always cleared; rows use ps_* slugs.
            if (slug == "powershellcommand")
            {
                await PublishEmptyRetainedConfigAsync($"{_prefix}/button/{_devId}_{slug}/config", ct);
                continue;
            }

            if (enabledCmds.Contains(slug))
                continue;

            var topic = $"{_prefix}/button/{_devId}_{slug}/config";
            await PublishEmptyRetainedConfigAsync(topic, ct);
        }

        await ClearStalePowerShellButtonDiscoveryAsync(enabledCmds.Contains("powershellcommand"), ct);

        foreach (var slug in AllKnownSensorSlugs)
        {
            if (enabledSensors.Contains(slug)) continue;
            var topic = $"{_prefix}/sensor/{_devId}_{slug}/config";
            await PublishEmptyRetainedConfigAsync(topic, ct);
        }

        foreach (var slug in AllKnownBinarySensorSlugs)
        {
            if (enabledSensors.Contains(slug)) continue;
            var topic = $"{_prefix}/binary_sensor/{_devId}_{slug}/config";
            await PublishEmptyRetainedConfigAsync(topic, ct);
        }

        foreach (var slug in LegacySwitchSlugs)
        {
            var topic = $"{_prefix}/switch/{_devId}_{slug}/config";
            await PublishEmptyRetainedConfigAsync(topic, ct);
        }

        // Legacy entities no longer published by this app (clear retained configs if present).
        await PublishEmptyRetainedConfigAsync($"{_prefix}/select/{_devId}_orientation_default/config", ct);
        await PublishEmptyRetainedConfigAsync($"{_prefix}/sensor/{_devId}_sessionstate/config", ct);
        await PublishEmptyRetainedConfigAsync($"{_prefix}/number/{_devId}_brightness_default/config", ct);
        await PublishEmptyRetainedConfigAsync($"{_prefix}/number/{_devId}_monitor_brightness/config", ct);
        await PublishEmptyRetainedConfigAsync($"{_prefix}/camera/{_devId}_camera/config", ct);
    }

    private async Task PublishPowerShellCommandDiscoveryAsync(CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;

        var enabled = _settings.Commands.Enabled.Select(s => s.ToLowerInvariant()).ToHashSet();
        if (!enabled.Contains("powershellcommand"))
            return;

        foreach (var entry in PowerShellCommandSlugs.Build(_settings.Commands.PowerShellCommands))
        {
            var (t, p) = MqttDiscovery.GenericButton(
                _prefix, _deviceName, _availabilityTopic, _devId, entry.Slug, entry.DisplayName);
            await _client.PublishAsync(
                new MqttApplicationMessageBuilder().WithTopic(t).WithPayload(p).WithRetainFlag().Build(),
                ct);
        }

        var active = PowerShellCommandSlugs.Build(_settings.Commands.PowerShellCommands)
            .Select(e => e.Slug)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        PowerShellCommandSlugs.SaveCachedSlugs(active);
    }

    private async Task ClearStalePowerShellButtonDiscoveryAsync(bool featureEnabled, CancellationToken ct)
    {
        var active = featureEnabled
            ? PowerShellCommandSlugs.Build(_settings.Commands.PowerShellCommands)
                .Select(e => e.Slug)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var previous = PowerShellCommandSlugs.LoadCachedSlugs();
        foreach (var slug in previous)
        {
            if (active.Contains(slug))
                continue;
            await PublishEmptyRetainedConfigAsync($"{_prefix}/button/{_devId}_{slug}/config", ct);
        }

        PowerShellCommandSlugs.SaveCachedSlugs(active);
    }

    private static string NormalizeNavigatePayload(string payload)
    {
        var trimmed = payload.Trim();
        if (trimmed.Length >= 2
            && ((trimmed.StartsWith('"') && trimmed.EndsWith('"'))
                || (trimmed.StartsWith('\'') && trimmed.EndsWith('\''))))
        {
            trimmed = trimmed[1..^1].Trim();
        }

        return trimmed;
    }

    private HashSet<string> EnabledSensorSlugs()
    {
        var enabled = _settings.Sensors.Enabled
            .Select(s => s.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        enabled.Add(AlwaysEnabledSensorSlug);
        return enabled;
    }

    private static bool IsCommandSlugEnabled(string slug, HashSet<string> enabled)
    {
        if (enabled.Contains(slug))
            return true;

        if (slug.StartsWith("ps_", StringComparison.OrdinalIgnoreCase)
            && enabled.Contains("powershellcommand"))
            return true;

        return slug is NavigateCommandSlug or LegacyNavigateCommandSlug
            && (enabled.Contains(NavigateCommandSlug) || enabled.Contains(LegacyNavigateCommandSlug));
    }

    private bool IsNavigateCommandEnabled()
    {
        var enabled = _settings.Commands.Enabled.Select(s => s.ToLowerInvariant()).ToHashSet();
        return enabled.Contains(NavigateCommandSlug) || enabled.Contains(LegacyNavigateCommandSlug);
    }

    private async Task TryHandleNavigateAsync(string payload, CancellationToken ct)
    {
        if (_host == null || !IsNavigateCommandEnabled())
            return;

        var path = NormalizeNavigatePayload(payload);
        if (string.IsNullOrWhiteSpace(path))
            return;

        await _host.NavigateHaPathAsync(path, ct);
    }

    private async Task PublishEmptyRetainedConfigAsync(string topic, CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected) return;
        await _client.PublishAsync(
            new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(Array.Empty<byte>())
                .WithRetainFlag()
                .Build(),
            ct);
    }

    private async Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        try
        {
            var topic = e.ApplicationMessage.Topic ?? "";
            var payload = e.ApplicationMessage.ConvertPayloadToString() ?? "";

            _settings = SettingsManager.Load();

            if (string.Equals(topic.TrimEnd('/'), MqttDiscovery.NavigateTopic(_prefix, _devId), StringComparison.OrdinalIgnoreCase))
            {
                await TryHandleNavigateAsync(payload, CancellationToken.None);
                return;
            }

            var parts = topic.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[^1] != "set")
                return;

            var slug = parts[^2].ToLowerInvariant();
            if (slug.StartsWith(PhysicalBrightnessPrefix, StringComparison.Ordinal))
            {
                if (!e.ApplicationMessage.Retain
                    && double.TryParse(payload, NumberStyles.Float, CultureInfo.InvariantCulture, out var rawPercent))
                    await HandlePhysicalBrightnessAsync(slug, (int)Math.Round(rawPercent), CancellationToken.None);
                return;
            }


            if (PersistedSettingsSlugs.Contains(slug))
            {
                await HandlePersistedSettingsEntityAsync(slug, payload, CancellationToken.None);
                return;
            }

            if (slug == "updatesensors")
            {
                await PublishSensorStatesAsync(CancellationToken.None, lastActiveOnly: false);
                return;
            }

            var enabled = _settings.Commands.Enabled.Select(s => s.ToLowerInvariant()).ToHashSet();
            if (!IsCommandSlugEnabled(slug, enabled))
                return;

            if (slug.StartsWith("ps_", StringComparison.OrdinalIgnoreCase))
            {
                var entry = PowerShellCommandSlugs.Build(_settings.Commands.PowerShellCommands)
                    .FirstOrDefault(e => e.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(entry.Slug))
                    PowerShellCommand.Execute(entry.Command);
                return;
            }

            switch (slug)
            {
                case "shutdown":
                    ShutdownCommand.Execute();
                    break;
                case "restart":
                    RestartCommand.Execute();
                    break;
                case "sleep":
                    SystemSleepCommand.Execute();
                    break;
                case "monitorsleep":
                    MonitorSleepCommand.Execute();
                    break;
                case "monitorwake":
                    MonitorWakeCommand.Execute();
                    break;
                case "refresh":
                    _host?.ReloadWebView();
                    break;
                case "clearcache":
                    if (_host != null)
                    {
                        await _host.ClearBrowsingCacheAsync();
                        _host.ReloadWebView();
                    }
                    break;
                case "opensettings":
                    _host?.OpenSettings();
                    break;
                case "closesettings":
                    _host?.CloseSettings();
                    break;
                case "windowsupdate":
                    WindowsUpdateCommand.Execute(_settings.Kiosk.WindowsUpdateRespectActiveHours);
                    break;
                case "powershellcommand":
                    // Legacy single-button topic; prefer first configured row if any remain.
                    {
                        var first = PowerShellCommandSlugs.Build(_settings.Commands.PowerShellCommands).FirstOrDefault();
                        if (!string.IsNullOrEmpty(first.Slug))
                            PowerShellCommand.Execute(first.Command);
                    }
                    break;
                case "nav":
                case "navigate":
                    await TryHandleNavigateAsync(payload, CancellationToken.None);
                    break;
            }
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, ex);
        }
    }

    /// <summary>Clears retained MQTT camera discovery from older builds that published an HA camera entity.</summary>
    public async Task ClearCameraDiscoveryAsync(CancellationToken ct = default)
    {
        if (_client == null || !_client.IsConnected) return;
        await PublishEmptyRetainedConfigAsync($"{_prefix}/camera/{_devId}_camera/config", ct);
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        _intentionalShutdown = true;
        try
        {
            _sensorCts?.Cancel();
        }
        catch { /* ignore */ }

        if (_client?.IsConnected == true)
        {
            await _client.PublishAsync(
                new MqttApplicationMessageBuilder().WithTopic(_availabilityTopic).WithPayload("offline").WithRetainFlag().Build(),
                ct);
            await _client.DisconnectAsync(new MqttClientDisconnectOptions());
        }
    }

    public async Task PublishGestureMessageAsync(string topicSuffix, CancellationToken ct = default)
    {
        if (_client == null || !_client.IsConnected) return;
        var suffix = MqttDiscovery.SanitizeId(topicSuffix);
        if (string.IsNullOrWhiteSpace(suffix)) return;
        var topic = $"{_prefix}/command/{_devId}/gesture/{suffix}";
        await _client.PublishAsync(
            new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload("ON").Build(),
            ct);
    }

    /// <summary>Manual reconnect: disconnects (if connected) so the same backoff loop as automatic recovery runs, or kicks reconnect if already disconnected.</summary>
    public async Task ReconnectManuallyAsync(CancellationToken ct = default)
    {
        if (_disposed || _client == null) return;
        _intentionalShutdown = false;
        try
        {
            if (_client.IsConnected)
            {
                await _client.PublishAsync(
                    new MqttApplicationMessageBuilder().WithTopic(_availabilityTopic).WithPayload("offline").WithRetainFlag().Build(),
                    ct);
                await _client.DisconnectAsync(new MqttClientDisconnectOptions());
            }
            else
            {
                _ = Task.Run(TryReconnectLoopAsync);
            }
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, ex);
            _ = Task.Run(TryReconnectLoopAsync);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _intentionalShutdown = true;
        if (_powerHandlerAttached)
        {
            MonitorPowerTracker.TurnedOn -= OnMonitorTurnedOn;
            _powerHandlerAttached = false;
        }

        try
        {
            _sensorCts?.Cancel();
            _sensorCts?.Dispose();
        }
        catch { /* ignore */ }

        _client?.Dispose();
        _disposed = true;
        try
        {
            _reconnectGate.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            _brightnessPublishGate.Dispose();
        }
        catch
        {
            // ignore
        }

        GC.SuppressFinalize(this);
    }
}
