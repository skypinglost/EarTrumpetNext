using System.Runtime.InteropServices;
using System.Windows;

namespace EarTrumpetNext.App.Services;

public static class FlyoutPositioner
{
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const double MarginDip = 12.0;

    public static void PositionNearTray(Window window)
    {
        if (!GetCursorPos(out var cursor))
        {
            return;
        }

        IntPtr monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return;
        }

        var mi = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref mi))
        {
            return;
        }

        double scaleX = 1.0;
        double scaleY = 1.0;
        if (GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0 && dpiX > 0 && dpiY > 0)
        {
            scaleX = dpiX / 96.0;
            scaleY = dpiY / 96.0;
        }

        double workLeft = mi.RcWork.Left / scaleX;
        double workTop = mi.RcWork.Top / scaleY;
        double workRight = mi.RcWork.Right / scaleX;
        double workBottom = mi.RcWork.Bottom / scaleY;

        double winWidth = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        double winHeight = window.ActualHeight > 0 ? window.ActualHeight : Math.Min(window.MaxHeight, 480);

        // Anchor to bottom-right of work area (Win11 tray standard), or near cursor horizontally if wide
        double left = workRight - winWidth - MarginDip;
        double top = workBottom - winHeight - MarginDip;

        // If taskbar is on the top edge
        if (mi.RcWork.Top > mi.RcMonitor.Top)
        {
            top = workTop + MarginDip;
        }
        // If taskbar is on the left edge
        else if (mi.RcWork.Left > mi.RcMonitor.Left)
        {
            left = workLeft + MarginDip;
        }

        // Clamp strictly within work area
        left = Math.Clamp(left, workLeft + MarginDip, Math.Max(workLeft + MarginDip, workRight - winWidth - MarginDip));
        top = Math.Clamp(top, workTop + MarginDip, Math.Max(workTop + MarginDip, workBottom - winHeight - MarginDip));

        window.Left = left;
        window.Top = top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint CbSize;
        public RectStruct RcMonitor;
        public RectStruct RcWork;
        public uint DwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(PointStruct pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
