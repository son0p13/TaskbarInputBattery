using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TaskbarInputBattery.Services;

public sealed class TrayNotificationIcon : IDisposable
{
    private const int WM_USER = 0x0400;
    public const int WM_TRAYCALLBACK = WM_USER + 42;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_WARNING = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    private readonly IntPtr _hwnd;
    private readonly Action _onLeftClick;
    private readonly Action _onRightClick;
    private readonly uint _wmTaskbarCreated;
    private IntPtr _hIcon;
    private bool _added;
    private string _lastTooltip = "Taskbar Input Battery";

    public TrayNotificationIcon(Window ownerWindow, Action onLeftClick, Action onRightClick)
    {
        _hwnd = new WindowInteropHelper(ownerWindow).Handle;
        _onLeftClick = onLeftClick;
        _onRightClick = onRightClick;
        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
        {
            _hIcon = ExtractIconW(IntPtr.Zero, exePath, 0);
        }

        AddOrRestoreIcon();
    }

    public void AddOrRestoreIcon()
    {
        if (_hwnd == IntPtr.Zero) return;

        var data = CreateBaseData();
        data.uFlags = NIF_MESSAGE | NIF_TIP | (_hIcon != IntPtr.Zero ? NIF_ICON : 0);
        data.szTip = Truncate(_lastTooltip, 127);

        if (Shell_NotifyIconW(NIM_ADD, ref data))
        {
            _added = true;
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        _lastTooltip = tooltip;
        if (!_added || _hwnd == IntPtr.Zero) return;

        var data = CreateBaseData();
        data.uFlags = NIF_TIP | (_hIcon != IntPtr.Zero ? NIF_ICON : 0);
        data.szTip = Truncate(tooltip, 127);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void ShowLowBatteryWarning(string title, string message)
    {
        if (!_added || _hwnd == IntPtr.Zero) return;

        var data = CreateBaseData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(message, 255);
        data.dwInfoFlags = NIIF_WARNING;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void ProcessWindowMessage(int msg, IntPtr lParam)
    {
        if (_wmTaskbarCreated != 0 && (uint)msg == _wmTaskbarCreated)
        {
            _added = false;
            AddOrRestoreIcon();
            return;
        }

        if (msg != WM_TRAYCALLBACK)
            return;

        int eventCode = (int)(lParam.ToInt64() & 0xFFFF);
        if (eventCode == WM_LBUTTONUP)
        {
            _onLeftClick();
        }
        else if (eventCode is WM_RBUTTONUP or WM_CONTEXTMENU)
        {
            _onRightClick();
        }
    }

    private NOTIFYICONDATAW CreateBaseData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        uCallbackMessage = WM_TRAYCALLBACK,
        hIcon = _hIcon,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private static string Truncate(string value, int maxChars) =>
        value.Length <= maxChars ? value : value[..maxChars];

    public void Dispose()
    {
        if (_added && _hwnd != IntPtr.Zero)
        {
            var data = CreateBaseData();
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _added = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }
}
