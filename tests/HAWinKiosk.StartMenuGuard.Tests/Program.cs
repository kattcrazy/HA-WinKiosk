// Dependency-free tests: dotnet run --project tests/HAWinKiosk.StartMenuGuard.Tests
using System.Runtime.InteropServices;
using HAWinKiosk;

static void Equal<T>(T expected, T actual, string name)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{name}: expected {expected}, got {actual}");
    Console.WriteLine($"PASS {name}");
}

Equal(true, StartMenuGuard.IsStartMenuWindow("StartMenuExperienceHost"), "Win10/11 Start host");
Equal(true, StartMenuGuard.IsStartMenuWindow("startmenuexperiencehost"), "Case-insensitive Start host");
Equal(true, StartMenuGuard.IsStartMenuWindow("SearchHost"), "Win11 SearchHost");
Equal(true, StartMenuGuard.IsStartMenuWindow("SearchApp"), "Win10 SearchApp");
Equal(true, StartMenuGuard.IsStartMenuWindow("SearchUI"), "Legacy SearchUI");
Equal(true, StartMenuGuard.IsStartMenuWindow("ShellExperienceHost", "Start"), "Legacy ShellExperienceHost Start");
Equal(true, StartMenuGuard.IsStartMenuWindow("ShellExperienceHost", " start "), "Legacy ShellExperienceHost trimmed");
Equal(true, StartMenuGuard.IsStartMenuWindow("StartMenuExperienceHost", null, "Windows.UI.Core.CoreWindow"), "Start host CoreWindow class");
Equal(true, StartMenuGuard.IsStartMenuWindow("ShellExperienceHost", "Start", "Windows.UI.Core.CoreWindow"), "Legacy Start CoreWindow");
Equal(false, StartMenuGuard.IsStartMenuWindow("ShellExperienceHost", "Volume"), "Ignore non-Start ShellExperienceHost flyout");
Equal(false, StartMenuGuard.IsStartMenuWindow("ShellExperienceHost", "Volume", "Windows.UI.Core.CoreWindow"), "Ignore Volume CoreWindow");
Equal(false, StartMenuGuard.IsStartMenuWindow("ShellExperienceHost"), "Ignore untitled ShellExperienceHost");
Equal(false, StartMenuGuard.IsStartMenuWindow("explorer"), "Ignore explorer");
Equal(false, StartMenuGuard.IsStartMenuWindow("notepad", "Start"), "Ignore unrelated app titled Start");
Equal(false, StartMenuGuard.IsStartMenuWindow(null), "Ignore null process");
Equal(false, StartMenuGuard.IsStartMenuWindow("   "), "Ignore blank process");
Equal(false, StartMenuGuard.SetEdgeGesturesDisabled(nint.Zero, true), "Zero HWND rejected for edge gestures");
Equal(false, StartMenuGuard.TryDismissIfStartMenu(nint.Zero), "Zero HWND rejected for dismiss");
StartMenuGuard.RestoreEdgeGestures();

var hwnd = Native.CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, nint.Zero, nint.Zero, nint.Zero, nint.Zero);
if (hwnd == nint.Zero) throw new Exception("CreateWindowEx failed");
try
{
    Equal(true, StartMenuGuard.SetEdgeGesturesDisabled(hwnd, true), "Disable edge gestures on real HWND");
    Equal("-1", Native.ReadEdgeGestureValue(hwnd), "Property store readback is enabled");
    StartMenuGuard.RestoreEdgeGestures();
    Equal("0", Native.ReadEdgeGestureValue(hwnd), "RestoreEdgeGestures re-enables the tracked HWND");
    Equal(true, StartMenuGuard.SetEdgeGesturesDisabled(hwnd, true), "Disable edge gestures again");
    Equal(true, StartMenuGuard.SetEdgeGesturesDisabled(hwnd, false), "Re-enable edge gestures on real HWND");
    Equal("0", Native.ReadEdgeGestureValue(hwnd), "Property store readback is disabled");
    Equal(false, StartMenuGuard.TryDismissIfStartMenu(hwnd), "Own window is never dismissed");
}
finally { _ = Native.DestroyWindow(hwnd); }

Console.WriteLine("All Start menu guard tests passed.");

static class Native
{
    public static string ReadEdgeGestureValue(nint h)
    {
        var iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        if (SHGetPropertyStoreForWindow(h, ref iid, out var store) != 0 || store == null)
            throw new Exception("SHGetPropertyStoreForWindow failed");
        try
        {
            var key = new PKey { fmtid = new Guid("32CE38B2-2C9A-41B1-9BC5-B3784394AA44"), pid = 2 };
            var hr = store.GetValue(ref key, out var pv);
            if (hr < 0)
                throw new Exception($"GetValue failed hr=0x{hr:X8}");
            try
            {
                return pv.vt == 11 ? pv.boolVal.ToString()
                    : pv.vt == 31 ? Marshal.PtrToStringUni(pv.ptrVal) ?? ""
                    : throw new Exception($"Unexpected propvariant vt={pv.vt}");
            }
            finally { _ = PropVariantClear(ref pv); }
        }
        finally { _ = Marshal.ReleaseComObject(store); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct PKey { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] struct PV { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public short boolVal; [FieldOffset(8)] public nint ptrVal; }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    interface IPropStore { [PreserveSig] int GetCount(out uint c); [PreserveSig] int GetAt(uint i, out PKey k); [PreserveSig] int GetValue(ref PKey k, out PV v); [PreserveSig] int SetValue(ref PKey k, ref PV v); [PreserveSig] int Commit(); }
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(nint hwnd, ref Guid iid, out IPropStore? store);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PV pv);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(nint hwnd);
}
