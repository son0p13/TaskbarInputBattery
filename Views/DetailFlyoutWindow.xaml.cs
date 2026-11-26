using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TaskbarInputBattery.Models;
using TaskbarInputBattery.Services;

namespace TaskbarInputBattery.Views;

public partial class DetailFlyoutWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Action _onRefreshRequested;
    private readonly Action _onSettingsChanged;
    private readonly Action _onQuitRequested;
    private bool _suppressEvents;

    public DetailFlyoutWindow(
        AppSettings settings,
        Action onRefreshRequested,
        Action onSettingsChanged,
        Action onQuitRequested)
    {
        InitializeComponent();
        _settings = settings;
        _onRefreshRequested = onRefreshRequested;
        _onSettingsChanged = onSettingsChanged;
        _onQuitRequested = onQuitRequested;
    }

    public void BindSnapshot(ScanSnapshot snapshot)
    {
        _suppressEvents = true;
        ChkHideWired.IsChecked = _settings.HideWiredUsbDevices;
        ChkStartup.IsChecked = StartupManager.IsStartupEnabled();
        BtnResetOffset.Content = $"{_settings.HorizontalOffsetPx}px";
        TxtUpdated.Text = $"Updated {snapshot.Timestamp:HH:mm:ss}";
        _suppressEvents = false;

        DevicesPanel.Children.Clear();

        if (snapshot.AllDetected.Count == 0)
        {
            DevicesPanel.Children.Add(new TextBlock
            {
                Text = "No external keyboard or mouse detected.",
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(160, 160, 160)),
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 4)
            });
            return;
        }

        foreach (var dev in snapshot.AllDetected)
        {
            DevicesPanel.Children.Add(BuildDeviceCard(dev));
        }
    }

    private static UIElement BuildDeviceCard(InputDeviceReading dev)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftStack = new StackPanel();
        string kindTag = dev.Category == InputCategory.Keyboard ? "⌨ Keyboard" : "🖱 Mouse";
        leftStack.Children.Add(new TextBlock
        {
            Text = dev.Name,
            Foreground = new SolidColorBrush(dev.IsConnected
                ? System.Windows.Media.Color.FromRgb(245, 245, 245)
                : System.Windows.Media.Color.FromRgb(145, 145, 145)),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        string subText = dev.IsConnected
            ? $"{kindTag} • {dev.Transport}"
            : $"{kindTag} • {dev.Transport} (Offline — cached)";

        leftStack.Children.Add(new TextBlock
        {
            Text = subText,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(160, 160, 160)),
            FontSize = 10.5
        });

        string rightLabel;
        System.Windows.Media.Color badgeColor;
        if (!dev.IsConnected)
        {
            rightLabel = dev.BatteryPercent.HasValue ? $"{dev.BatteryPercent}% (last)" : "Offline";
            badgeColor = System.Windows.Media.Color.FromRgb(130, 130, 130);
        }
        else if (dev.BatteryPercent.HasValue)
        {
            rightLabel = dev.IsCharging ? $"⚡ {dev.BatteryPercent}%" : $"{dev.BatteryPercent}%";
            badgeColor = dev.IsCharging
                ? System.Windows.Media.Color.FromRgb(76, 194, 255)
                : dev.BatteryPercent.Value <= 15
                    ? System.Windows.Media.Color.FromRgb(255, 107, 107)
                    : dev.BatteryPercent.Value <= 30
                        ? System.Windows.Media.Color.FromRgb(252, 225, 0)
                        : System.Windows.Media.Color.FromRgb(108, 203, 95);
        }
        else
        {
            rightLabel = "USB Power";
            badgeColor = System.Windows.Media.Color.FromRgb(180, 180, 180);
        }

        var rightText = new TextBlock
        {
            Text = rightLabel,
            Foreground = new SolidColorBrush(badgeColor),
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };

        Grid.SetColumn(leftStack, 0);
        Grid.SetColumn(rightText, 1);
        grid.Children.Add(leftStack);
        grid.Children.Add(rightText);
        card.Child = grid;
        return card;
    }

    public void ShowAboveWidget(NativeMethods.RECT widgetRectPx, double dpiScale)
    {
        Show();
        UpdateLayout();

        double widthDip = ActualWidth > 0 ? ActualWidth : Width;
        double heightDip = ActualHeight > 0 ? ActualHeight : 240;

        double widgetCenterDipX = (widgetRectPx.Left + widgetRectPx.Width / 2.0) / dpiScale;
        double widgetTopDipY = widgetRectPx.Top / dpiScale;

        double targetLeft = widgetCenterDipX - (widthDip / 2.0);
        double screenRight = SystemParameters.WorkArea.Right;
        if (targetLeft + widthDip > screenRight - 6)
            targetLeft = screenRight - widthDip - 6;
        if (targetLeft < 6)
            targetLeft = 6;

        Left = targetLeft;
        Top = Math.Max(8, widgetTopDipY - heightDip - 4);
        Activate();
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        Hide();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => _onRefreshRequested();

    private void BtnNudgeLeft_Click(object sender, RoutedEventArgs e)
    {
        _settings.HorizontalOffsetPx -= 6;
        _settings.Save();
        BtnResetOffset.Content = $"{_settings.HorizontalOffsetPx}px";
        _onSettingsChanged();
    }

    private void BtnNudgeRight_Click(object sender, RoutedEventArgs e)
    {
        _settings.HorizontalOffsetPx += 6;
        _settings.Save();
        BtnResetOffset.Content = $"{_settings.HorizontalOffsetPx}px";
        _onSettingsChanged();
    }

    private void BtnResetOffset_Click(object sender, RoutedEventArgs e)
    {
        _settings.HorizontalOffsetPx = 0;
        _settings.Save();
        BtnResetOffset.Content = "0px";
        _onSettingsChanged();
    }

    private void ChkHideWired_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _settings.HideWiredUsbDevices = ChkHideWired.IsChecked == true;
        _settings.Save();
        _onRefreshRequested();
    }

    private void ChkStartup_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        StartupManager.SetStartupEnabled(ChkStartup.IsChecked == true);
    }

    private void BtnQuit_Click(object sender, RoutedEventArgs e) => _onQuitRequested();
}
