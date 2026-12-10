using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace EarTrumpetNext.App.Services;

public static class FlyoutPositioner
{
    private const uint MonitorDefaultToPrimary = 1;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const double MarginDip = 12.0;
    private const double DefaultMaxHeightDip = 720.0;
    private const double DefaultWidthDip = 372.0;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    public static IntPtr CaptureAnchorMonitor()
    {
        if (GetCursorPos(out var cursor))
        {
            IntPtr mon = MonitorFromPoint(cursor, MonitorDefaultToNearest);
            if (mon != IntPtr.Zero)
            {
                return mon;
            }
        }

        return MonitorFromPoint(new PointStruct { X = 0, Y = 0 }, MonitorDefaultToPrimary);
    }

    public static void PositionNearTray(Window window, IntPtr anchorMonitor = default)
    {
        var mi = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
        IntPtr monitor = anchorMonitor;

        // R12: If the anchored monitor was unplugged while open, fall back to cursor monitor / primary monitor
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref mi))
        {
            monitor = CaptureAnchorMonitor();
            if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref mi))
            {
                return;
            }
        }

        double scaleX = 1.0;
        double scaleY = 1.0;
        if (GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0 && dpiX > 0 && dpiY > 0)
        {
            scaleX = dpiX / 96.0;
            scaleY = dpiY / 96.0;
        }

        // Clamp both MaxWidth and MaxHeight to usable work area so tiny/high-DPI screens never overflow
        double workWidthDip = Math.Max(160.0, (mi.RcWork.Right - mi.RcWork.Left) / scaleX);
        double workHeightDip = Math.Max(160.0, (mi.RcWork.Bottom - mi.RcWork.Top) / scaleY);

        double desiredWidth = Math.Min(DefaultWidthDip, Math.Max(200.0, workWidthDip - (MarginDip * 2.0)));
        double desiredMaxHeight = Math.Min(DefaultMaxHeightDip, Math.Max(140.0, workHeightDip - (MarginDip * 2.0)));

        bool layoutChanged = false;
        if (Math.Abs(window.Width - desiredWidth) > 1.0)
        {
            window.Width = desiredWidth;
            layoutChanged = true;
        }
        if (Math.Abs(window.MaxHeight - desiredMaxHeight) > 1.0)
        {
            window.MaxHeight = desiredMaxHeight;
            layoutChanged = true;
        }
        if (layoutChanged)
        {
            window.UpdateLayout();
        }

        int marginPxX = (int)Math.Round(MarginDip * scaleX);
        int marginPxY = (int)Math.Round(MarginDip * scaleY);

        double winWidthDip = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        double winHeightDip = window.ActualHeight > 0 ? window.ActualHeight : Math.Min(window.MaxHeight, 480);

        int winWidthPx = (int)Math.Round(Math.Min(winWidthDip, desiredWidth) * scaleX);
        int winHeightPx = (int)Math.Round(Math.Min(winHeightDip, window.MaxHeight) * scaleY);

        int xPx = mi.RcWork.Right - winWidthPx - marginPxX;
        int yPx = mi.RcWork.Bottom - winHeightPx - marginPxY;

        if (mi.RcWork.Top > mi.RcMonitor.Top)
        {
            yPx = mi.RcWork.Top + marginPxY;
        }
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

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        bool moved = hwnd != IntPtr.Zero &&
            SetWindowPos(hwnd, IntPtr.Zero, xPx, yPx, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);

        if (!moved)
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
