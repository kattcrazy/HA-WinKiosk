using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace HAWinKiosk;

internal static class StartMenuGuard
{
    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PropertyKey EdgeGestureDisableTouchWhenFullscreen =
        new(new Guid("32CE38B2-2C9A-41B1-9BC5-B3784394AA44"), 2);
    private static readonly string[] StartMenuProcesses =
        ["StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI"];

    private const ushort VT_BOOL = 11;
    private const byte VK_ESCAPE = 0x1B;
    private const int VK_CONTROL = 0x11;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    internal static bool IsStartMenuWindow(string? processName, string? windowTitle = null)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        if (StartMenuProcesses.Any(name => processName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return true;
        return processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
            && string.Equals(windowTitle?.Trim(), "Start", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SetEdgeGesturesDisabled(nint hwnd, bool disabled)
    {
        if (hwnd == nint.Zero) return false;
        var iid = IidPropertyStore;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == null)
            return false;
        try
        {
            var key = EdgeGestureDisableTouchWhenFullscreen;
            var value = new PropVariant { vt = VT_BOOL, boolVal = disabled ? (short)-1 : (short)0 };
            return store.SetValue(ref key, ref value) >= 0 && store.Commit() >= 0;
        }
        catch { return false; }
        finally { _ = Marshal.ReleaseComObject(store); }
    }

    internal static bool TryDismissIfStartMenu(nint hwnd, nint kioskHwnd, bool restoreForeground)
    {
        if (hwnd == nint.Zero) return false;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

        string processName;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            processName = proc.ProcessName;
        }
        catch { return false; }

        var title = processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
            ? ReadWindowTitle(hwnd)
            : null;
        if (!IsStartMenuWindow(processName, title)) return false;

        if (GetForegroundWindow() == hwnd)
        {
            if ((GetAsyncKeyState(VK_CONTROL) & 0x8000) == 0)
            {
                keybd_event(VK_ESCAPE, 0, 0, nint.Zero);
                keybd_event(VK_ESCAPE, 0, KEYEVENTF_KEYUP, nint.Zero);
            }
            if (restoreForeground && kioskHwnd != nint.Zero && GetForegroundWindow() == hwnd)
                _ = SetForegroundWindow(kioskHwnd);
        }
        return true;
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        var sb = new StringBuilder(64);
        return GetWindowText(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly struct PropertyKey(Guid formatId, uint propertyId)
    {
        public readonly Guid fmtid = formatId;
        public readonly uint pid = propertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public short boolVal;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant pv);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd, ref Guid iid, out IPropertyStore? propertyStore);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nint dwExtraInfo);
}
