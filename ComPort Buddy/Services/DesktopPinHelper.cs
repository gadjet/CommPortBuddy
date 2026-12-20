using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ComPortBuddy.Services;

public static class DesktopPinHelper
{
    private const int GWL_EXSTYLE = -20;
    private const int GWLP_HWNDPARENT = -8;

    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private static readonly IntPtr HWND_BOTTOM = new(1);
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    public const int WM_DEVICECHANGE = 0x0219;
    public const int DBT_DEVNODES_CHANGED = 0x0007;
    public const int DBT_DEVICEARRIVAL = 0x8000;
    public const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;

    private const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
    private static readonly Guid GuidDevInterfaceComPort = new("86e0d1e0-8089-11d0-9ce4-08003e301f73");
    private static readonly Guid GuidDevInterfaceUsbDevice = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    public static void HideFromAltTab(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        IntPtr exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle.ToInt64() | WS_EX_TOOLWINDOW));
    }

    public static void ApplyDesktopMode(Window window, bool alwaysOnTop)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        HideFromAltTab(window);

        if (alwaysOnTop)
        {
            // Clear desktop owner and promote to topmost floating overlay
            SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, IntPtr.Zero);
            window.Topmost = true;
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        else
        {
            // Pin to desktop: own to SHELLDLL_DefView so Win+D (Show Desktop) keeps widget visible,
            // and push to bottom of Z-order behind normal application windows.
            window.Topmost = false;
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

            IntPtr desktopView = FindDesktopShellView();
            if (desktopView != IntPtr.Zero)
            {
                SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, desktopView);
            }

            SendToDesktopBottom(window);
        }
    }

    public static void SendToDesktopBottom(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static List<IntPtr> RegisterUsbAndComNotifications(Window window)
    {
        var handles = new List<IntPtr>();
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return handles;

        foreach (var guid in new[] { GuidDevInterfaceComPort, GuidDevInterfaceUsbDevice })
        {
            var dbi = new DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
                dbcc_reserved = 0,
                dbcc_classguid = guid
            };

            IntPtr buffer = Marshal.AllocHGlobal(dbi.dbcc_size);
            try
            {
                Marshal.StructureToPtr(dbi, buffer, fDeleteOld: false);
                IntPtr hNotify = RegisterDeviceNotificationW(hwnd, buffer, 0);
                if (hNotify != IntPtr.Zero)
                    handles.Add(hNotify);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return handles;
    }

    public static void UnregisterNotifications(IEnumerable<IntPtr> handles)
    {
        foreach (var h in handles)
        {
            if (h != IntPtr.Zero)
                UnregisterDeviceNotification(h);
        }
    }

    public static bool ShouldIgnoreMinimize(int msg, IntPtr wParam)
    {
        return msg == WM_SYSCOMMAND && ((int)wParam.ToInt64() & 0xFFF0) == SC_MINIMIZE;
    }

    private static IntPtr FindDesktopShellView()
    {
        IntPtr progman = FindWindowW("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr defView = FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
                return defView;
        }

        IntPtr found = IntPtr.Zero;
        EnumWindows((topHwnd, _) =>
        {
            IntPtr shellView = FindWindowExW(topHwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (shellView != IntPtr.Zero)
            {
                found = shellView;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    #region Win32 Interop

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public int dbcc_size;
        public int dbcc_devicetype;
        public int dbcc_reserved;
        public Guid dbcc_classguid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 255)]
        public string dbcc_name;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterDeviceNotificationW(IntPtr hRecipient, IntPtr NotificationFilter, uint Flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterDeviceNotification(IntPtr Handle);

    #endregion
}
