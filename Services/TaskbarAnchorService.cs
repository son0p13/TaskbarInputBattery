using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using Microsoft.Win32;
using static TaskbarInputBattery.Services.NativeMethods;

namespace TaskbarInputBattery.Services;

public sealed class TaskbarAnchorService
{
    private int _cachedTrayNotifyWidth = -1;
    private int? _cachedChevronOffsetFromTrayNotifyLeft;
    private DateTime _lastUiaProbe = DateTime.MinValue;

    public bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("SystemUsesLightTheme");
            if (val is int intVal)
                return intVal != 0;
        }
        catch
        {
            // Default to dark taskbar (Windows 11 default)
        }
        return false;
    }

    public void ApplyToolWindowStyles(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
    }

    /// <summary>
    /// Computes the exact pixel position immediately to the left of the Windows 11 taskbar
    /// hidden-icons arrow (chevron) button and positions the widget window there.
    /// Returns false if the taskbar is absent or covered by a fullscreen app.
    /// </summary>
    public bool UpdateWidgetPosition(Window widgetWindow, int userHorizontalOffsetPx, out RECT anchoredRectPx)
    {
        anchoredRectPx = default;
        IntPtr hwndWidget = new WindowInteropHelper(widgetWindow).Handle;
        if (hwndWidget == IntPtr.Zero)
            return false;

        IntPtr hTray = FindWindow("Shell_TrayWnd", null);
        if (hTray == IntPtr.Zero || !IsWindowVisible(hTray) || !GetWindowRect(hTray, out RECT rcTray))
            return false;

        if (rcTray.Width <= 0 || rcTray.Height <= 0)
            return false;

        // Hide when a fullscreen application covers the taskbar's monitor
        if (IsFullscreenAppCoveringTaskbar(hTray, hwndWidget, rcTray))
        {
            SetWindowPos(hwndWidget, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_HIDEWINDOW);
            return false;
        }

        // Hide if taskbar is auto-hidden and currently slid off-screen
        IntPtr hMon = MonitorFromWindow(hTray, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
        {
            if (rcTray.Top >= mi.rcMonitor.Bottom - 4)
            {
                SetWindowPos(hwndWidget, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_HIDEWINDOW);
                return false;
            }
        }

        // Locate TrayNotifyWnd (starts right at the Windows 11 '^' overflow arrow button)
        IntPtr hNotify = FindWindowEx(hTray, IntPtr.Zero, "TrayNotifyWnd", null);
        int anchorRightEdgePx;
        if (hNotify != IntPtr.Zero && GetWindowRect(hNotify, out RECT rcNotify) && rcNotify.Width > 0)
        {
            int chevronLeft = ResolveChevronLeftEdge(hTray, rcNotify);
            anchorRightEdgePx = chevronLeft;
        }
        else
        {
            anchorRightEdgePx = rcTray.Right - 160;
        }

        double dpiScale = GetDpiScale(hwndWidget);
        int widgetWidthPx = Math.Max(40, (int)Math.Ceiling(widgetWindow.ActualWidth * dpiScale));
        int widgetHeightPx = Math.Max(24, (int)Math.Ceiling(widgetWindow.ActualHeight * dpiScale));

        // 4px gap directly to the left of the '^' arrow button, plus user manual offset
        int targetX = anchorRightEdgePx - widgetWidthPx - (int)Math.Round(4 * dpiScale) + userHorizontalOffsetPx;
        int targetY = rcTray.Top + (rcTray.Height - widgetHeightPx) / 2;

        anchoredRectPx = new RECT
        {
            Left = targetX,
            Top = targetY,
            Right = targetX + widgetWidthPx,
            Bottom = targetY + widgetHeightPx
        };

        SetWindowPos(
            hwndWidget,
            HWND_TOPMOST,
            targetX,
            targetY,
            widgetWidthPx,
            widgetHeightPx,
            SWP_NOACTIVATE | SWP_SHOWWINDOW);

        return true;
    }

    private int ResolveChevronLeftEdge(IntPtr hTray, RECT rcNotify)
    {
        // Re-query UIAutomation only when TrayNotifyWnd width changes or every 15s
        if (_cachedTrayNotifyWidth == rcNotify.Width &&
            _cachedChevronOffsetFromTrayNotifyLeft.HasValue &&
            (DateTime.UtcNow - _lastUiaProbe).TotalSeconds < 15)
        {
            return rcNotify.Left + _cachedChevronOffsetFromTrayNotifyLeft.Value;
        }

        _cachedTrayNotifyWidth = rcNotify.Width;
        _lastUiaProbe = DateTime.UtcNow;

        try
        {
            var trayElement = AutomationElement.FromHandle(hTray);
            if (trayElement is not null)
            {
                var buttons = trayElement.FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));

                foreach (AutomationElement btn in buttons)
                {
                    string autoId = btn.Current.AutomationId ?? string.Empty;
                    string name = btn.Current.Name ?? string.Empty;

                    // Windows 11 overflow chevron button uses SystemTrayIcon / Overflow / "Show hidden icons"
                    bool isOverflowArrow =
                        name.Contains("hidden icon", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("overflow", StringComparison.OrdinalIgnoreCase) ||
                        autoId.Contains("Overflow", StringComparison.OrdinalIgnoreCase);

                    if (isOverflowArrow)
                    {
                        var r = btn.Current.BoundingRectangle;
                        if (!r.IsEmpty && r.Width > 0 && r.Left >= rcNotify.Left - 48 && r.Left <= rcNotify.Right)
                        {
                            _cachedChevronOffsetFromTrayNotifyLeft = (int)Math.Round(r.Left) - rcNotify.Left;
                            return (int)Math.Round(r.Left);
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall back cleanly to TrayNotifyWnd.Left (which starts at the '^' button in Win11)
        }

        _cachedChevronOffsetFromTrayNotifyLeft = 0;
        return rcNotify.Left;
    }

    private static bool IsFullscreenAppCoveringTaskbar(IntPtr hTray, IntPtr hwndWidget, RECT rcTray)
    {
        IntPtr hFg = GetForegroundWindow();
        if (hFg == IntPtr.Zero || hFg == hTray || hFg == hwndWidget)
            return false;

        var clsSb = new StringBuilder(128);
        GetClassName(hFg, clsSb, clsSb.Capacity);
        string cls = clsSb.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow")
            return false;

        if (!GetWindowRect(hFg, out RECT rcFg))
            return false;

        IntPtr hMonTray = MonitorFromWindow(hTray, MONITOR_DEFAULTTONEAREST);
        IntPtr hMonFg = MonitorFromWindow(hFg, MONITOR_DEFAULTTONEAREST);
        if (hMonTray == IntPtr.Zero || hMonTray != hMonFg)
            return false;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMonTray, ref mi))
            return false;

        return rcFg.Left <= mi.rcMonitor.Left &&
               rcFg.Top <= mi.rcMonitor.Top &&
               rcFg.Right >= mi.rcMonitor.Right &&
               rcFg.Bottom >= mi.rcMonitor.Bottom &&
               rcTray.Bottom <= rcFg.Bottom;
    }

    public static double GetDpiScale(IntPtr hwnd)
    {
        uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96;
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }
}
