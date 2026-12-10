using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace EarTrumpetNext.App.Services;

public static class FlyoutPositioner
{
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const double MarginDip = 12.0;
    private const double DefaultMaxHeightDip = 720.0;
    private const double MinMaxHeightDip = 220.0;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    public static IntPtr CaptureAnchorMonitor()
    {
        if (!GetCursorPos(out var cursor))
        {
            return IntPtr.Zero;
        }

        return MonitorFromPoint(cursor, MonitorDefaultToNearest);
    }

    public static void PositionNearTray(Window window, IntPtr anchorMonitor = default)
    {
        IntPtr monitor = anchorMonitor;
        if (monitor == IntPtr.Zero)
        {
            monitor = CaptureAnchorMonitor();
        }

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

        // Clamp MaxHeight to the target monitor's usable work area height so small/high-DPI screens scroll cleanly
        double workHeightDip = (mi.RcWork.Bottom - mi.RcWork.Top) / scaleY;
        double desiredMaxHeight = Math.Clamp(workHeightDip - (MarginDip * 2.0), MinMaxHeightDip, DefaultMaxHeightDip);
        if (Math.Abs(window.MaxHeight - desiredMaxHeight) > 1.0)
        {
            window.MaxHeight = desiredMaxHeight;
            window.UpdateLayout();
        }

        int marginPxX = (int)Math.Round(MarginDip * scaleX);
        int marginPxY = (int)Math.Round(MarginDip * scaleY);

        double winWidthDip = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        double winHeightDip = window.ActualHeight > 0 ? window.ActualHeight : Math.Min(window.MaxHeight, 480);

        int winWidthPx = (int)Math.Round(winWidthDip * scaleX);
        int winHeightPx = (int)Math.Round(Math.Min(winHeightDip, window.MaxHeight) * scaleY);

        int xPx = mi.RcWork.Right - winWidthPx - marginPxX;
        int yPx = mi.RcWork.Bottom - winHeightPx - marginPxY;

        // Taskbar on top edge
        if (mi.RcWork.Top > mi.RcMonitor.Top)
        {
            yPx = mi.RcWork.Top + marginPxY;
        }
        // Taskbar on left edge
        else if (mi.RcWork.Left > mi.RcMonitor.Left)
        {
            xPx = mi.RcWork.Left + marginPxX;
        }

        int minX = mi.RcWork.Left + marginPxX;
        int maxX = Math.Max(minX, mi.RcWork.Right - winWidthPx - marginPxX);
        int minY = mi.RcWork.Top + marginPxY;
        int maxY = Math.Max(minY, mi.RcWork.Bottom - winHeightPx - marginPxY);

        xPx = Math.Clamp(xPx, minX, maxX);
        yPx = Math.Clamp(yPx, minY, maxY);

        // M08: When HWND exists, position directly in physical screen coordinates via SetWindowPos
        // to avoid WPF cross-DPI coordinate mismatch when moving between differently scaled monitors.
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, IntPtr.Zero, xPx, yPx, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }
        else
        {
            window.Left = xPx / scaleX;
            window.Top = yPx / scaleY;
        }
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
