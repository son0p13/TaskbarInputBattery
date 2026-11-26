using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TaskbarInputBattery.Models;
using TaskbarInputBattery.Services;

namespace TaskbarInputBattery.Views;

public partial class TaskbarWidgetWindow : Window
{
    private const int WM_DEVICECHANGE = 0x0219;

    private readonly AppSettings _settings;
    private readonly DeviceBatteryScanner _scanner = new();
    private readonly TaskbarAnchorService _anchor = new();
    private readonly DispatcherTimer _anchorTimer;
    private readonly DispatcherTimer _batteryTimer;
    private readonly DispatcherTimer _deviceChangeDebounceTimer;
    private readonly HashSet<string> _notifiedLowBatteryDevices = new(StringComparer.OrdinalIgnoreCase);

    private TrayNotificationIcon? _trayIcon;
    private ScanSnapshot _latestSnapshot = new();
    private NativeMethods.RECT _lastAnchoredRectPx;
    private DetailFlyoutWindow? _flyout;
    private bool _isScanning;
    private bool _isLightTheme;

    public TaskbarWidgetWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;

        // Reposition smoothly every 250ms to track tray icon expansions, fullscreen games, and DPI changes
        _anchorTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _anchorTimer.Tick += (_, _) => RefreshAnchorAndTheme();

        // Poll hardware battery every N seconds on a background thread
        _batteryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.RefreshIntervalSeconds, 5, 120))
        };
        _batteryTimer.Tick += async (_, _) => await TriggerScanAsync();

        // Debounce plug/unplug WM_DEVICECHANGE bursts (e.g., composite USB or BLE reconnect)
        _deviceChangeDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        _deviceChangeDebounceTimer.Tick += async (_, _) =>
        {
            _deviceChangeDebounceTimer.Stop();
            await TriggerScanAsync();
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _anchor.ApplyToolWindowStyles(this);

        if (PresentationSource.FromVisual(this) is HwndSource hwndSource)
        {
            hwndSource.AddHook(WndProc);
        }

        _trayIcon = new TrayNotificationIcon(
            ownerWindow: this,
            onLeftClick: ToggleFlyout,
            onRightClick: OpenContextMenuFromTray);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE)
        {
            _deviceChangeDebounceTimer.Stop();
            _deviceChangeDebounceTimer.Start();
        }
        else
        {
            _trayIcon?.ProcessWindowMessage(msg, lParam);
        }
        return IntPtr.Zero;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyThemePalette(_anchor.IsSystemLightTheme());
        await TriggerScanAsync();
        RefreshAnchorAndTheme();
        _anchorTimer.Start();
        _batteryTimer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _anchorTimer.Stop();
        _batteryTimer.Stop();
        _deviceChangeDebounceTimer.Stop();
        _trayIcon?.Dispose();
    }

    private async Task TriggerScanAsync()
    {
        if (_isScanning) return;
        _isScanning = true;

        try
        {
            bool hideWired = _settings.HideWiredUsbDevices;
            var snapshot = await Task.Run(() => _scanner.Scan(hideWired));
            _latestSnapshot = snapshot;
            ApplySnapshotToUi(snapshot);
            CheckLowBatteryNotifications(snapshot);
            _flyout?.BindSnapshot(snapshot);
            UpdateLayout();
            RefreshAnchorAndTheme();
        }
        finally
        {
            _isScanning = false;
        }
    }

    private void CheckLowBatteryNotifications(ScanSnapshot snapshot)
    {
        foreach (var dev in new[] { snapshot.Keyboard, snapshot.Mouse })
        {
            if (dev is null || !dev.IsConnected || !dev.BatteryPercent.HasValue)
                continue;

            int pct = dev.BatteryPercent.Value;
            if (dev.IsCharging || pct > 20)
            {
                _notifiedLowBatteryDevices.Remove(dev.DeviceKey);
                continue;
            }

            if (pct <= 15 && _notifiedLowBatteryDevices.Add(dev.DeviceKey))
            {
                _trayIcon?.ShowLowBatteryWarning(
                    "Low Input Battery",
                    $"{dev.Name} is down to {pct}% ({dev.Transport}).");
            }
        }
    }

    private void RefreshAnchorAndTheme()
    {
        bool light = _anchor.IsSystemLightTheme();
        if (light != _isLightTheme)
        {
            _isLightTheme = light;
            ApplyThemePalette(light);
        }

        _anchor.UpdateWidgetPosition(this, _settings.HorizontalOffsetPx, out _lastAnchoredRectPx);
    }

    private void ApplyThemePalette(bool lightTheme)
    {
        var fg = lightTheme
            ? Color.FromRgb(24, 24, 24)
            : Color.FromRgb(242, 242, 242);

        var fgBrush = new SolidColorBrush(fg);
        KbIconPath.Fill = fgBrush;
        MouseIconPath.Fill = fgBrush;
        KbPercentText.Foreground = fgBrush;
        MousePercentText.Foreground = fgBrush;

        SlotDivider.Fill = lightTheme
            ? new SolidColorBrush(Color.FromArgb(0x28, 0x00, 0x00, 0x00))
            : new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    }

    private void ApplySnapshotToUi(ScanSnapshot snapshot)
    {
        bool showKb = snapshot.Keyboard is not null || snapshot.Mouse is null;
        bool showMouse = snapshot.Mouse is not null || snapshot.Keyboard is null;

        KeyboardSlot.Visibility = showKb ? Visibility.Visible : Visibility.Collapsed;
        MouseSlot.Visibility = showMouse ? Visibility.Visible : Visibility.Collapsed;
        SlotDivider.Visibility = (showKb && showMouse) ? Visibility.Visible : Visibility.Collapsed;
        KeyboardSlot.Margin = (showKb && showMouse) ? new Thickness(0, 0, 9, 0) : new Thickness(0);

        BindSlot(snapshot.Keyboard, KbPercentText, KbBolt, KbBarFill);
        BindSlot(snapshot.Mouse, MousePercentText, MouseBolt, MouseBarFill);

        string kbTip = FormatTooltipLine("KB", snapshot.Keyboard);
        string mouseTip = FormatTooltipLine("Mouse", snapshot.Mouse);
        HoverPill.ToolTip = $"{kbTip}\n{mouseTip}\nClick for details • Right-click for options";
        _trayIcon?.UpdateTooltip($"{kbTip} | {mouseTip}");
    }

    private static string FormatTooltipLine(string label, InputDeviceReading? dev)
    {
        if (dev is null)
            return $"{label}: None";
        if (dev.BatteryPercent.HasValue)
        {
            string chg = dev.IsCharging ? " ⚡" : "";
            return $"{label}: {dev.Name} ({dev.BatteryPercent}%{chg})";
        }
        return $"{label}: {dev.Name} (USB)";
    }

    private void BindSlot(
        InputDeviceReading? reading,
        System.Windows.Controls.TextBlock textBlock,
        System.Windows.Controls.TextBlock boltBlock,
        System.Windows.Controls.Border barFill)
    {
        if (reading is null)
        {
            textBlock.Text = "--";
            boltBlock.Visibility = Visibility.Collapsed;
            barFill.Width = 0;
            return;
        }

        textBlock.Text = reading.ShortDisplayText;
        boltBlock.Visibility = reading.IsCharging ? Visibility.Visible : Visibility.Collapsed;

        if (reading.BatteryPercent.HasValue)
        {
            int pct = Math.Clamp(reading.BatteryPercent.Value, 0, 100);
            barFill.Width = Math.Max(3.0, Math.Round(26.0 * pct / 100.0, 1));
            barFill.Background = new SolidColorBrush(GetBatteryFillColor(pct, reading.IsCharging));
        }
        else
        {
            barFill.Width = 26.0;
            barFill.Background = new SolidColorBrush(Color.FromRgb(120, 150, 175));
        }
    }

    private static Color GetBatteryFillColor(int pct, bool charging)
    {
        if (charging)
            return Color.FromRgb(76, 194, 255);
        if (pct <= 15)
            return Color.FromRgb(255, 95, 95);
        if (pct <= 30)
            return Color.FromRgb(247, 185, 0);
        return Color.FromRgb(108, 203, 95);
    }

    private void OpenContextMenuFromTray()
    {
        if (ContextMenu is null) return;
        MenuStartup.IsChecked = StartupManager.IsStartupEnabled();
        ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        ContextMenu.IsOpen = true;
    }

    private void ToggleFlyout()
    {
        if (_flyout is not null && _flyout.IsVisible)
        {
            _flyout.Hide();
            return;
        }

        _flyout ??= new DetailFlyoutWindow(
            _settings,
            onRefreshRequested: () => _ = TriggerScanAsync(),
            onSettingsChanged: RefreshAnchorAndTheme,
            onQuitRequested: () => Application.Current.Shutdown());

        _flyout.BindSnapshot(_latestSnapshot);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        double dpiScale = TaskbarAnchorService.GetDpiScale(hwnd);

        var rect = _lastAnchoredRectPx;
        if (rect.Width <= 0)
        {
            rect = new NativeMethods.RECT
            {
                Left = (int)((SystemParameters.WorkArea.Right - 180) * dpiScale),
                Top = (int)(SystemParameters.WorkArea.Bottom * dpiScale),
                Right = (int)((SystemParameters.WorkArea.Right - 40) * dpiScale),
                Bottom = (int)((SystemParameters.WorkArea.Bottom + 38) * dpiScale)
            };
        }

        _flyout.ShowAboveWidget(rect, dpiScale);
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        ToggleFlyout();
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        HoverPill.Background = _isLightTheme
            ? new SolidColorBrush(Color.FromArgb(0x14, 0x00, 0x00, 0x00))
            : new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        HoverPill.Background = new SolidColorBrush(Color.FromArgb(0x01, 0x00, 0x00, 0x00));
    }

    protected override void OnContextMenuOpening(System.Windows.Controls.ContextMenuEventArgs e)
    {
        MenuStartup.IsChecked = StartupManager.IsStartupEnabled();
        base.OnContextMenuOpening(e);
    }

    private void MenuDetails_Click(object sender, RoutedEventArgs e) => ToggleFlyout();

    private void MenuRefresh_Click(object sender, RoutedEventArgs e) => _ = TriggerScanAsync();

    private void MenuNudgeLeft_Click(object sender, RoutedEventArgs e)
    {
        _settings.HorizontalOffsetPx -= 6;
        _settings.Save();
        RefreshAnchorAndTheme();
    }

    private void MenuNudgeRight_Click(object sender, RoutedEventArgs e)
    {
        _settings.HorizontalOffsetPx += 6;
        _settings.Save();
        RefreshAnchorAndTheme();
    }

    private void MenuResetOffset_Click(object sender, RoutedEventArgs e)
    {
        _settings.HorizontalOffsetPx = 0;
        _settings.Save();
        RefreshAnchorAndTheme();
    }

    private void MenuStartup_Click(object sender, RoutedEventArgs e)
    {
        StartupManager.SetStartupEnabled(MenuStartup.IsChecked);
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        Application.Current.Shutdown();
    }
}
