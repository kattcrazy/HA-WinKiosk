using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HAWinKiosk.Camera;
using HAWinKiosk.Mqtt;
using HAWinKiosk.Mqtt.Commands;
using HAWinKiosk.Mqtt.Models;
using HAWinKiosk.Settings;
using Microsoft.Web.WebView2.Core;

namespace HAWinKiosk;

public partial class KioskWindow : Window, IKioskHostActions
{
    private MqttClientService? _mqtt;
    private readonly CameraStreamCoordinator _cameraStream = new();
    private AppSettings _settings = new();
    private bool _webHooksAttached;
    private bool _serverCertErrorHookAttached;
    private bool _permissionRequestHookAttached;
    private DoNotDisturbManager? _dndManager;

    private readonly object _gestureFramesLock = new();
    private readonly HashSet<CoreWebView2Frame> _gestureFrames = new();
    private readonly DispatcherTimer _updatePopupTimer = new();
    private nint _keyboardHookHandle = nint.Zero;
    private LowLevelKeyboardProc? _keyboardHookProc;
    private nint _foregroundHookHandle = nint.Zero;
    private WinEventDelegate? _foregroundHookProc;
    private bool _taskbarHidden;
    private bool _isClosing;
    private readonly bool _hasTouchInput = Tablet.TabletDevices.OfType<TabletDevice>().Any(d => d.Type == TabletDeviceType.Touch);
    private bool _audioUiPopulating;
    private string? _gestureDocumentScriptId;
    private bool _mainNavigationSucceeded = true;
    private readonly List<(string Id, SettingsSliderRow Row, int LoadedPercent)> _monitorBrightnessRows = [];
    private int _brightnessSliderGen;

    public KioskWindow(bool showSettingsFirst = false, bool previewWebViewError = false)
    {
        InitializeComponent();
        _showSettingsFirst = showSettingsFirst;
        _previewWebViewError = previewWebViewError;
        BreakingChangesBannerPopup.PlacementTarget = this;
        BreakingChangesBannerPopup.Placement = PlacementMode.Custom;
        BreakingChangesBannerPopup.CustomPopupPlacementCallback = PositionBreakingChangesBannerCustom;
        SettingsButtonPopup.PlacementTarget = this;
        CustomButtonPopup.PlacementTarget = this;
        ContentRendered += (_, _) => UpdateSettingsButtonVisibility();
        _updatePopupTimer.Interval = TimeSpan.FromSeconds(2.5);
        _updatePopupTimer.Tick += (_, _) =>
        {
            _updatePopupTimer.Stop();
            if (UpdateStatusPopup != null) UpdateStatusPopup.Visibility = Visibility.Collapsed;
        };
    }

    private readonly bool _showSettingsFirst;
    private readonly bool _previewWebViewError;

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // Always restore first so a previous force-kill cannot leave the shell hidden.
        RestoreTaskbar();
        StartMenuGuard.RestoreEdgeGestures();
        _settings = SettingsManager.Load();
        if (_previewWebViewError)
            ApplyKioskBounds(forceTopmost: true);
        else
            ApplyLockdownMode();
        DisplayPowerMonitor.Register(new WindowInteropHelper(this).Handle);

        ApplySettingsUiTheme();
        PlaybackAudio.ApplyPersisted(_settings.AudioOutput);
        ApplyDoNotDisturbIfEnabled();
        ConfigureGestureFallbackOverlay();

        if (_previewWebViewError)
        {
            ShowWebViewInitFailure(runtimeMissing: true, detail: null);
            return;
        }

        if (_settings.AutoStart.Enabled)
            AutoStartManager.SetEnabled(true);

        if (_showSettingsFirst)
        {
            PopulateSettingsForm();
            ShowSettings();
        }
        else
        {
            ShowKiosk();
            await StartKioskContentAsync();
        }
    }

    private void ApplyDoNotDisturbIfEnabled()
    {
        try
        {
            _dndManager ??= new DoNotDisturbManager();
            _dndManager.SetEnabled(_settings.Kiosk.DoNotDisturbEnabled);
        }
        catch
        {
            // Best-effort: never prevent kiosk from running if Windows settings tweak fails.
        }
    }

    private void ApplyKioskBounds(bool forceTopmost = true)
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
        // WinForms Screen.Bounds are in device pixels, but WPF layout uses DIPs.
        // If display scaling isn't 100%, mixing the units can cause small viewport clipping
        // (more noticeable in portrait).
        double scaleX = 1, scaleY = 1;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            scaleX = dpi.DpiScaleX;
            scaleY = dpi.DpiScaleY;
        }
        catch
        {
            // Fallback to 1:1 units if DPI isn't available yet.
        }

        WindowState = WindowState.Normal;
        Left = screen.Bounds.Left / scaleX;
        Top = screen.Bounds.Top / scaleY;
        Width = screen.Bounds.Width / scaleX;
        Height = screen.Bounds.Height / scaleY;
        Topmost = forceTopmost;
    }

    private bool ShouldForceTopmost() =>
        _settings.Kiosk.LockdownEnabled && !_settings.Kiosk.AllowAppsOnTop;

    private void Window_Activated(object sender, EventArgs e)
    {
        if (_isClosing) return;
        if (!ShouldForceTopmost())
        {
            // Keep Z-order honest when "allow apps on top" is enabled.
            if (_settings.Kiosk.LockdownEnabled && _settings.Kiosk.AllowAppsOnTop)
                ApplyNativeTopmost(false);
            return;
        }
        ApplyNativeTopmost(true);
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (_isClosing) return;
        // Do not force-activate here; it can steal focus from modal dialogs (PIN entry).
        if (OwnedWindows.OfType<Window>().Any(w => w.IsVisible)) return;
        if (!ShouldForceTopmost())
        {
            if (_settings.Kiosk.LockdownEnabled && _settings.Kiosk.AllowAppsOnTop)
            {
                // Deactivate can race the new foreground HWND; yield after focus settles.
                Dispatcher.BeginInvoke(() => YieldZOrderToForeground(nint.Zero), DispatcherPriority.Input);
            }
            return;
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing || !ShouldForceTopmost()) return;
            ApplyNativeTopmost(true);
        });
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isClosing = true;
        // Taskbar first so a later crash during cleanup cannot leave it hidden.
        RestoreTaskbar();
        _taskbarHidden = false;
        DisplayPowerMonitor.Unregister();
        DisableKioskLockdown();
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox cb, string tag)
    {
        var t = tag.ToLowerInvariant();
        foreach (System.Windows.Controls.ComboBoxItem item in cb.Items)
        {
            if (item.Tag?.ToString()?.ToLowerInvariant() == t)
            {
                cb.SelectedItem = item;
                return;
            }
        }
    }

    private static string SelectedTag(System.Windows.Controls.ComboBox cb, string fallback = "disabled")
    {
        return cb.SelectedItem is ComboBoxItem item && item.Tag is string tag && !string.IsNullOrWhiteSpace(tag)
            ? tag.ToLowerInvariant()
            : fallback;
    }

    private static bool IsEnabledGestureAction(System.Windows.Controls.ComboBox cb) => SelectedTag(cb) != "disabled";

    /// <summary>MQTT message (suffix) or manual MQTT reconnect (<c>mqtt_publish</c>).</summary>
    private static bool IsMqttOrPublishGestureAction(System.Windows.Controls.ComboBox cb)
    {
        var t = SelectedTag(cb);
        return t is "mqtt" or "mqtt_publish";
    }

    private static void ApplyMqttGesturePanelMode(
        System.Windows.Controls.ComboBox actionCombo,
        System.Windows.Controls.TextBlock heading,
        System.Windows.Controls.TextBlock prefixText,
        System.Windows.Controls.TextBox topicBox,
        System.Windows.Controls.TextBlock reconnectHelpText,
        string headingWhenSuffix,
        string headingWhenReconnect)
    {
        var tag = SelectedTag(actionCombo);
        var isSuffix = tag == "mqtt";
        var isReconnect = tag == "mqtt_publish";
        prefixText.Visibility = isSuffix ? Visibility.Visible : Visibility.Collapsed;
        topicBox.Visibility = isSuffix ? Visibility.Visible : Visibility.Collapsed;
        reconnectHelpText.Visibility = isReconnect ? Visibility.Visible : Visibility.Collapsed;
        heading.Text = isReconnect ? headingWhenReconnect : headingWhenSuffix;
    }

    private void GestureAction_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateGestureOptionsVisibility();
    }

    private void MqttCmdPowerShellToggle_Changed(object sender, RoutedEventArgs e)
    {
        UpdatePowerShellCommandVisibility();
        if (MqttCmdPowerShellToggle.IsChecked == true
            && MqttCmdPowerShellRowsPanel != null
            && MqttCmdPowerShellRowsPanel.Children.Count == 0)
            RebuildPowerShellRows([new PowerShellCommandItem()]);
    }

    private void CustomButtonEnabledToggle_Changed(object sender, RoutedEventArgs e)
    {
        UpdateCustomButtonOptionsVisibility();
    }

    private void CustomButtonAction_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateCustomButtonOptionsVisibility();
    }

    private void CustomButtonIconBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (CustomButtonIconPreview != null)
            MdiIconHelper.ApplyTo(CustomButtonIconPreview, CustomButtonIconBox.Text);
    }

    private void MqttCmdWindowsUpdateToggle_Changed(object sender, RoutedEventArgs e)
    {
        UpdateWindowsUpdateNoteVisibility();
    }

    private void EnableMicToggle_Changed(object sender, RoutedEventArgs e)
    {
        UpdateMicInputVisibility();
    }

    private void DeviceNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateGestureTopicPrefixPreviews();
        UpdateNavigateTopicPreview();
        UpdateCustomButtonOptionsVisibility();
    }

    private void UpdateGestureTopicPrefixPreviews()
    {
        if (DeviceNameBox == null
            || GestureSingleTapMqttPrefixText == null
            || GestureDoubleTapMqttPrefixText == null
            || GestureSwipeMqttPrefixText == null
            || GestureTwoFingerSwipeMqttPrefixText == null
            || GestureSwipeHoldMqttPrefixText == null
            || GestureTwoFingerSwipeHoldMqttPrefixText == null
            || GesturePinchMqttPrefixText == null
            || GestureZoomMqttPrefixText == null
            || GestureTripleTapMqttPrefixText == null
            || GestureQuadTapMqttPrefixText == null
            || GestureQuintTapMqttPrefixText == null)
            return;

        var prefix = string.IsNullOrWhiteSpace(_settings.Mqtt.DiscoveryPrefix) ? "homeassistant" : _settings.Mqtt.DiscoveryPrefix.Trim();
        var rawDevice = string.IsNullOrWhiteSpace(DeviceNameBox.Text) ? (_settings.Mqtt.DeviceName ?? "living-room-kiosk") : DeviceNameBox.Text;
        var devId = MqttDiscovery.SanitizeId(rawDevice);
        var topicPrefix = $"{prefix}/command/{devId}/gesture/";
        GestureSingleTapMqttPrefixText.Text = topicPrefix;
        GestureDoubleTapMqttPrefixText.Text = topicPrefix;
        GestureSwipeMqttPrefixText.Text = topicPrefix;
        GestureTwoFingerSwipeMqttPrefixText.Text = topicPrefix;
        GestureSwipeHoldMqttPrefixText.Text = topicPrefix;
        GestureTwoFingerSwipeHoldMqttPrefixText.Text = topicPrefix;
        GesturePinchMqttPrefixText.Text = topicPrefix;
        GestureZoomMqttPrefixText.Text = topicPrefix;
        GestureTripleTapMqttPrefixText.Text = topicPrefix;
        GestureQuadTapMqttPrefixText.Text = topicPrefix;
        GestureQuintTapMqttPrefixText.Text = topicPrefix;
    }

    private void UpdateGestureOptionsVisibility()
    {
        GestureSingleTapLocationPanel.Visibility = IsEnabledGestureAction(GestureSingleTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureDoubleTapLocationPanel.Visibility = IsEnabledGestureAction(GestureDoubleTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureSwipeOptionsPanel.Visibility = IsEnabledGestureAction(GestureSwipeActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureTwoFingerSwipeDirectionPanel.Visibility = IsEnabledGestureAction(GestureTwoFingerSwipeActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureSwipeHoldDirectionPanel.Visibility = IsEnabledGestureAction(GestureSwipeHoldActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureSwipeHoldOptionsPanel.Visibility = IsEnabledGestureAction(GestureSwipeHoldActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureTwoFingerSwipeHoldDirectionPanel.Visibility = IsEnabledGestureAction(GestureTwoFingerSwipeHoldActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureTwoFingerSwipeHoldOptionsPanel.Visibility = IsEnabledGestureAction(GestureTwoFingerSwipeHoldActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureZoomDirectionPanel.Visibility = IsEnabledGestureAction(GestureZoomActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureTripleTapLocationPanel.Visibility = IsEnabledGestureAction(GestureTripleTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureQuadTapLocationPanel.Visibility = IsEnabledGestureAction(GestureQuadTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureQuintTapLocationPanel.Visibility = IsEnabledGestureAction(GestureQuintTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;

        GestureSingleTapMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureSingleTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureDoubleTapMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureDoubleTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureSwipeMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureSwipeActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureTwoFingerSwipeMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureTwoFingerSwipeActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureSwipeHoldMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureSwipeHoldActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureTwoFingerSwipeHoldMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureTwoFingerSwipeHoldActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GesturePinchMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GesturePinchActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureZoomMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureZoomActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureTripleTapMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureTripleTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureQuadTapMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureQuadTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;
        GestureQuintTapMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(GestureQuintTapActionCombo) ? Visibility.Visible : Visibility.Collapsed;

        ApplyMqttGesturePanelMode(GestureSingleTapActionCombo, GestureSingleTapMqttTopicHeadingText, GestureSingleTapMqttPrefixText, GestureSingleTapMqttTopicBox, GestureSingleTapMqttReconnectHelpText,
            "Single tap MQTT topic", "Single tap MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureDoubleTapActionCombo, GestureDoubleTapMqttTopicHeadingText, GestureDoubleTapMqttPrefixText, GestureDoubleTapMqttTopicBox, GestureDoubleTapMqttReconnectHelpText,
            "Double tap MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureTripleTapActionCombo, GestureTripleTapMqttTopicHeadingText, GestureTripleTapMqttPrefixText, GestureTripleTapMqttTopicBox, GestureTripleTapMqttReconnectHelpText,
            "Triple tap MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureQuadTapActionCombo, GestureQuadTapMqttTopicHeadingText, GestureQuadTapMqttPrefixText, GestureQuadTapMqttTopicBox, GestureQuadTapMqttReconnectHelpText,
            "Quadruple tap MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureQuintTapActionCombo, GestureQuintTapMqttTopicHeadingText, GestureQuintTapMqttPrefixText, GestureQuintTapMqttTopicBox, GestureQuintTapMqttReconnectHelpText,
            "Quintuple tap MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureSwipeActionCombo, GestureSwipeMqttTopicHeadingText, GestureSwipeMqttPrefixText, GestureSwipeMqttTopicBox, GestureSwipeMqttReconnectHelpText,
            "Swipe MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureSwipeHoldActionCombo, GestureSwipeHoldMqttTopicHeadingText, GestureSwipeHoldMqttPrefixText, GestureSwipeHoldMqttTopicBox, GestureSwipeHoldMqttReconnectHelpText,
            "Swipe and hold MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureTwoFingerSwipeActionCombo, GestureTwoFingerSwipeMqttTopicHeadingText, GestureTwoFingerSwipeMqttPrefixText, GestureTwoFingerSwipeMqttTopicBox, GestureTwoFingerSwipeMqttReconnectHelpText,
            "Two-finger swipe MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureTwoFingerSwipeHoldActionCombo, GestureTwoFingerSwipeHoldMqttTopicHeadingText, GestureTwoFingerSwipeHoldMqttPrefixText, GestureTwoFingerSwipeHoldMqttTopicBox, GestureTwoFingerSwipeHoldMqttReconnectHelpText,
            "Two-finger swipe and hold MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GesturePinchActionCombo, GesturePinchMqttTopicHeadingText, GesturePinchMqttPrefixText, GesturePinchMqttTopicBox, GesturePinchMqttReconnectHelpText,
            "Pinch MQTT topic", "MQTT reconnect");
        ApplyMqttGesturePanelMode(GestureZoomActionCombo, GestureZoomMqttTopicHeadingText, GestureZoomMqttPrefixText, GestureZoomMqttTopicBox, GestureZoomMqttReconnectHelpText,
            "Zoom MQTT topic", "MQTT reconnect");
        TouchOnlyGesturesPanel.Visibility = _hasTouchInput ? Visibility.Visible : Visibility.Collapsed;
        UpdateGestureTopicPrefixPreviews();
    }

    private void UpdatePowerShellCommandVisibility()
    {
        if (MqttCmdPowerShellCommandPanel == null || MqttCmdPowerShellToggle == null) return;
        MqttCmdPowerShellCommandPanel.Visibility = MqttCmdPowerShellToggle.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateCustomButtonOptionsVisibility()
    {
        if (CustomButtonOptionsPanel == null || CustomButtonEnabledToggle == null) return;
        var enabled = CustomButtonEnabledToggle.IsChecked == true;
        CustomButtonOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled || CustomButtonMqttTopicPanel == null || CustomButtonActionCombo == null)
            return;

        CustomButtonMqttTopicPanel.Visibility = IsMqttOrPublishGestureAction(CustomButtonActionCombo)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplyMqttGesturePanelMode(
            CustomButtonActionCombo,
            CustomButtonMqttTopicHeadingText,
            CustomButtonMqttPrefixText,
            CustomButtonMqttTopicBox,
            CustomButtonMqttReconnectHelpText,
            "MQTT topic suffix",
            "MQTT reconnect");

        var prefix = string.IsNullOrWhiteSpace(_settings.Mqtt.DiscoveryPrefix) ? "homeassistant" : _settings.Mqtt.DiscoveryPrefix.Trim();
        var rawDevice = string.IsNullOrWhiteSpace(DeviceNameBox?.Text) ? (_settings.Mqtt.DeviceName ?? "living-room-kiosk") : DeviceNameBox.Text;
        var devId = MqttDiscovery.SanitizeId(rawDevice);
        CustomButtonMqttPrefixText.Text = $"{prefix}/command/{devId}/gesture/";
    }

    private void RebuildPowerShellRows(IReadOnlyList<PowerShellCommandItem> items)
    {
        if (MqttCmdPowerShellRowsPanel == null) return;
        MqttCmdPowerShellRowsPanel.Children.Clear();
        if (items.Count == 0)
            AddPowerShellRow(new PowerShellCommandItem());
        else
        {
            foreach (var item in items)
                AddPowerShellRow(item);
        }
        RefreshPowerShellRowChrome();
    }

    private void AddPowerShellRow(PowerShellCommandItem item)
    {
        if (MqttCmdPowerShellRowsPanel == null) return;

        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.35, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.65, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameBox = new System.Windows.Controls.TextBox
        {
            Text = string.IsNullOrWhiteSpace(item.Name) ? "Name" : item.Name,
            Style = (Style)FindResource("RoundedTextBox"),
            Margin = new Thickness(0, 0, 6, 0),
            Tag = "ps-name"
        };
        Grid.SetColumn(nameBox, 0);

        var cmdBox = new System.Windows.Controls.TextBox
        {
            Text = string.IsNullOrWhiteSpace(item.Command) ? "Command" : item.Command,
            Style = (Style)FindResource("RoundedTextBox"),
            Margin = new Thickness(0, 0, 6, 0),
            Tag = "ps-command"
        };
        Grid.SetColumn(cmdBox, 1);

        var deleteBtn = CreatePowerShellIconButton("\uE74D", "Remove");
        deleteBtn.Tag = "ps-delete";
        deleteBtn.Margin = new Thickness(0, 0, 6, 0);
        deleteBtn.Click += (_, _) =>
        {
            MqttCmdPowerShellRowsPanel.Children.Remove(row);
            if (MqttCmdPowerShellRowsPanel.Children.Count == 0)
                AddPowerShellRow(new PowerShellCommandItem());
            RefreshPowerShellRowChrome();
        };
        Grid.SetColumn(deleteBtn, 2);

        var addBtn = CreatePowerShellIconButton("\uE710", "Add");
        addBtn.Tag = "ps-add";
        addBtn.Click += (_, _) =>
        {
            AddPowerShellRow(new PowerShellCommandItem());
            RefreshPowerShellRowChrome();
        };
        Grid.SetColumn(addBtn, 3);

        row.Children.Add(nameBox);
        row.Children.Add(cmdBox);
        row.Children.Add(deleteBtn);
        row.Children.Add(addBtn);
        MqttCmdPowerShellRowsPanel.Children.Add(row);
    }

    private System.Windows.Controls.Button CreatePowerShellIconButton(string glyph, string toolTip)
    {
        var btn = new System.Windows.Controls.Button
        {
            Width = 40,
            Height = 40,
            MinHeight = 40,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 0),
            Style = (Style)FindResource("SecondaryActionButton"),
            ToolTip = toolTip,
            Content = new TextBlock
            {
                FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                Text = glyph,
                FontSize = 16,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        return btn;
    }

    private void RefreshPowerShellRowChrome()
    {
        if (MqttCmdPowerShellRowsPanel == null) return;
        var count = MqttCmdPowerShellRowsPanel.Children.Count;
        for (var i = 0; i < count; i++)
        {
            if (MqttCmdPowerShellRowsPanel.Children[i] is not Grid row) continue;
            var deleteBtn = row.Children.OfType<System.Windows.Controls.Button>()
                .FirstOrDefault(b => b.Tag as string == "ps-delete");
            var addBtn = row.Children.OfType<System.Windows.Controls.Button>()
                .FirstOrDefault(b => b.Tag as string == "ps-add");
            if (deleteBtn != null)
                deleteBtn.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (addBtn != null)
                addBtn.Visibility = i == count - 1 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private List<PowerShellCommandItem> ReadPowerShellRowsFromUi()
    {
        var list = new List<PowerShellCommandItem>();
        if (MqttCmdPowerShellRowsPanel == null) return list;
        foreach (var child in MqttCmdPowerShellRowsPanel.Children)
        {
            if (child is not Grid row) continue;
            var nameBox = row.Children.OfType<System.Windows.Controls.TextBox>()
                .FirstOrDefault(t => t.Tag as string == "ps-name");
            var cmdBox = row.Children.OfType<System.Windows.Controls.TextBox>()
                .FirstOrDefault(t => t.Tag as string == "ps-command");
            list.Add(new PowerShellCommandItem
            {
                Name = (nameBox?.Text ?? "").Trim(),
                Command = (cmdBox?.Text ?? "").Trim()
            });
        }
        return list;
    }

    private void UpdateBatterySensorVisibility()
    {
        if (MqttSensorBatteryPanel == null || MqttSensorBatteryToggle == null) return;
        var hasBattery = SensorReader.HasSystemBattery();
        MqttSensorBatteryPanel.Visibility = hasBattery ? Visibility.Visible : Visibility.Collapsed;
        if (!hasBattery)
            MqttSensorBatteryToggle.IsChecked = false;
    }

    private void UpdateGpuSensorVisibility()
    {
        if (MqttSensorGpuPanel == null || MqttSensorGpuToggle == null) return;
        var hasGpu = SensorReader.HasGpu();
        MqttSensorGpuPanel.Visibility = hasGpu ? Visibility.Visible : Visibility.Collapsed;
        if (!hasGpu)
            MqttSensorGpuToggle.IsChecked = false;
    }

    private void UpdateWindowsUpdateNoteVisibility()
    {
        if (MqttCmdWindowsUpdateNotePanel == null || MqttCmdWindowsUpdateToggle == null) return;
        MqttCmdWindowsUpdateNotePanel.Visibility = MqttCmdWindowsUpdateToggle.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateMicInputVisibility()
    {
        if (InputDevicePanel == null || EnableMicToggle == null) return;
        InputDevicePanel.Visibility = EnableMicToggle.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private bool _hasCameraDevice;

    private void UpdateCameraSettingsVisibility()
    {
        var show = _hasCameraDevice ? Visibility.Visible : Visibility.Collapsed;
        if (CameraDevicePanel != null)
            CameraDevicePanel.Visibility = show;
        if (CameraStreamPanel != null)
            CameraStreamPanel.Visibility = show;

        if (!_hasCameraDevice)
        {
            SelectComboByTag(CameraStreamModeSelect.ComboBox, "off");
            UpdateCameraStreamOptionsVisibility();
        }
    }

    private void CameraStreamModeSelect_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateCameraStreamOptionsVisibility();
        UpdateCameraMjpegUrlPreview();
    }

    private void CameraMjpegPortBox_TextChanged(object? sender, EventArgs e)
    {
        UpdateCameraMjpegUrlPreview();
    }

    private void PopulateCameraStreamForm()
    {
        if (CameraStreamModeSelect == null) return;
        if (!_hasCameraDevice)
        {
            SelectComboByTag(CameraStreamModeSelect.ComboBox, "off");
            UpdateCameraStreamOptionsVisibility();
            return;
        }

        var mode = (_settings.Sensors.CameraStream.Mode ?? "off").Trim().ToLowerInvariant();
        SelectComboByTag(CameraStreamModeSelect.ComboBox, mode == "mjpeg" ? "mjpeg" : "off");
        CameraFpsSlider.Value = Math.Clamp(_settings.Sensors.CameraStream.Fps, 1, 15);
        CameraMjpegPortBox.Text = Math.Clamp(_settings.Sensors.CameraStream.Port <= 0 ? 8081 : _settings.Sensors.CameraStream.Port, 1, 65535).ToString();
        UpdateCameraStreamOptionsVisibility();
        UpdateCameraMjpegUrlPreview();
    }

    private void UpdateCameraStreamOptionsVisibility()
    {
        if (CameraStreamOptionsPanel == null || CameraStreamModeSelect == null) return;
        if (!_hasCameraDevice)
        {
            CameraStreamOptionsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var mode = "off";
        if (CameraStreamModeSelect.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            mode = tag.Trim().ToLowerInvariant();

        CameraStreamOptionsPanel.Visibility = mode == "mjpeg" ? Visibility.Visible : Visibility.Collapsed;
        if (CameraMjpegOptionsPanel != null)
            CameraMjpegOptionsPanel.Visibility = mode == "mjpeg" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCameraMjpegUrlPreview()
    {
        if (CameraMjpegUrlText == null || CameraMjpegPortBox == null) return;
        var port = 8081;
        if (CameraMjpegPortBox.TryGetInt(out var p) && p is >= 1 and <= 65535)
            port = p;
        CameraMjpegUrlText.Text = $"http://{LocalLanIp.Detect()}:{port}/stream.mjpg";
    }

    private async Task PopulateCameraDevicesAsync()
    {
        if (CameraDeviceCombo == null) return;
        var selectedId = _settings.Kiosk.CameraDeviceId ?? "";
        CameraDeviceCombo.Items.Clear();
        _hasCameraDevice = false;

        try
        {
            var devices = await ListCameraDevicesWithTimeoutAsync();
            _hasCameraDevice = devices.Count > 0;
            if (_hasCameraDevice)
            {
                CameraDeviceCombo.Items.Add(new ComboBoxItem { Content = "Default camera", Tag = "" });
                foreach (var (id, name) in devices)
                    CameraDeviceCombo.Items.Add(new ComboBoxItem { Content = name, Tag = id });
                SelectCameraDeviceCombo(selectedId);
            }
        }
        catch
        {
            _hasCameraDevice = false;
        }

        UpdateCameraSettingsVisibility();
        PopulateCameraStreamForm();
    }

    private void SelectCameraDeviceCombo(string? deviceId)
    {
        if (CameraDeviceCombo == null || CameraDeviceCombo.Items.Count == 0) return;
        var want = deviceId ?? "";
        foreach (var o in CameraDeviceCombo.Items)
        {
            if (o is ComboBoxItem ci && ci.Tag is string tag && tag == want)
            {
                CameraDeviceCombo.SelectedItem = ci;
                return;
            }
        }

        CameraDeviceCombo.SelectedIndex = 0;
    }

    private static async Task<IReadOnlyList<(string Id, string Name)>> ListCameraDevicesWithTimeoutAsync()
    {
        try
        {
            var task = CameraCaptureService.ListDevicesAsync();
            if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(2))) != task)
                return [];
            return await task;
        }
        catch
        {
            return [];
        }
    }

    private async Task ApplyCameraStreamAsync()
    {
        try
        {
            var hasCam = _hasCameraDevice;
            if (!hasCam)
            {
                try
                {
                    var devices = await ListCameraDevicesWithTimeoutAsync();
                    hasCam = devices.Count > 0;
                    _hasCameraDevice = hasCam;
                }
                catch
                {
                    hasCam = false;
                }
            }

            if (!hasCam)
                _settings.Sensors.CameraStream.Mode = "off";

            await _cameraStream.ApplyAsync(_settings, _mqtt);
        }
        catch (Exception ex)
        {
            try
            {
                var path = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "HA-WinKiosk",
                    "camera.log");
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                System.IO.File.AppendAllText(path, $"{DateTime.Now:O} ApplyCameraStreamAsync: {ex}{Environment.NewLine}");
            }
            catch
            {
                // ignore
            }
        }
    }

    private void PopulateSettingsForm()
    {
        UrlBox.Text = _settings.Kiosk.Url ?? "";
        DoNotDisturbToggle.IsChecked = _settings.Kiosk.DoNotDisturbEnabled;
        IgnoreCertificateErrorsToggle.IsChecked = _settings.Kiosk.IgnoreCertificateErrors;
        BetaUpdatesToggle.IsChecked = _settings.Kiosk.BetaUpdates;
        MqttHostBox.Text = _settings.Mqtt.Host ?? "";
        MqttPortBox.Text = _settings.Mqtt.Port.ToString();
        MqttUsernameBox.Text = _settings.Mqtt.Username ?? "";
        MqttPasswordBox.Text = _settings.Mqtt.Password ?? "";
        DeviceNameBox.Text = _settings.Mqtt.DeviceName ?? "";
        AutoStartToggle.IsChecked = _settings.AutoStart.Enabled;
        WindowsUpdateRespectActiveHoursToggle.IsChecked = _settings.Kiosk.WindowsUpdateRespectActiveHours;
        PinProtectionToggle.IsChecked = !_settings.Kiosk.PinProtectionDisabled;
        SettingsPinBox.Text = _settings.Kiosk.Pin ?? "";
        PinHintBox.Text = _settings.Kiosk.PinHint ?? "";
        PinResetQuestionBox.Text = _settings.Kiosk.PinResetQuestion ?? "";
        PinResetAnswerBox.Text = _settings.Kiosk.PinResetAnswer ?? "";

        SelectComboByTag(GestureSingleTapActionCombo, _settings.Kiosk.Gestures.SingleTapAction);
        SelectComboByTag(GestureDoubleTapActionCombo, _settings.Kiosk.Gestures.DoubleTapAction);
        SelectComboByTag(GestureSwipeActionCombo, _settings.Kiosk.Gestures.SwipeAction);
        SelectComboByTag(GestureTwoFingerSwipeActionCombo, _settings.Kiosk.Gestures.TwoFingerSwipeAction);
        SelectComboByTag(GestureSwipeHoldActionCombo, _settings.Kiosk.Gestures.SwipeHoldAction);
        SelectComboByTag(GestureTwoFingerSwipeHoldActionCombo, _settings.Kiosk.Gestures.TwoFingerSwipeHoldAction);
        SelectComboByTag(GesturePinchActionCombo, _settings.Kiosk.Gestures.PinchAction);
        SelectComboByTag(GestureZoomActionCombo, _settings.Kiosk.Gestures.ZoomAction);
        SelectComboByTag(GestureTripleTapActionCombo, _settings.Kiosk.Gestures.TripleTapAction);
        SelectComboByTag(GestureQuadTapActionCombo, _settings.Kiosk.Gestures.QuadrupleTapAction);
        SelectComboByTag(GestureQuintTapActionCombo, _settings.Kiosk.Gestures.QuintupleTapAction);
        SelectComboByTag(GestureSingleTapLocationCombo, _settings.Kiosk.Gestures.SingleTapLocation);
        SelectComboByTag(GestureDoubleTapLocationCombo, _settings.Kiosk.Gestures.DoubleTapLocation);
        SelectComboByTag(GestureTripleTapLocationCombo, _settings.Kiosk.Gestures.TripleTapLocation);
        SelectComboByTag(GestureQuadTapLocationCombo, _settings.Kiosk.Gestures.QuadrupleTapLocation);
        SelectComboByTag(GestureQuintTapLocationCombo, _settings.Kiosk.Gestures.QuintupleTapLocation);
        SelectComboByTag(SwipeDirectionCombo, _settings.Kiosk.Gestures.SwipeDirection);
        SelectComboByTag(TwoFingerSwipeDirectionCombo, _settings.Kiosk.Gestures.TwoFingerSwipeDirection);
        SelectComboByTag(SwipeHoldDirectionCombo, _settings.Kiosk.Gestures.SwipeHoldDirection);
        SelectComboByTag(TwoFingerSwipeHoldDirectionCombo, _settings.Kiosk.Gestures.TwoFingerSwipeHoldDirection);
        SelectComboByTag(ZoomDirectionCombo, _settings.Kiosk.Gestures.ZoomDirection);
        SwipeHoldMsBox.Text = ((int)Math.Round(_settings.Kiosk.Gestures.SwipeHoldMs)).ToString(CultureInfo.InvariantCulture);
        TwoFingerSwipeHoldMsBox.Text = ((int)Math.Round(_settings.Kiosk.Gestures.TwoFingerSwipeHoldMs)).ToString(CultureInfo.InvariantCulture);
        GestureSingleTapMqttTopicBox.Text = _settings.Kiosk.Gestures.SingleTapMqttTopic ?? "";
        GestureDoubleTapMqttTopicBox.Text = _settings.Kiosk.Gestures.DoubleTapMqttTopic ?? "";
        GestureSwipeMqttTopicBox.Text = _settings.Kiosk.Gestures.SwipeMqttTopic ?? "";
        GestureTwoFingerSwipeMqttTopicBox.Text = _settings.Kiosk.Gestures.TwoFingerSwipeMqttTopic ?? "";
        GestureSwipeHoldMqttTopicBox.Text = _settings.Kiosk.Gestures.SwipeHoldMqttTopic ?? "";
        GestureTwoFingerSwipeHoldMqttTopicBox.Text = _settings.Kiosk.Gestures.TwoFingerSwipeHoldMqttTopic ?? "";
        GesturePinchMqttTopicBox.Text = _settings.Kiosk.Gestures.PinchMqttTopic ?? "";
        GestureZoomMqttTopicBox.Text = _settings.Kiosk.Gestures.ZoomMqttTopic ?? "";
        GestureTripleTapMqttTopicBox.Text = _settings.Kiosk.Gestures.TripleTapMqttTopic ?? "";
        GestureQuadTapMqttTopicBox.Text = _settings.Kiosk.Gestures.QuadrupleTapMqttTopic ?? "";
        GestureQuintTapMqttTopicBox.Text = _settings.Kiosk.Gestures.QuintupleTapMqttTopic ?? "";

        AllowZeroBrightnessToggle.IsChecked = _settings.ScreenBrightness.AllowZeroBrightness;
        PopulateMonitorBrightnessSliders();
        PageZoomSlider.Value = KioskConfig.ClampZoomPercent(_settings.Kiosk.ZoomPercent);
        PageZoomValueText.Text = $"{(int)Math.Round(PageZoomSlider.Value)}";

        _audioUiPopulating = true;
        try
        {
            PlaybackDeviceCombo.Items.Clear();
            PlaybackDeviceCombo.Items.Add(new ComboBoxItem { Content = "Default", Tag = "" });
            foreach (var (id, name) in PlaybackAudio.EnumerateRenderDevices())
                PlaybackDeviceCombo.Items.Add(new ComboBoxItem { Content = name, Tag = id });
            SelectPlaybackDeviceCombo(_settings.AudioOutput.PlaybackDeviceId);
            VolumePercentSlider.Value = Math.Clamp(_settings.AudioOutput.VolumePercent, 0, 100);
            VolumePercentValueText.Text = $"{(int)Math.Round(VolumePercentSlider.Value)}";
        }
        finally
        {
            _audioUiPopulating = false;
        }

        var sensors = _settings.Sensors.Enabled.Select(s => s.ToLowerInvariant()).ToHashSet();
        UpdateBatterySensorVisibility();
        UpdateGpuSensorVisibility();
        MqttSensorBatteryToggle.IsChecked = sensors.Contains("battery");
        MqttSensorCpuToggle.IsChecked = sensors.Contains("cpu");
        MqttSensorMemoryToggle.IsChecked = sensors.Contains("memory");
        MqttSensorGpuToggle.IsChecked = sensors.Contains("gpu");
        MqttSensorMonitorOnToggle.IsChecked = sensors.Contains("monitor_on");
        MqttSensorCurrentUrlToggle.IsChecked = sensors.Contains("current_url");
        MqttSensorIdleToggle.IsChecked = sensors.Contains("last_active");
        MqttSensorUpdatesPendingToggle.IsChecked = sensors.Contains("updates_pending");

        var cmds = _settings.Commands.Enabled.Select(s => s.ToLowerInvariant()).ToHashSet();
        MqttCmdShutdownToggle.IsChecked = cmds.Contains("shutdown");
        MqttCmdRestartToggle.IsChecked = cmds.Contains("restart");
        MqttCmdSleepToggle.IsChecked = cmds.Contains("sleep");
        MqttCmdMonSleepToggle.IsChecked = cmds.Contains("monitorsleep");
        MqttCmdMonWakeToggle.IsChecked = cmds.Contains("monitorwake");
        MqttCmdRefreshToggle.IsChecked = cmds.Contains("refresh");
        MqttCmdClearCacheToggle.IsChecked = cmds.Contains("clearcache");
        MqttCmdOpenSettingsToggle.IsChecked = cmds.Contains("opensettings");
        MqttCmdCloseSettingsToggle.IsChecked = cmds.Contains("closesettings");
        MqttCmdWindowsUpdateToggle.IsChecked = cmds.Contains("windowsupdate");
        MqttCmdPowerShellToggle.IsChecked = cmds.Contains("powershellcommand");
        RebuildPowerShellRows(_settings.Commands.PowerShellCommands ?? []);
        MqttCmdNavigateToggle.IsChecked = cmds.Contains("nav") || cmds.Contains("navigate");
        UpdateNavigateOptionsVisibility();
        UpdateNavigateTopicPreview();
        EnableMicToggle.IsChecked = _settings.Kiosk.EnableMic;

        InputDeviceCombo.Items.Clear();
        InputDeviceCombo.Items.Add(new ComboBoxItem { Content = "Default input device", Tag = "" });
        try
        {
            foreach (var (devId, name) in PlaybackAudio.EnumerateCaptureDevices())
                InputDeviceCombo.Items.Add(new ComboBoxItem { Content = name, Tag = devId });
        }
        catch
        {
            // Enumeration can throw on some drivers; keep Settings open.
        }

        SelectInputDeviceCombo(_settings.Kiosk.InputDeviceId);
        _ = PopulateCameraDevicesAsync();
        ShowSettingsButtonToggle.IsChecked = _settings.Kiosk.ShowSettingsButton;
        LockdownEnabledToggle.IsChecked = _settings.Kiosk.LockdownEnabled;
        AllowAppsOnTopToggle.IsChecked = _settings.Kiosk.AllowAppsOnTop;
        RestrictShortcutKeysToggle.IsChecked = _settings.Kiosk.RestrictShortcutKeys;
        UpdateLockdownOptionsVisibility();
        var custom = _settings.Kiosk.CustomButton ?? new CustomButtonConfig();
        CustomButtonEnabledToggle.IsChecked = custom.Enabled;
        CustomButtonIconBox.Text = string.IsNullOrWhiteSpace(custom.Icon) ? MdiIconHelper.DefaultMdiName : custom.Icon;
        SelectComboByTag(CustomButtonActionCombo, string.IsNullOrWhiteSpace(custom.Action) || custom.Action.Equals("disabled", StringComparison.OrdinalIgnoreCase)
            ? "reload"
            : custom.Action);
        CustomButtonMqttTopicBox.Text = custom.MqttTopic ?? "";
        MdiIconHelper.ApplyTo(CustomButtonIconPreview, CustomButtonIconBox.Text);
        SelectComboByTag(ThemeModeCombo, UiThemeHelper.NormalizeUiTheme(_settings.Kiosk.UiTheme));
        UpdateGestureOptionsVisibility();
        UpdateCustomButtonOptionsVisibility();
        UpdatePowerShellCommandVisibility();
        UpdateWindowsUpdateNoteVisibility();
        UpdateMicInputVisibility();
        UpdateExitButtonVisibility();

        UpdatePinProtectedFieldsVisibility();
        ApplySettingsUiTheme();
    }

    private void PopulateMonitorBrightnessSliders()
    {
        _ = PopulateMonitorBrightnessSlidersAsync();
    }

    private async Task PopulateMonitorBrightnessSlidersAsync()
    {
        var gen = ++_brightnessSliderGen;
        MonitorBrightnessHost.Children.Clear();
        _monitorBrightnessRows.Clear();
        MonitorBrightnessEmptyText.Visibility = Visibility.Collapsed;

        List<ScreenBrightnessCommand.MonitorInfo> monitors;
        try
        {
            monitors = await Task.Run(ScreenBrightnessCommand.ListMonitors).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Monitor brightness list failed: {ex.Message}");
            monitors = [];
        }

        if (gen != _brightnessSliderGen)
            return;

        var allowZero = AllowZeroBrightnessToggle.IsChecked == true;
        var min = allowZero ? 0 : 1;
        foreach (var monitor in monitors)
        {
            var value = Math.Clamp(monitor.Percent, min, 100);
            if (!allowZero && value < 1)
                value = 1;

            var row = new SettingsSliderRow
            {
                Label = $"{monitor.Name} (%)",
                Minimum = min,
                Maximum = 100,
                Value = value
            };
            MonitorBrightnessHost.Children.Add(row);
            _monitorBrightnessRows.Add((monitor.Id, row, value));
        }

        MonitorBrightnessEmptyText.Visibility =
            _monitorBrightnessRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyBrightnessSliderMinimum()
    {
        var allowZero = AllowZeroBrightnessToggle.IsChecked == true;
        var min = allowZero ? 0 : 1;
        foreach (var (_, row, _) in _monitorBrightnessRows)
        {
            row.Minimum = min;
            if (!allowZero && row.Value < 1)
                row.Value = 1;
        }
    }

    private void AllowZeroBrightnessToggle_Changed(object sender, RoutedEventArgs e)
    {
        ApplyBrightnessSliderMinimum();
    }

    private void MqttCmdNavigateToggle_Changed(object sender, RoutedEventArgs e)
    {
        UpdateNavigateOptionsVisibility();
        UpdateNavigateTopicPreview();
    }

    private void UpdateNavigateOptionsVisibility()
    {
        if (MqttCmdNavigateOptionsPanel == null || MqttCmdNavigateToggle == null) return;
        MqttCmdNavigateOptionsPanel.Visibility = MqttCmdNavigateToggle.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateNavigateTopicPreview()
    {
        if (MqttNavigateTopicPreviewText == null || DeviceNameBox == null) return;
        var prefix = string.IsNullOrWhiteSpace(_settings.Mqtt.DiscoveryPrefix)
            ? "homeassistant"
            : _settings.Mqtt.DiscoveryPrefix.Trim();
        var rawDevice = string.IsNullOrWhiteSpace(DeviceNameBox.Text)
            ? (_settings.Mqtt.DeviceName ?? "living-room-kiosk")
            : DeviceNameBox.Text;
        var devId = MqttDiscovery.SanitizeId(rawDevice);
        MqttNavigateTopicPreviewText.Text = MqttDiscovery.NavigateTopic(prefix, devId);
    }

    private void PinProtectionToggle_Changed(object sender, RoutedEventArgs e)
    {
        UpdatePinProtectedFieldsVisibility();
    }

    private void UpdatePinProtectedFieldsVisibility()
    {
        PinProtectedFieldsPanel.Visibility = PinProtectionToggle.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void LockdownEnabledToggle_Changed(object sender, RoutedEventArgs e)
    {
        UpdateLockdownOptionsVisibility();
    }

    private void UpdateLockdownOptionsVisibility()
    {
        LockdownOptionsPanel.Visibility = LockdownEnabledToggle.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ShowSettings()
    {
        WebView.Visibility = Visibility.Collapsed;
        SettingsButtonPopup.IsOpen = false;
        CustomButtonPopup.IsOpen = false;
        if (BreakingChangesBannerPopup != null)
            BreakingChangesBannerPopup.IsOpen = false;
        CollapseAllSettingsSections();
        SettingsPanel.Visibility = Visibility.Visible;
        UpdateExitButtonVisibility();
    }

    private void CollapseAllSettingsSections()
    {
        foreach (var section in FindLogicalChildren<SettingsSection>(SettingsPanel))
            section.IsExpanded = false;
    }

    private static IEnumerable<T> FindLogicalChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent == null)
            yield break;

        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is T match)
                yield return match;

            foreach (var nested in FindLogicalChildren<T>(child))
                yield return nested;
        }
    }

    private void ShowKiosk()
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        WebView.Visibility = Visibility.Visible;
        UpdateSettingsButtonVisibility();
        UpdateBreakingChangesBanner();
    }

    private void UpdateBreakingChangesBanner()
    {
        if (BreakingChangesBannerPopup == null || BreakingChangesBanner == null)
            return;

        if (!ReleaseInfo.HasBreakingChanges)
        {
            BreakingChangesBannerPopup.IsOpen = false;
            return;
        }

        var version = ReleaseInfo.GetVersionLabel();
        if (!BreakingChangesNoticeStore.ShouldShow(version))
        {
            BreakingChangesBannerPopup.IsOpen = false;
            return;
        }

        BreakingChangesNoticeStore.RecordFirstShown(version);
        BreakingChangesBannerPopup.IsOpen = true;
        _ = Dispatcher.BeginInvoke(new Action(PositionBreakingChangesBannerPopup), DispatcherPriority.Loaded);
    }

    private void PositionBreakingChangesBannerPopup()
    {
        if (BreakingChangesBannerPopup is not { IsOpen: true })
            return;

        // CustomPopupPlacementCallback only re-runs when offset changes.
        BreakingChangesBannerPopup.HorizontalOffset = 0.1;
        BreakingChangesBannerPopup.HorizontalOffset = 0;
    }

    private CustomPopupPlacement[] PositionBreakingChangesBannerCustom(System.Windows.Size popupSize, System.Windows.Size targetSize, System.Windows.Point _)
    {
        const double margin = 16;
        var width = targetSize.Width > 1 ? targetSize.Width : ActualWidth;
        var height = targetSize.Height > 1 ? targetSize.Height : ActualHeight;
        if (width <= 0) width = 1;
        if (height <= 0) height = 1;

        var x = Math.Max(margin, (width - popupSize.Width) / 2);
        var y = Math.Max(margin, height - popupSize.Height - margin);
        return
        [
            new CustomPopupPlacement(new System.Windows.Point(x, y), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new System.Windows.Point(x, margin), PopupPrimaryAxis.Horizontal)
        ];
    }

    private void BreakingChangesBannerDismiss_Click(object sender, RoutedEventArgs e)
    {
        BreakingChangesNoticeStore.Dismiss(ReleaseInfo.GetVersionLabel());
        if (BreakingChangesBannerPopup != null)
            BreakingChangesBannerPopup.IsOpen = false;
    }

    private static bool IsLikelyShellMode()
    {
        try
        {
            return Process.GetProcessesByName("explorer").Length == 0;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateExitButtonVisibility()
    {
        if (ExitToWindowsButton == null) return;
        // Based on saved settings (and shell mode), not the live lockdown toggle.
        var hide = !_settings.Kiosk.LockdownEnabled || IsLikelyShellMode();
        ExitToWindowsButton.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateSettingsButtonVisibility()
    {
        var settingsOpen = SettingsPanel.Visibility == Visibility.Visible;
        if (settingsOpen)
        {
            SettingsButtonPopup.IsOpen = false;
            CustomButtonPopup.IsOpen = false;
            return;
        }

        var showGear = _settings.Kiosk.ShowSettingsButton;
        var showCustom = _settings.Kiosk.CustomButton?.Enabled == true;

        SettingsButtonPopup.IsOpen = showGear;
        CustomButtonPopup.IsOpen = showCustom;

        if (showCustom)
            ApplyCustomButtonIcon();

        PositionKioskChromeButtons();
    }

    private void PositionKioskChromeButtons()
    {
        if (!SettingsButtonPopup.IsOpen && !CustomButtonPopup.IsOpen)
            return;

        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            _ = Dispatcher.BeginInvoke(new Action(PositionKioskChromeButtons), DispatcherPriority.Loaded);
            return;
        }

        const double size = 40;
        const double margin = 16;
        const double gap = 8;
        // AbsolutePoint is relative to the outer window; clear the title bar when not borderless.
        var top = margin;
        var rightInset = margin;
        if (!_settings.Kiosk.LockdownEnabled)
        {
            var frame = SystemParameters.WindowNonClientFrameThickness;
            top = frame.Top + margin;
            rightInset = frame.Right + margin;
        }

        var rightEdge = ActualWidth - rightInset;

        if (SettingsButtonPopup.IsOpen)
        {
            SettingsButtonPopup.HorizontalOffset = rightEdge - size;
            SettingsButtonPopup.VerticalOffset = top;
            rightEdge -= size + gap;
        }

        if (CustomButtonPopup.IsOpen)
        {
            CustomButtonPopup.HorizontalOffset = rightEdge - size;
            CustomButtonPopup.VerticalOffset = top;
        }
    }

    private void ApplyCustomButtonIcon()
    {
        if (CustomButtonIcon == null) return;
        MdiIconHelper.ApplyTo(CustomButtonIcon, _settings.Kiosk.CustomButton?.Icon);
    }

    private void ThemeModeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        ApplySettingsUiTheme();
    }

    private void PageZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PageZoomValueText != null)
            PageZoomValueText.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
    }

    private void ApplyPageZoom(int? percent = null)
    {
        var pct = KioskConfig.ClampZoomPercent(percent ?? _settings.Kiosk.ZoomPercent);
        try
        {
            WebView.ZoomFactor = pct / 100.0;
        }
        catch
        {
            // WebView may not be ready yet (startup / init failure).
        }
    }

    private void SelectPlaybackDeviceCombo(string? deviceId)
    {
        var want = deviceId ?? "";
        foreach (var o in PlaybackDeviceCombo.Items)
        {
            if (o is not ComboBoxItem ci) continue;
            var tag = ci.Tag as string ?? "";
            if (tag == want)
            {
                PlaybackDeviceCombo.SelectedItem = ci;
                return;
            }
        }

        if (PlaybackDeviceCombo.Items.Count > 0)
            PlaybackDeviceCombo.SelectedIndex = 0;
    }

    private void SelectInputDeviceCombo(string? deviceId)
    {
        var wantId = deviceId?.Trim() ?? "";
        foreach (var o in InputDeviceCombo.Items)
        {
            if (o is not ComboBoxItem ci) continue;
            if (ci.Tag is string t && t == wantId)
            {
                InputDeviceCombo.SelectedItem = ci;
                return;
            }
        }

        if (InputDeviceCombo.Items.Count > 0)
            InputDeviceCombo.SelectedIndex = 0;
    }

    private void PlaybackDeviceCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_audioUiPopulating || SettingsPanel.Visibility != Visibility.Visible)
            return;
        if (PlaybackDeviceCombo.SelectedItem is not ComboBoxItem ci) return;
        var id = ci.Tag as string ?? "";
        if (!string.IsNullOrEmpty(id))
            PlaybackAudio.TrySetDefaultPlaybackDevice(id);
    }

    private void VolumePercentSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumePercentValueText != null)
            VolumePercentValueText.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
        if (_audioUiPopulating || SettingsPanel.Visibility != Visibility.Visible)
            return;
        PlaybackAudio.TrySetDefaultVolumePercent((int)Math.Round(e.NewValue));
    }

    private string GetEffectiveUiThemeMode()
    {
        if (SettingsPanel.Visibility == Visibility.Visible
            && ThemeModeCombo.SelectedItem is ComboBoxItem ci
            && ci.Tag is string t
            && !string.IsNullOrEmpty(t))
            return t;
        return UiThemeHelper.NormalizeUiTheme(_settings.Kiosk.UiTheme);
    }

    private void ApplySettingsUiTheme()
    {
        var dark = UiThemeHelper.ResolveEffectiveDark(GetEffectiveUiThemeMode());
        ThemePalette.Apply(Resources, dark);
        ThemePalette.ApplyAppWide(dark);
        ApplyWindowIconForTheme(dark);
        if (BreakingChangesBannerPopup?.IsOpen == true)
            _ = Dispatcher.BeginInvoke(new Action(PositionBreakingChangesBannerPopup), DispatcherPriority.Loaded);
    }

    private void ApplyWindowIconForTheme(bool dark)
    {
        try
        {
            var pack = dark
                ? "pack://application:,,,/dark_logo.png"
                : "pack://application:,,,/light_logo.png";
            Icon = BitmapFrame.Create(new Uri(pack, UriKind.Absolute), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        catch
        {
            // Missing design-time asset or load failure - keep default icon.
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        PositionKioskChromeButtons();
        if (BreakingChangesBannerPopup.IsOpen)
            PositionBreakingChangesBannerPopup();
    }

    private async Task<bool> EnsureWebView2()
    {
        if (WebView.CoreWebView2 != null)
            return true;

        try
        {
            CoreWebView2EnvironmentOptions? options = null;
            if (IsWindowsServer())
            {
                options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = "--disable-gpu"
                };
            }

            var env = await AwaitOrTimeout(
                CoreWebView2Environment.CreateAsync(
                    null, SettingsManager.GetUserDataFolder(), options),
                TimeSpan.FromSeconds(15));
            if (env == null)
            {
                ShowWebViewInitFailure(runtimeMissing: false, detail: "WebView2 did not start in time.");
                return false;
            }

            if (!await AwaitOrTimeout(WebView.EnsureCoreWebView2Async(env), TimeSpan.FromSeconds(15)))
            {
                ShowWebViewInitFailure(runtimeMissing: false, detail: "WebView2 did not start in time.");
                return false;
            }

            try { WebView.UpdateWindowPos(); } catch { /* ignore */ }
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            ShowWebViewInitFailure(runtimeMissing: true, detail: ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            ShowWebViewInitFailure(runtimeMissing: false, detail: ex.Message);
            return false;
        }

        var wv = WebView.CoreWebView2;
        if (wv == null)
        {
            ShowWebViewInitFailure(runtimeMissing: false, detail: "WebView2 started but did not create a view.");
            return false;
        }
        wv.Settings.AreDefaultScriptDialogsEnabled = false;
        // Lock down browser-like behavior on touch kiosks.
        TrySetCoreWebView2BoolSetting(wv.Settings, "IsZoomControlEnabled", false);
        TrySetCoreWebView2BoolSetting(wv.Settings, "IsPinchZoomEnabled", false);
        TrySetCoreWebView2BoolSetting(wv.Settings, "IsSwipeNavigationEnabled", false);
        TrySetCoreWebView2BoolSetting(wv.Settings, "AreBrowserAcceleratorKeysEnabled", false);

        if (!_webHooksAttached)
        {
            _webHooksAttached = true;
            wv.WebMessageReceived += OnWebMessageReceived;
            wv.NavigationCompleted += OnNavigationCompleted;
            wv.FrameCreated += OnCoreWebViewFrameCreated;
        }

        // Optional: auto-allow invalid/self-signed certs to avoid "Advanced > Open page" interstitials.
        if (!_serverCertErrorHookAttached)
        {
            _serverCertErrorHookAttached = true;
            wv.ServerCertificateErrorDetected += OnServerCertificateErrorDetected;
        }

        // Auto-approve microphone access so kiosk pages do not show permission prompts.
        if (!_permissionRequestHookAttached)
        {
            _permissionRequestHookAttached = true;
            wv.PermissionRequested += OnPermissionRequested;
        }

        await RegisterGestureDocumentCreatedScriptAsync(wv);
        ApplyPageZoom();
        return true;
    }

    private static async Task<bool> AwaitOrTimeout(Task task, TimeSpan timeout)
    {
        if (await Task.WhenAny(task, Task.Delay(timeout)) != task)
            return false;
        await task;
        return true;
    }

    private static async Task<T?> AwaitOrTimeout<T>(Task<T> task, TimeSpan timeout) where T : class
    {
        if (await Task.WhenAny(task, Task.Delay(timeout)) != task)
            return null;
        return await task;
    }

    private async Task StartKioskContentAsync()
    {
        var webOk = await EnsureWebView2();
        var url = _settings.Kiosk.Url;
        var waitForCamera = KioskUrlNeedsLocalMjpeg(url);

        if (webOk)
            UpdateBreakingChangesBanner();

        if (waitForCamera)
            await StartMqttIfConfiguredAsync();
        else
            _ = StartMqttInBackgroundAsync();

        if (webOk)
            NavigateTo(url);
    }

    private bool KioskUrlNeedsLocalMjpeg(string? url)
    {
        var mode = (_settings.Sensors.CameraStream.Mode ?? "off").Trim();
        if (!mode.Equals("mjpeg", StringComparison.OrdinalIgnoreCase))
            return false;

        var safe = NormalizeNavigableUrl(url);
        return Uri.TryCreate(safe, UriKind.Absolute, out var uri)
            && uri.AbsolutePath.Contains("stream.mjpg", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWindowsServer()
    {
        try
        {
            var type = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion",
                "InstallationType",
                null) as string;
            return string.Equals(type, "Server", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void ShowWebViewInitFailure(bool runtimeMissing, string? detail)
    {
        PopulateSettingsForm();
        ShowSettings();

        var message = runtimeMissing
            ? "Microsoft Edge WebView2 Runtime was not found. Windows Server does not include it by default.\n\nInstall the Evergreen Runtime from https://developer.microsoft.com/microsoft-edge/webview2/ then click Save."
              + (string.IsNullOrWhiteSpace(detail) ? "" : $"\n\n{detail}")
            : $"The kiosk page could not start.\n\n{(string.IsNullOrWhiteSpace(detail) ? "Unknown error." : detail)}";

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isClosing) return;
            var wasTopmost = Topmost;
            Topmost = false;
            try
            {
                System.Windows.MessageBox.Show(
                    this,
                    message,
                    "HA WinKiosk",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            finally
            {
                if (!_isClosing)
                    Topmost = wasTopmost;
            }
        }), DispatcherPriority.Loaded);
    }

    private void ConfigureGestureFallbackOverlay()
    {
        GestureFallbackOverlay.Configure(_settings.Kiosk.Gestures, key => HandleGestureTrigger(key));
        GestureFallbackOverlay.SetFallbackActive(!_mainNavigationSucceeded);
    }

    private async Task RegisterGestureDocumentCreatedScriptAsync(CoreWebView2 wv)
    {
        if (!string.IsNullOrEmpty(_gestureDocumentScriptId))
        {
            try { wv.RemoveScriptToExecuteOnDocumentCreated(_gestureDocumentScriptId); } catch { /* ignore */ }
            _gestureDocumentScriptId = null;
        }

        var script = WebViewBridge.BuildDocumentScript(_settings.Kiosk);
        _gestureDocumentScriptId = await wv.AddScriptToExecuteOnDocumentCreatedAsync(script);
    }

    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        if (e.PermissionKind == CoreWebView2PermissionKind.Microphone)
            e.State = _settings.Kiosk.EnableMic
                ? CoreWebView2PermissionState.Allow
                : CoreWebView2PermissionState.Deny;
    }

    private void OnServerCertificateErrorDetected(object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
    {
        if (!_settings.Kiosk.IgnoreCertificateErrors)
            return;

        // Only auto-allow for the kiosk URL host/scheme to avoid globally trusting unrelated cert errors.
        if (!Uri.TryCreate(_settings.Kiosk.Url ?? "", UriKind.Absolute, out var kioskUri))
            return;

        var requestUriStr = e.RequestUri?.ToString();
        if (!Uri.TryCreate(requestUriStr, UriKind.Absolute, out var requestUri))
            return;

        var sameHost = string.Equals(requestUri.Host, kioskUri.Host, StringComparison.OrdinalIgnoreCase);
        var sameScheme = string.Equals(requestUri.Scheme, kioskUri.Scheme, StringComparison.OrdinalIgnoreCase);
        if (sameHost && sameScheme)
            e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
    }

    private void OnCoreWebViewFrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs e)
    {
        RegisterGestureHooksOnFrame(e.Frame);
    }

    /// <summary>Top-level iframes from <see cref="CoreWebView2.FrameCreated"/> (nested child frames require a newer WebView2 SDK with <c>CoreWebView2Frame.FrameCreated</c>).</summary>
    private void RegisterGestureHooksOnFrame(CoreWebView2Frame frame)
    {
        lock (_gestureFramesLock)
            _gestureFrames.Add(frame);

        frame.Destroyed += (_, _) =>
        {
            lock (_gestureFramesLock)
                _gestureFrames.Remove(frame);
        };

        frame.NavigationCompleted += async (_, navArgs) =>
        {
            if (frame.IsDestroyed() != 0)
                return;
            try { await TryInjectGestureScriptIntoFrameAsync(frame); } catch { /* ignore */ }
        };
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (WebView.CoreWebView2 == null) return;

        _mainNavigationSucceeded = e.IsSuccess;
        ApplyPageZoom();
        ConfigureGestureFallbackOverlay();

        try
        {
            await TryInjectGestureScriptIntoMainAsync();
        }
        catch
        {
            // optional: page may block script injection
        }

        UpdateSettingsButtonVisibility();
    }

    private async Task TryInjectGestureScriptIntoMainAsync()
    {
        if (WebView.CoreWebView2 == null) return;
        var script = WebViewBridge.BuildDocumentScript(_settings.Kiosk);
        await WebView.CoreWebView2.ExecuteScriptAsync(script);
    }

    /// <summary>Inject into an iframe. Cross-origin frames may reject injection; failures are ignored.</summary>
    private async Task TryInjectGestureScriptIntoFrameAsync(CoreWebView2Frame frame)
    {
        try
        {
            if (frame.IsDestroyed() != 0) return;
            var script = WebViewBridge.BuildDocumentScript(_settings.Kiosk);
            await frame.ExecuteScriptAsync(script);
        }
        catch
        {
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var json = e.WebMessageAsJson;
            if (string.IsNullOrWhiteSpace(json)) return;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            var type = typeEl.GetString();
            if (type == "gesture" && root.TryGetProperty("gesture", out var gestureEl))
            {
                var gesture = gestureEl.GetString();
                if (!string.IsNullOrWhiteSpace(gesture))
                    Dispatcher.BeginInvoke(new Action(() => HandleGestureTrigger(gesture)));
                return;
            }
        }
        catch
        {
            // malformed message from page
        }
    }

    private string GestureActionFor(string gestureKey)
    {
        return gestureKey.ToLowerInvariant() switch
        {
            "singletap" => (_settings.Kiosk.Gestures.SingleTapAction ?? "disabled").ToLowerInvariant(),
            "doubletap" => (_settings.Kiosk.Gestures.DoubleTapAction ?? "disabled").ToLowerInvariant(),
            "swipe" => (_settings.Kiosk.Gestures.SwipeAction ?? "disabled").ToLowerInvariant(),
            "twofingerswipe" => (_settings.Kiosk.Gestures.TwoFingerSwipeAction ?? "disabled").ToLowerInvariant(),
            "swipehold" => (_settings.Kiosk.Gestures.SwipeHoldAction ?? "disabled").ToLowerInvariant(),
            "twofingerswipehold" => (_settings.Kiosk.Gestures.TwoFingerSwipeHoldAction ?? "disabled").ToLowerInvariant(),
            "zoom" => (_settings.Kiosk.Gestures.ZoomAction ?? "disabled").ToLowerInvariant(),
            "pinch" => (_settings.Kiosk.Gestures.PinchAction ?? "disabled").ToLowerInvariant(),
            "tripletap" => (_settings.Kiosk.Gestures.TripleTapAction ?? "disabled").ToLowerInvariant(),
            "quadrupletap" => (_settings.Kiosk.Gestures.QuadrupleTapAction ?? "disabled").ToLowerInvariant(),
            "quintupletap" => (_settings.Kiosk.Gestures.QuintupleTapAction ?? "disabled").ToLowerInvariant(),
            _ => "disabled"
        };
    }

    private string? GestureMqttTopicFor(string gestureKey)
    {
        return gestureKey.ToLowerInvariant() switch
        {
            "singletap" => _settings.Kiosk.Gestures.SingleTapMqttTopic,
            "doubletap" => _settings.Kiosk.Gestures.DoubleTapMqttTopic,
            "swipe" => _settings.Kiosk.Gestures.SwipeMqttTopic,
            "twofingerswipe" => _settings.Kiosk.Gestures.TwoFingerSwipeMqttTopic,
            "swipehold" => _settings.Kiosk.Gestures.SwipeHoldMqttTopic,
            "twofingerswipehold" => _settings.Kiosk.Gestures.TwoFingerSwipeHoldMqttTopic,
            "zoom" => _settings.Kiosk.Gestures.ZoomMqttTopic,
            "pinch" => _settings.Kiosk.Gestures.PinchMqttTopic,
            "tripletap" => _settings.Kiosk.Gestures.TripleTapMqttTopic,
            "quadrupletap" => _settings.Kiosk.Gestures.QuadrupleTapMqttTopic,
            "quintupletap" => _settings.Kiosk.Gestures.QuintupleTapMqttTopic,
            _ => null
        };
    }

    private void HandleGestureTrigger(string gestureKey)
    {
        DispatchKioskAction(GestureActionFor(gestureKey), GestureMqttTopicFor(gestureKey));
    }

    private void CustomButton_Click(object sender, RoutedEventArgs e)
    {
        var cb = _settings.Kiosk.CustomButton ?? new CustomButtonConfig();
        DispatchKioskAction(cb.Action, cb.MqttTopic);
    }

    private void DispatchKioskAction(string? action, string? mqttTopic)
    {
        switch ((action ?? "disabled").Trim().ToLowerInvariant())
        {
            case "reload":
                ((IKioskHostActions)this).ReloadWebView();
                break;
            case "clearcache_reload":
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    await ClearBrowsingCacheUiAsync();
                    ((IKioskHostActions)this).ReloadWebView();
                });
                break;
            case "settings":
                RequestOpenSettings();
                break;
            case "mqtt":
                if (!string.IsNullOrWhiteSpace(mqttTopic) && _mqtt != null)
                    _ = _mqtt.PublishGestureMessageAsync(mqttTopic);
                break;
            case "mqtt_publish":
                if (_mqtt != null)
                    _ = _mqtt.ReconnectManuallyAsync();
                break;
            case "keyboard":
                ShowTouchKeyboard();
                break;
        }
    }

    private static void ShowTouchKeyboard()
    {
        try
        {
            var tabTip = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
                "microsoft shared",
                "ink",
                "TabTip.exe");
            if (File.Exists(tabTip))
            {
                Process.Start(new ProcessStartInfo(tabTip) { UseShellExecute = true });
                return;
            }
        }
        catch
        {
            // Fall through to osk.
        }

        try
        {
            Process.Start(new ProcessStartInfo("osk.exe") { UseShellExecute = true });
        }
        catch
        {
            // Best-effort only.
        }
    }

    private async Task ClearBrowsingCacheUiAsync()
    {
        if (WebView.CoreWebView2?.Profile == null) return;
        await WebView.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
    }

    private void NavigateTo(string url)
    {
        if (WebView.CoreWebView2 == null) return;
        var safeUrl = NormalizeNavigableUrl(url);
        try
        {
            WebView.CoreWebView2.Navigate(safeUrl);
        }
        catch (ArgumentException)
        {
            // WebView2 rejects some URIs (e.g. raw MJPEG as a top-level document).
            try { WebView.CoreWebView2.Navigate("about:blank"); } catch { /* ignore */ }
        }
        catch (Exception)
        {
            // Never let a bad navigation kill the kiosk process.
        }
    }

    private static string NormalizeNavigableUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "about:blank";

        var s = raw.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var abs) && !string.IsNullOrWhiteSpace(abs.Scheme))
            return abs.ToString();

        // If user entered host/path without scheme, prefer HTTP.
        if (Uri.TryCreate($"http://{s}", UriKind.Absolute, out var withHttp))
            return withHttp.ToString();

        return "about:blank";
    }

    private async Task StartMqttIfConfiguredAsync()
    {
        if (string.IsNullOrWhiteSpace(_settings.Mqtt.Host))
        {
            await ApplyCameraStreamAsync();
            return;
        }

        _mqtt = new MqttClientService();
        _mqtt.Error += (_, _) => { };

        try
        {
            await _mqtt.ConnectAsync(_settings, this);
        }
        catch
        {
            // MQTT optional; fail silently
        }

        await ApplyCameraStreamAsync();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        RequestOpenSettings();
    }

    /// <summary>Opens Settings after optional PIN (gear and secret tap).</summary>
    private void RequestOpenSettings()
    {
        _settings = SettingsManager.Load();
        if (!_settings.Kiosk.PinProtectionDisabled && !string.IsNullOrEmpty(_settings.Kiosk.Pin))
        {
            var dlg = new PinEntryWindow(
                _settings.Kiosk.PinHint,
                _settings.Kiosk.Pin,
                _settings.Kiosk.PinResetQuestion,
                _settings.Kiosk.PinResetAnswer,
                GetEffectiveUiThemeMode()) { Owner = this, Icon = Icon };
            if (dlg.ShowDialog() != true) return;
            if (dlg.PinResetRequested)
            {
                _settings.Kiosk.Pin = null;
                _settings.Kiosk.PinHint = null;
                SettingsManager.Save(_settings);
            }
        }

        PopulateSettingsForm();
        ShowSettings();
    }

    /// <summary>MQTT opensettings command - no PIN gate (trusted broker).</summary>
    private void OpenSettingsFromMqtt()
    {
        _settings = SettingsManager.Load();
        PopulateSettingsForm();
        ShowSettings();
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveButton.IsEnabled)
            return;
        SaveButton.IsEnabled = false;
        try
        {
            await SaveSettingsAsync();
        }
        finally
        {
            SaveButton.IsEnabled = true;
        }
    }

    private async Task SaveSettingsAsync()
    {
        ApplyFormToSettings();

        var brightnessChanges = _monitorBrightnessRows
            .Select(r => (r.Id, Requested: Math.Clamp((int)Math.Round(r.Row.Value), 0, 100), r.LoadedPercent, r.Row))
            .Where(r => r.Requested != r.LoadedPercent)
            .ToList();
        if (brightnessChanges.Count > 0)
        {
            var allowZero = _settings.ScreenBrightness.AllowZeroBrightness;
            var results = await Task.Run(() =>
            {
                var applied = new List<(string Id, int Percent, string? Error)>();
                foreach (var change in brightnessChanges)
                {
                    var pct = change.Requested;
                    if (!allowZero && pct < 1)
                        pct = 1;
                    try
                    {
                        applied.Add((change.Id, ScreenBrightnessCommand.Execute(change.Id, pct), null));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                    {
                        // Prefer hardware readback over reverting to the pre-Save slider value.
                        var reading = ScreenBrightnessCommand.ListMonitors()
                            .Find(m => string.Equals(m.Id, change.Id, StringComparison.OrdinalIgnoreCase));
                        var fallback = reading.Id != null ? reading.Percent : change.LoadedPercent;
                        applied.Add((change.Id, fallback, ex.Message));
                    }
                }

                return applied;
            });

            var errors = new List<string>();
            foreach (var result in results)
            {
                for (var i = 0; i < _monitorBrightnessRows.Count; i++)
                {
                    if (_monitorBrightnessRows[i].Id != result.Id)
                        continue;
                    var row = _monitorBrightnessRows[i].Row;
                    row.Value = result.Percent;
                    _monitorBrightnessRows[i] = (result.Id, row, result.Percent);
                    if (result.Error != null)
                        errors.Add($"{row.Label}: {result.Error}");
                    break;
                }
            }

            if (errors.Count > 0)
            {
                System.Windows.MessageBox.Show(this, string.Join(Environment.NewLine, errors), "Screen brightness",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            if (_mqtt != null)
                _ = _mqtt.RequestBrightnessStatePublishAsync();
        }

        ApplySettingsUiTheme();

        SettingsManager.Save(_settings);
        PlaybackAudio.ApplyPersisted(_settings.AudioOutput);
        ApplyPageZoom(_settings.Kiosk.ZoomPercent);
        ApplyDoNotDisturbIfEnabled();
        AutoStartManager.SetEnabled(_settings.AutoStart.Enabled);
        ApplyLockdownMode();
        UpdateExitButtonVisibility();
        PositionKioskChromeButtons();

        var url = _settings.Kiosk.Url;
        var waitForCamera = KioskUrlNeedsLocalMjpeg(url);
        var webOk = WebView.CoreWebView2 != null || await EnsureWebView2();

        if (webOk)
            UpdateBreakingChangesBanner();

        if (waitForCamera)
            await RestartMqttAsync();
        else
            _ = RestartMqttInBackgroundAsync();

        if (webOk)
            NavigateTo(url);

        ConfigureGestureFallbackOverlay();
        if (webOk)
            await ReinjectScriptAsync();
    }

    private void BackToKioskButton_Click(object sender, RoutedEventArgs e)
    {
        ShowKiosk();
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        if (CheckUpdatesButton == null) return;
        try
        {
            CheckUpdatesButton.IsEnabled = false;
            await AutoUpdateService.TryManualUpdateWithProgressAsync(msg =>
            {
                _ = Dispatcher.BeginInvoke(new Action(() => ShowUpdateStatusPopup(msg)));
            });
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private void ShowUpdateStatusPopup(string message)
    {
        if (UpdateStatusPopup == null || UpdateStatusPopupText == null) return;
        UpdateStatusPopupText.Text = message;
        UpdateStatusPopup.Visibility = Visibility.Visible;
        _updatePopupTimer.Stop();
        _updatePopupTimer.Start();
    }

    private void ApplyFormToSettings()
    {
        var disk = SettingsManager.Load();

        _settings.Kiosk.Url = NormalizeNavigableUrl(UrlBox.Text);
        _settings.Kiosk.DoNotDisturbEnabled = DoNotDisturbToggle.IsChecked == true;
        _settings.Kiosk.IgnoreCertificateErrors = IgnoreCertificateErrorsToggle.IsChecked == true;
        _settings.Kiosk.BetaUpdates = BetaUpdatesToggle.IsChecked == true;
        _settings.Mqtt.Host = MqttHostBox.Text?.Trim() ?? "";
        if (int.TryParse(MqttPortBox.Text, out var port) && port is >= 1 and <= 65535)
            _settings.Mqtt.Port = port;
        _settings.Mqtt.Username = string.IsNullOrWhiteSpace(MqttUsernameBox.Text) ? null : MqttUsernameBox.Text.Trim();
        _settings.Mqtt.Password = string.IsNullOrEmpty(MqttPasswordBox.Text) ? null : MqttPasswordBox.Text;
        _settings.Mqtt.DeviceName = DeviceNameBox.Text?.Trim() ?? "living-room-kiosk";
        _settings.Mqtt.DiscoveryPrefix = string.IsNullOrWhiteSpace(disk.Mqtt.DiscoveryPrefix) ? "homeassistant" : disk.Mqtt.DiscoveryPrefix;
        _settings.AutoStart.Enabled = AutoStartToggle.IsChecked == true;
        _settings.Kiosk.WindowsUpdateRespectActiveHours = WindowsUpdateRespectActiveHoursToggle.IsChecked == true;
        _settings.Kiosk.PinProtectionDisabled = PinProtectionToggle.IsChecked != true;
        if (_settings.Kiosk.PinProtectionDisabled)
        {
            _settings.Kiosk.Pin = null;
            _settings.Kiosk.PinHint = null;
        }
        else
        {
            var pin = SettingsPinBox.Text ?? "";
            _settings.Kiosk.Pin = string.IsNullOrEmpty(pin) ? null : pin;
            _settings.Kiosk.PinHint = string.IsNullOrWhiteSpace(PinHintBox.Text) ? null : PinHintBox.Text.Trim();
        }
        _settings.Kiosk.PinResetQuestion = string.IsNullOrWhiteSpace(PinResetQuestionBox.Text) ? null : PinResetQuestionBox.Text.Trim();
        _settings.Kiosk.PinResetAnswer = string.IsNullOrWhiteSpace(PinResetAnswerBox.Text) ? null : PinResetAnswerBox.Text.Trim();

        _settings.Kiosk.Gestures.SingleTapAction = SelectedTag(GestureSingleTapActionCombo);
        _settings.Kiosk.Gestures.DoubleTapAction = SelectedTag(GestureDoubleTapActionCombo);
        _settings.Kiosk.Gestures.SwipeAction = SelectedTag(GestureSwipeActionCombo);
        _settings.Kiosk.Gestures.TwoFingerSwipeAction = SelectedTag(GestureTwoFingerSwipeActionCombo);
        _settings.Kiosk.Gestures.SwipeHoldAction = SelectedTag(GestureSwipeHoldActionCombo);
        _settings.Kiosk.Gestures.TwoFingerSwipeHoldAction = SelectedTag(GestureTwoFingerSwipeHoldActionCombo);
        _settings.Kiosk.Gestures.PinchAction = SelectedTag(GesturePinchActionCombo);
        _settings.Kiosk.Gestures.ZoomAction = SelectedTag(GestureZoomActionCombo);
        _settings.Kiosk.Gestures.TripleTapAction = SelectedTag(GestureTripleTapActionCombo);
        _settings.Kiosk.Gestures.QuadrupleTapAction = SelectedTag(GestureQuadTapActionCombo);
        _settings.Kiosk.Gestures.QuintupleTapAction = SelectedTag(GestureQuintTapActionCombo);
        _settings.Kiosk.Gestures.SingleTapLocation = SelectedTag(GestureSingleTapLocationCombo, "top-left");
        _settings.Kiosk.Gestures.DoubleTapLocation = SelectedTag(GestureDoubleTapLocationCombo, "top-left");
        _settings.Kiosk.Gestures.TripleTapLocation = SelectedTag(GestureTripleTapLocationCombo, "top-left");
        _settings.Kiosk.Gestures.QuadrupleTapLocation = SelectedTag(GestureQuadTapLocationCombo, "top-left");
        _settings.Kiosk.Gestures.QuintupleTapLocation = SelectedTag(GestureQuintTapLocationCombo, "top-left");
        _settings.Kiosk.ShowSettingsButton = ShowSettingsButtonToggle.IsChecked == true;
        _settings.Kiosk.LockdownEnabled = LockdownEnabledToggle.IsChecked == true;
        _settings.Kiosk.AllowAppsOnTop = AllowAppsOnTopToggle.IsChecked == true;
        _settings.Kiosk.RestrictShortcutKeys = RestrictShortcutKeysToggle.IsChecked == true;
        _settings.Kiosk.CustomButton ??= new CustomButtonConfig();
        _settings.Kiosk.CustomButton.Enabled = CustomButtonEnabledToggle.IsChecked == true;
        _settings.Kiosk.CustomButton.Icon = string.IsNullOrWhiteSpace(CustomButtonIconBox.Text)
            ? MdiIconHelper.DefaultMdiName
            : CustomButtonIconBox.Text.Trim();
        _settings.Kiosk.CustomButton.Action = SelectedTag(CustomButtonActionCombo, "reload");
        _settings.Kiosk.CustomButton.MqttTopic = string.IsNullOrWhiteSpace(CustomButtonMqttTopicBox.Text)
            ? null
            : CustomButtonMqttTopicBox.Text.Trim();
        if (ThemeModeCombo.SelectedItem is ComboBoxItem themeItem && themeItem.Tag is string ut)
            _settings.Kiosk.UiTheme = UiThemeHelper.NormalizeUiTheme(ut);
        if (SwipeDirectionCombo.SelectedItem is System.Windows.Controls.ComboBoxItem swipeItem && swipeItem.Tag is string dir)
            _settings.Kiosk.Gestures.SwipeDirection = dir;
        if (TwoFingerSwipeDirectionCombo.SelectedItem is System.Windows.Controls.ComboBoxItem twoSwipeItem && twoSwipeItem.Tag is string twoDir)
            _settings.Kiosk.Gestures.TwoFingerSwipeDirection = twoDir;
        if (SwipeHoldDirectionCombo.SelectedItem is System.Windows.Controls.ComboBoxItem holdDirItem && holdDirItem.Tag is string holdDir)
            _settings.Kiosk.Gestures.SwipeHoldDirection = holdDir;
        if (TwoFingerSwipeHoldDirectionCombo.SelectedItem is System.Windows.Controls.ComboBoxItem twoHoldItem && twoHoldItem.Tag is string twoHoldDir)
            _settings.Kiosk.Gestures.TwoFingerSwipeHoldDirection = twoHoldDir;
        if (ZoomDirectionCombo.SelectedItem is System.Windows.Controls.ComboBoxItem zoomDirItem && zoomDirItem.Tag is string zoomDir)
            _settings.Kiosk.Gestures.ZoomDirection = zoomDir;
        if (int.TryParse(SwipeHoldMsBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var holdMs))
            _settings.Kiosk.Gestures.SwipeHoldMs = Math.Max(100, holdMs);
        if (int.TryParse(TwoFingerSwipeHoldMsBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var twoHoldMs))
            _settings.Kiosk.Gestures.TwoFingerSwipeHoldMs = Math.Max(100, twoHoldMs);
        _settings.Kiosk.Gestures.SingleTapMqttTopic = string.IsNullOrWhiteSpace(GestureSingleTapMqttTopicBox.Text) ? null : GestureSingleTapMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.DoubleTapMqttTopic = string.IsNullOrWhiteSpace(GestureDoubleTapMqttTopicBox.Text) ? null : GestureDoubleTapMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.SwipeMqttTopic = string.IsNullOrWhiteSpace(GestureSwipeMqttTopicBox.Text) ? null : GestureSwipeMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.TwoFingerSwipeMqttTopic = string.IsNullOrWhiteSpace(GestureTwoFingerSwipeMqttTopicBox.Text) ? null : GestureTwoFingerSwipeMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.SwipeHoldMqttTopic = string.IsNullOrWhiteSpace(GestureSwipeHoldMqttTopicBox.Text) ? null : GestureSwipeHoldMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.TwoFingerSwipeHoldMqttTopic = string.IsNullOrWhiteSpace(GestureTwoFingerSwipeHoldMqttTopicBox.Text) ? null : GestureTwoFingerSwipeHoldMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.PinchMqttTopic = string.IsNullOrWhiteSpace(GesturePinchMqttTopicBox.Text) ? null : GesturePinchMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.ZoomMqttTopic = string.IsNullOrWhiteSpace(GestureZoomMqttTopicBox.Text) ? null : GestureZoomMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.TripleTapMqttTopic = string.IsNullOrWhiteSpace(GestureTripleTapMqttTopicBox.Text) ? null : GestureTripleTapMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.QuadrupleTapMqttTopic = string.IsNullOrWhiteSpace(GestureQuadTapMqttTopicBox.Text) ? null : GestureQuadTapMqttTopicBox.Text.Trim();
        _settings.Kiosk.Gestures.QuintupleTapMqttTopic = string.IsNullOrWhiteSpace(GestureQuintTapMqttTopicBox.Text) ? null : GestureQuintTapMqttTopicBox.Text.Trim();

        _settings.ScreenBrightness.AllowZeroBrightness = AllowZeroBrightnessToggle.IsChecked == true;
        _settings.Kiosk.ZoomPercent = KioskConfig.ClampZoomPercent((int)Math.Round(PageZoomSlider.Value));
        _settings.AudioOutput.VolumePercent = Math.Clamp((int)Math.Round(VolumePercentSlider.Value), 0, 100);
        if (PlaybackDeviceCombo.SelectedItem is ComboBoxItem playItem && playItem.Tag is string devTag)
            _settings.AudioOutput.PlaybackDeviceId = devTag;
        else
            _settings.AudioOutput.PlaybackDeviceId = "";

        _settings.Sensors.Enabled = new List<string>();
        if (SensorReader.HasSystemBattery() && MqttSensorBatteryToggle.IsChecked == true)
            _settings.Sensors.Enabled.Add("battery");
        if (MqttSensorCpuToggle.IsChecked == true) _settings.Sensors.Enabled.Add("cpu");
        if (MqttSensorMemoryToggle.IsChecked == true) _settings.Sensors.Enabled.Add("memory");
        if (SensorReader.HasGpu() && MqttSensorGpuToggle.IsChecked == true)
            _settings.Sensors.Enabled.Add("gpu");
        if (MqttSensorMonitorOnToggle.IsChecked == true) _settings.Sensors.Enabled.Add("monitor_on");
        if (MqttSensorCurrentUrlToggle.IsChecked == true) _settings.Sensors.Enabled.Add("current_url");
        if (MqttSensorIdleToggle.IsChecked == true) _settings.Sensors.Enabled.Add("last_active");
        if (MqttSensorUpdatesPendingToggle.IsChecked == true) _settings.Sensors.Enabled.Add("updates_pending");

        _settings.Commands.Enabled = new List<string>();
        if (MqttCmdShutdownToggle.IsChecked == true) _settings.Commands.Enabled.Add("shutdown");
        if (MqttCmdRestartToggle.IsChecked == true) _settings.Commands.Enabled.Add("restart");
        if (MqttCmdSleepToggle.IsChecked == true) _settings.Commands.Enabled.Add("sleep");
        if (MqttCmdMonSleepToggle.IsChecked == true) _settings.Commands.Enabled.Add("monitorsleep");
        if (MqttCmdMonWakeToggle.IsChecked == true) _settings.Commands.Enabled.Add("monitorwake");
        if (MqttCmdRefreshToggle.IsChecked == true) _settings.Commands.Enabled.Add("refresh");
        if (MqttCmdClearCacheToggle.IsChecked == true) _settings.Commands.Enabled.Add("clearcache");
        if (MqttCmdOpenSettingsToggle.IsChecked == true) _settings.Commands.Enabled.Add("opensettings");
        if (MqttCmdCloseSettingsToggle.IsChecked == true) _settings.Commands.Enabled.Add("closesettings");
        if (MqttCmdWindowsUpdateToggle.IsChecked == true) _settings.Commands.Enabled.Add("windowsupdate");
        if (MqttCmdPowerShellToggle.IsChecked == true) _settings.Commands.Enabled.Add("powershellcommand");
        if (MqttCmdNavigateToggle.IsChecked == true) _settings.Commands.Enabled.Add("nav");
        _settings.Commands.PowerShellCommand = null;
        _settings.Commands.PowerShellCommands = MqttCmdPowerShellToggle.IsChecked == true
            ? ReadPowerShellRowsFromUi()
            : [];
        _settings.Kiosk.EnableMic = EnableMicToggle.IsChecked == true;

        if (_settings.Kiosk.EnableMic && InputDeviceCombo.SelectedItem is ComboBoxItem inputItem && inputItem.Tag is string inputTag)
            _settings.Kiosk.InputDeviceId = inputTag.Length == 0 ? "" : inputTag.Trim();
        else
            _settings.Kiosk.InputDeviceId = "";

        if (!_hasCameraDevice)
        {
            _settings.Kiosk.CameraDeviceId = "";
            _settings.Sensors.CameraStream.Mode = "off";
        }
        else
        {
            if (CameraDeviceCombo.SelectedItem is ComboBoxItem camItem && camItem.Tag is string camTag)
                _settings.Kiosk.CameraDeviceId = camTag.Length == 0 ? "" : camTag.Trim();
            else
                _settings.Kiosk.CameraDeviceId = "";

            var camMode = "off";
            if (CameraStreamModeSelect.SelectedItem is ComboBoxItem modeItem && modeItem.Tag is string modeTag)
                camMode = modeTag.Trim().ToLowerInvariant();
            _settings.Sensors.CameraStream.Mode = camMode == "mjpeg" ? "mjpeg" : "off";
            if (camMode == "mjpeg")
                _settings.Sensors.CameraStream.Fps = Math.Clamp((int)Math.Round(CameraFpsSlider.Value), 1, 15);
            if (CameraMjpegPortBox.TryGetInt(out var camPort) && camPort is >= 1 and <= 65535)
                _settings.Sensors.CameraStream.Port = camPort;
            else
                _settings.Sensors.CameraStream.Port = 8081;
        }
    }

    private void ExitToWindows_Click(object sender, RoutedEventArgs e)
    {
        ApplyFormToSettings();
        SettingsManager.Save(_settings);
        PlaybackAudio.ApplyPersisted(_settings.AudioOutput);
        AutoStartManager.SetEnabled(_settings.AutoStart.Enabled);
        _cameraStream.Dispose();
        _mqtt?.Dispose();
        _mqtt = null;
        System.Windows.Application.Current.Shutdown();
    }

    private async Task StartMqttInBackgroundAsync()
    {
        try { await StartMqttIfConfiguredAsync(); }
        catch { /* MQTT/camera must not fail kiosk start */ }
    }

    private async Task RestartMqttInBackgroundAsync()
    {
        try { await RestartMqttAsync(); }
        catch { /* MQTT/camera must not fail kiosk start */ }
    }

    private async Task RestartMqttAsync()
    {
        if (_mqtt == null)
        {
            await StartMqttIfConfiguredAsync();
            return;
        }

        // Avoid publishing camera frames to a client that is about to disconnect.
        _cameraStream.SetMqttClient(null);
        await _mqtt.DisconnectAsync();
        _mqtt.Dispose();
        _mqtt = null;
        await StartMqttIfConfiguredAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        DisableKioskLockdown();
        _dndManager?.SetEnabled(false);
        _cameraStream.Dispose();
        _mqtt?.Dispose();
        base.OnClosed(e);
    }

    private static void TrySetCoreWebView2BoolSetting(object settings, string propertyName, bool value)
    {
        try
        {
            var property = settings.GetType().GetProperty(propertyName);
            if (property?.CanWrite == true && property.PropertyType == typeof(bool))
                property.SetValue(settings, value);
        }
        catch
        {
            // keep kiosk running even if a specific SDK property is unavailable
        }
    }

    private void ApplyLockdownMode()
    {
        if (_settings.Kiosk.LockdownEnabled)
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            var keepTopmost = !_settings.Kiosk.AllowAppsOnTop;
            ApplyKioskBounds(forceTopmost: keepTopmost);
            // WindowStyle changes can recreate the HWND; apply Z-order now and again after layout.
            ApplyNativeTopmost(keepTopmost);
            ScheduleNativeTopmost(keepTopmost);
            HideTaskbar();
            SyncEdgeGesturesForCurrentHwnd();
            if (_settings.Kiosk.RestrictShortcutKeys)
                InstallKeyboardHook();
            else
                UninstallKeyboardHook();
            InstallForegroundHook();
            return;
        }

        UninstallKeyboardHook();
        UninstallForegroundHook();
        StartMenuGuard.RestoreEdgeGestures();
        ShowTaskbar();
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        ApplyNativeTopmost(false);
        ScheduleNativeTopmost(false);
        WindowState = WindowState.Maximized;
    }

    private void ScheduleNativeTopmost(bool topmost)
    {
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            ApplyNativeTopmost(topmost);
            SyncEdgeGesturesForCurrentHwnd();
        }), DispatcherPriority.Loaded);
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            ApplyNativeTopmost(topmost);
            SyncEdgeGesturesForCurrentHwnd();
        }), DispatcherPriority.ApplicationIdle);
    }

    private void SyncEdgeGesturesForCurrentHwnd()
    {
        if (_isClosing || !_settings.Kiosk.LockdownEnabled)
        {
            StartMenuGuard.RestoreEdgeGestures();
            return;
        }

        StartMenuGuard.SetEdgeGesturesDisabled(new WindowInteropHelper(this).EnsureHandle(), true);
    }

    private void ApplyNativeTopmost(bool topmost)
    {
        try
        {
            Topmost = topmost;
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            if (hwnd == nint.Zero) return;

            // Clear/set WS_EX_TOPMOST explicitly; WPF Topmost alone is not always enough
            // after WindowStyle changes recreate the HWND.
            var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            var wasTopmost = (ex & WS_EX_TOPMOST) != 0;
            var next = topmost ? (ex | WS_EX_TOPMOST) : (ex & ~WS_EX_TOPMOST);
            if (next != ex)
                _ = SetWindowLong(hwnd, GWL_EXSTYLE, next);

            if (topmost)
            {
                _ = SetWindowPos(
                    hwnd,
                    HWND_TOPMOST,
                    0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                return;
            }

            // Leaving the topmost band with HWND_NOTOPMOST also raises the window to the
            // top of the normal Z-order. That fights "allow apps on top", so only use it
            // when we were actually topmost; otherwise keep current Z-order.
            if (wasTopmost)
            {
                _ = SetWindowPos(
                    hwnd,
                    HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            else
            {
                _ = SetWindowPos(
                    hwnd,
                    nint.Zero,
                    0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER | SWP_FRAMECHANGED);
            }
        }
        catch
        {
            // Best-effort native Z-order sync with WPF Topmost.
        }
    }

    private void YieldZOrderToForeground(nint foreignHwnd)
    {
        if (_isClosing || !_settings.Kiosk.LockdownEnabled || !_settings.Kiosk.AllowAppsOnTop)
            return;

        try
        {
            var our = new WindowInteropHelper(this).Handle;
            if (our == nint.Zero) return;

            var fg = foreignHwnd != nint.Zero ? foreignHwnd : GetForegroundWindow();
            if (fg == nint.Zero || IsHwndOursOrOwned(fg)) return;

            // Clear topmost without raising, then sink under every other window so the
            // foreign app can cover a fullscreen borderless kiosk.
            ApplyNativeTopmost(false);
            _ = SetWindowPos(
                our,
                HWND_BOTTOM,
                0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            DemoteChromePopupZOrder();

            // WebView2 / WPF composition can reshuffle once; re-sink after idle.
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosing || !_settings.Kiosk.LockdownEnabled || !_settings.Kiosk.AllowAppsOnTop)
                    return;
                var still = GetForegroundWindow();
                if (still == nint.Zero || IsHwndOursOrOwned(still)) return;
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == nint.Zero) return;
                _ = SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                DemoteChromePopupZOrder();
            }), DispatcherPriority.ApplicationIdle);
        }
        catch
        {
            // Best-effort Z-order yield for allow-apps-on-top.
        }
    }

    private void DemoteChromePopupZOrder()
    {
        // WPF Popup HWNDs are WS_EX_TOPMOST by default and can sit above other apps
        // even after the main window yields.
        foreach (var popup in new[] { SettingsButtonPopup, CustomButtonPopup, BreakingChangesBannerPopup })
        {
            if (popup?.Child is not Visual child) continue;
            if (PresentationSource.FromVisual(child) is not HwndSource source) continue;
            var hwnd = source.Handle;
            if (hwnd == nint.Zero) continue;

            var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            if ((ex & WS_EX_TOPMOST) != 0)
                _ = SetWindowLong(hwnd, GWL_EXSTYLE, ex & ~WS_EX_TOPMOST);

            _ = SetWindowPos(
                hwnd,
                HWND_BOTTOM,
                0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
    }

    private bool IsHwndOursOrOwned(nint hwnd)
    {
        var our = new WindowInteropHelper(this).Handle;
        if (our == nint.Zero || hwnd == nint.Zero) return false;
        if (hwnd == our) return true;

        var root = GetAncestor(hwnd, GA_ROOT);
        if (root == our) return true;

        foreach (Window owned in OwnedWindows)
        {
            var ownedHwnd = new WindowInteropHelper(owned).Handle;
            if (ownedHwnd == nint.Zero) continue;
            if (hwnd == ownedHwnd || root == ownedHwnd) return true;
        }

        return GetWindow(hwnd, GW_OWNER) == our;
    }

    private void InstallForegroundHook()
    {
        if (_foregroundHookHandle != nint.Zero) return;
        _foregroundHookProc = OnForegroundWinEvent;
        _foregroundHookHandle = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            nint.Zero,
            _foregroundHookProc,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    private void UninstallForegroundHook()
    {
        if (_foregroundHookHandle == nint.Zero) return;
        _ = UnhookWinEvent(_foregroundHookHandle);
        _foregroundHookHandle = nint.Zero;
        _foregroundHookProc = null;
    }

    private void OnForegroundWinEvent(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (eventType != EVENT_SYSTEM_FOREGROUND || hwnd == nint.Zero) return;
        try
        {
            var foreign = hwnd;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_isClosing || !_settings.Kiosk.LockdownEnabled) return;
                if (IsHwndOursOrOwned(foreign)) return;
                if (!_settings.Kiosk.AllowAppsOnTop
                    && StartMenuGuard.TryDismissIfStartMenu(foreign))
                {
                    if (!StartMenuGuard.IsStartMenuStillForeground())
                        RestoreFocusAfterStartDismiss();
                    return;
                }
                if (_settings.Kiosk.AllowAppsOnTop)
                    YieldZOrderToForeground(foreign);
            }, DispatcherPriority.Input);
        }
        catch
        {
            // Hook callbacks must never throw.
        }
    }

    private void RestoreFocusAfterStartDismiss()
    {
        try
        {
            Window? target = null;
            foreach (Window owned in OwnedWindows)
            {
                if (!owned.IsVisible) continue;
                if (owned is PinEntryWindow || owned.IsActive)
                {
                    target = owned;
                    break;
                }
                target ??= owned;
            }

            if (target != null)
            {
                target.Activate();
                var ownedHwnd = new WindowInteropHelper(target).Handle;
                StartMenuGuard.ForceForeground(ownedHwnd);
                return;
            }

            Activate();
            var hwnd = new WindowInteropHelper(this).Handle;
            StartMenuGuard.ForceForeground(hwnd);
            if (ShouldForceTopmost())
                ApplyNativeTopmost(true);
        }
        catch
        {
            // Best-effort focus restore after Start/Search dismiss.
        }
    }

    private void DisableKioskLockdown()
    {
        UninstallKeyboardHook();
        UninstallForegroundHook();
        StartMenuGuard.RestoreEdgeGestures();
        ShowTaskbar();
    }

    private void InstallKeyboardHook()
    {
        if (_keyboardHookHandle != nint.Zero) return;
        _keyboardHookProc = KeyboardHookCallback;
        _keyboardHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardHookProc, GetModuleHandle(null), 0);
    }

    private void UninstallKeyboardHook()
    {
        if (_keyboardHookHandle == nint.Zero) return;
        _ = UnhookWindowsHookEx(_keyboardHookHandle);
        _keyboardHookHandle = nint.Zero;
    }

    private void HideTaskbar()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == nint.Zero) return;
        _taskbarHidden = ShowWindow(taskbar, SW_HIDE);
    }

    private void ShowTaskbar()
    {
        RestoreTaskbar();
        _taskbarHidden = false;
    }

    internal static void RestoreTaskbar()
    {
        try
        {
            var taskbar = FindWindow("Shell_TrayWnd", null);
            if (taskbar != nint.Zero)
                _ = ShowWindow(taskbar, SW_SHOW);

            // Multi-monitor secondary taskbars.
            var secondary = FindWindow("Shell_SecondaryTrayWnd", null);
            if (secondary != nint.Zero)
                _ = ShowWindow(secondary, SW_SHOW);
        }
        catch
        {
            // Best-effort; a crash must not leave the shell hidden.
        }
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            var msg = (uint)wParam;
            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP)
            {
                var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                var vk = data.vkCode;
                var isCtrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                var isShiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                var isAltDown = ((data.flags & LLKHF_ALTDOWN) != 0) || ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0);
                if (vk is VK_LWIN or VK_RWIN or VK_APPS
                    || vk is VK_F11 or VK_F12
                    || (vk == VK_ESCAPE && isCtrlDown)
                    || (vk == VK_ESCAPE && isCtrlDown && isShiftDown)
                    || (vk == VK_F4 && isAltDown)
                    || (vk == VK_TAB && isAltDown))
                    return 1;
            }
        }
        return CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
    }

    private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    private const int WH_KEYBOARD_LL = 13;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint LLKHF_ALTDOWN = 0x20;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_APPS = 0x5D;
    private const int VK_MENU = 0x12;
    private const int VK_TAB = 0x09;
    private const int VK_F4 = 0x73;
    private const int VK_F11 = 0x7A;
    private const int VK_F12 = 0x7B;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_CONTROL = 0x11;
    private const int VK_SHIFT = 0x10;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint HWND_NOTOPMOST = new(-2);
    private static readonly nint HWND_BOTTOM = new(1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const uint GW_OWNER = 4;
    private const uint GA_ROOT = 2;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0;
    private const uint WINEVENT_SKIPOWNPROCESS = 2;

    private delegate void WinEventDelegate(
        nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);

    private static int GetWindowLong(nint hWnd, int nIndex) =>
        nint.Size == 8 ? (int)GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static int SetWindowLong(nint hWnd, int nIndex, int dwNewLong) =>
        nint.Size == 8 ? (int)SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    void IKioskHostActions.ReloadWebView()
    {
        Dispatcher.Invoke(() =>
        {
            WebView.CoreWebView2?.Reload();
            UpdateSettingsButtonVisibility();
        });
    }

    async Task IKioskHostActions.ClearBrowsingCacheAsync(CancellationToken cancellationToken)
    {
        await Dispatcher.InvokeAsync(ClearBrowsingCacheUiAsync);
    }

    void IKioskHostActions.OpenSettings()
    {
        Dispatcher.Invoke(OpenSettingsFromMqtt);
    }

    void IKioskHostActions.CloseSettings()
    {
        Dispatcher.Invoke(ShowKiosk);
    }

    void IKioskHostActions.NotifySettingsChangedFromMqtt()
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            _settings = SettingsManager.Load();
            if (SettingsPanel.Visibility == Visibility.Visible)
                PopulateSettingsForm();
            else
                ApplySettingsUiTheme();
            ApplyPageZoom();
            await ReinjectScriptAsync();
        });
    }

    void IKioskHostActions.NotifyBrightnessChangedFromMqtt(string monitorId, int percent)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            for (var i = 0; i < _monitorBrightnessRows.Count; i++)
            {
                var (id, row, loaded) = _monitorBrightnessRows[i];
                if (!string.Equals(id, monitorId, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Keep an unsaved slider edit; Save compares against the new hardware value.
                if ((int)Math.Round(row.Value) == loaded)
                {
                    var shown = Math.Clamp(percent, (int)row.Minimum, 100);
                    row.Value = shown;
                    _monitorBrightnessRows[i] = (id, row, shown);
                }
                else
                {
                    _monitorBrightnessRows[i] = (id, row, percent);
                }

                return;
            }
        });
    }

    async Task IKioskHostActions.NavigateHaPathAsync(string path, CancellationToken cancellationToken)
    {
        await Dispatcher.InvokeAsync(() => NavigateHaPathUiAsync(path, cancellationToken)).Task.Unwrap();
    }

    string? IKioskHostActions.GetCurrentUrl()
    {
        if (!Dispatcher.CheckAccess())
            return Dispatcher.Invoke(((IKioskHostActions)this).GetCurrentUrl);

        var url = WebView.CoreWebView2?.Source;
        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    private async Task NavigateHaPathUiAsync(string path, CancellationToken cancellationToken)
    {
        if (WebView.CoreWebView2 == null && !await EnsureWebView2())
            return;
        await HaNavigation.NavigateHaPathAsync(
            WebView.CoreWebView2,
            _settings.Kiosk.Url ?? "",
            path,
            NavigateTo,
            cancellationToken);
    }

    private async Task ReinjectScriptAsync()
    {
        try
        {
            if (WebView.CoreWebView2 == null) return;
            ConfigureGestureFallbackOverlay();
            await RegisterGestureDocumentCreatedScriptAsync(WebView.CoreWebView2);
            await TryInjectGestureScriptIntoMainAsync();
            CoreWebView2Frame[] snapshot;
            lock (_gestureFramesLock)
                snapshot = _gestureFrames.ToArray();
            foreach (var f in snapshot)
            {
                if (f.IsDestroyed() == 0)
                    await TryInjectGestureScriptIntoFrameAsync(f);
            }
        }
        catch
        {
            // page may block script injection
        }
    }
}
