using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VRAirBridge.App.Ui.Native;

/// <summary>Work area of the monitor a window is on.</summary>
internal static class Monitors
{
    /// <summary>The work area (screen without the taskbar) of the window's monitor in the window's DIPs; null while the window has no handle.</summary>
    internal static Rect? WorkAreaDip(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        var target = PresentationSource.FromVisual(w)?.CompositionTarget;
        if (h == IntPtr.Zero || target == null) return null;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(h, 2 /* MONITOR_DEFAULTTONEAREST */), ref mi)) return null;
        var m = target.TransformFromDevice;
        return new Rect(m.Transform(new Point(mi.rcWork.Left, mi.rcWork.Top)), m.Transform(new Point(mi.rcWork.Right, mi.rcWork.Bottom)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
}
