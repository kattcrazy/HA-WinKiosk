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
    private const uint GA_ROOT = 2;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_ESCAPE = 0x1B;
    private const string CoreWindowClass = "Windows.UI.Core.CoreWindow";

    private static nint _edgeGestureHwnd;

    internal static bool IsStartMenuWindow(string? processName, string? windowTitle = null, string? className = null)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        if (StartMenuProcesses.Any(name => processName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (!processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(windowTitle?.Trim(), "Start", StringComparison.OrdinalIgnoreCase))
            return true;
        return string.Equals(className, CoreWindowClass, StringComparison.OrdinalIgnoreCase)
            && string.Equals(windowTitle?.Trim(), "Start", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SetEdgeGesturesDisabled(nint hwnd, bool disabled)
    {
        if (hwnd == nint.Zero) return false;
        if (disabled && _edgeGestureHwnd != nint.Zero && _edgeGestureHwnd != hwnd)
            _ = SetEdgeGesturesDisabled(_edgeGestureHwnd, false);

        var iid = IidPropertyStore;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == null)
            return false;
        try
        {
            var key = EdgeGestureDisableTouchWhenFullscreen;
            var value = new PropVariant { vt = VT_BOOL, boolVal = disabled ? (short)-1 : (short)0 };
            var ok = store.SetValue(ref key, ref value) >= 0 && store.Commit() >= 0;
            if (ok)
                _edgeGestureHwnd = disabled ? hwnd : (_edgeGestureHwnd == hwnd ? nint.Zero : _edgeGestureHwnd);
            return ok;
        }
        catch { return false; }
        finally { _ = Marshal.ReleaseComObject(store); }
    }

    internal static void RestoreEdgeGestures()
    {
        var hwnd = _edgeGestureHwnd;
        if (hwnd == nint.Zero) return;
        if (!IsWindow(hwnd) || SetEdgeGesturesDisabled(hwnd, false))
            _edgeGestureHwnd = nint.Zero;
    }

    internal static bool TryDismissIfStartMenu(nint hwnd)
    {
        if (!TryGetStartMenuTarget(hwnd, out var target)) return false;

        var foreground = GetForegroundWindow();
        if (foreground != target && foreground != hwnd)
            return true;

        if (!IsStartMenuHwnd(foreground))
            return true;

        SendEscape();
        return true;
    }

    internal static bool IsStartMenuStillForeground()
    {
        var foreground = GetForegroundWindow();
        return foreground != nint.Zero && IsStartMenuHwnd(foreground);
    }

    internal static void ForceForeground(nint hwnd)
    {
        if (hwnd == nint.Zero) return;
        var foreground = GetForegroundWindow();
        var thisThread = GetCurrentThreadId();
        var foregroundThread = foreground != nint.Zero
            ? GetWindowThreadProcessId(foreground, out _)
            : 0;
        var attached = foregroundThread != 0
            && foregroundThread != thisThread
            && AttachThreadInput(thisThread, foregroundThread, true);
        try
        {
            _ = ShowWindow(hwnd, 5);
            _ = BringWindowToTop(hwnd);
            _ = SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
                _ = AttachThreadInput(thisThread, foregroundThread, false);
        }
    }

    private static bool TryGetStartMenuTarget(nint hwnd, out nint target)
    {
        target = nint.Zero;
        if (hwnd == nint.Zero) return false;
        if (!IsStartMenuHwnd(hwnd)) return false;
        var root = GetAncestor(hwnd, GA_ROOT);
        target = root != nint.Zero ? root : hwnd;
        return true;
    }

    private static bool IsStartMenuHwnd(nint hwnd)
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
        var className = processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
            ? ReadClassName(hwnd)
            : null;
        return IsStartMenuWindow(processName, title, className);
    }

    private static void SendEscape()
    {
        var inputs = new INPUT[2];
        inputs[0].type = INPUT_KEYBOARD;
        inputs[0].U.ki.wVk = VK_ESCAPE;
        inputs[1].type = INPUT_KEYBOARD;
        inputs[1].U.ki.wVk = VK_ESCAPE;
        inputs[1].U.ki.dwFlags = KEYEVENTF_KEYUP;
        _ = SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        var sb = new StringBuilder(64);
        return GetWindowText(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
    }

    private static string ReadClassName(nint hwnd)
    {
        var sb = new StringBuilder(64);
        return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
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
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hWnd, uint gaFlags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hWnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
