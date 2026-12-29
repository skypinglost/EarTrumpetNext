using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace EarTrumpetNext.App.Services;

public static partial class FlyoutPositioner
{
    private const uint MonitorDefaultToPrimary = 1;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const double MarginDip = 12.0;
    private const double DefaultMaxHeightDip = 720.0;
    private const double DefaultMinHeightDip = 140.0;
    private const double DefaultWidthDip = 372.0;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    internal static (double Width, double MaxHeight, double MinHeight, double MarginX, double MarginY) ComputeLayoutBounds(
        double workWidthDip,
        double workHeightDip)
    {
        double safeWorkWidth = double.IsFinite(workWidthDip) ? Math.Max(1.0, workWidthDip) : DefaultWidthDip;
        double safeWorkHeight = double.IsFinite(workHeightDip) ? Math.Max(1.0, workHeightDip) : DefaultMaxHeightDip;

        double marginX = Math.Min(MarginDip, Math.Max(0.0, safeWorkWidth * 0.05));
        double marginY = Math.Min(MarginDip, Math.Max(0.0, safeWorkHeight * 0.05));

        double availableWidth = Math.Max(1.0, safeWorkWidth - (marginX * 2.0));
        double availableHeight = Math.Max(1.0, safeWorkHeight - (marginY * 2.0));

        double width = Math.Min(safeWorkWidth, Math.Min(DefaultWidthDip, availableWidth));
        double maxHeight = Math.Min(safeWorkHeight, Math.Min(DefaultMaxHeightDip, availableHeight));
        double minHeight = Math.Min(DefaultMinHeightDip, maxHeight);

        return (width, maxHeight, minHeight, marginX, marginY);
    }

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

    internal static bool ApplyLayoutBounds(
        double currentWidth,
        double currentMinHeight,
        double currentMaxHeight,
        double targetWidth,
        double targetMinHeight,
        double targetMaxHeight,
        Action<double> setWidth,
        Action<double> setMinHeight,
        Action<double> setMaxHeight)
    {
        bool layoutChanged = false;
        if (Math.Abs(currentWidth - targetWidth) > 1.0)
        {
            setWidth(targetWidth);
            layoutChanged = true;
        }

        if (targetMinHeight < currentMinHeight)
        {
            if (Math.Abs(currentMinHeight - targetMinHeight) > 1.0)
            {
                setMinHeight(targetMinHeight);
                layoutChanged = true;
            }
            if (Math.Abs(currentMaxHeight - targetMaxHeight) > 1.0)
            {
                setMaxHeight(targetMaxHeight);
                layoutChanged = true;
            }
        }
        else
        {
            if (Math.Abs(currentMaxHeight - targetMaxHeight) > 1.0)
            {
                setMaxHeight(targetMaxHeight);
                layoutChanged = true;
            }
            if (Math.Abs(currentMinHeight - targetMinHeight) > 1.0)
            {
                setMinHeight(targetMinHeight);
                layoutChanged = true;
            }
        }

        return layoutChanged;
    }

    public static bool ApplyMonitorLayoutBounds(Window window, IntPtr anchorMonitor = default)
    {
        if (!TryGetMonitorMetrics(anchorMonitor, out var metrics))
        {
            return false;
        }

        return ApplyLayoutBounds(
            window.Width,
            window.MinHeight,
            window.MaxHeight,
            metrics.Bounds.Width,
            metrics.Bounds.MinHeight,
            metrics.Bounds.MaxHeight,
            w => window.Width = w,
            minH => window.MinHeight = minH,
            maxH => window.MaxHeight = maxH);
    }

    public static bool PositionNearTray(Window window, IntPtr anchorMonitor = default, bool applyLayoutBounds = true)
    {
        if (!TryGetMonitorMetrics(anchorMonitor, out var metrics))
        {
            return false;
        }

        var mi = metrics.MonitorInfo;
        double scaleX = metrics.ScaleX;
        double scaleY = metrics.ScaleY;
        var bounds = metrics.Bounds;

        if (applyLayoutBounds)
        {
            bool layoutChanged = ApplyLayoutBounds(
                window.Width,
                window.MinHeight,
                window.MaxHeight,
                bounds.Width,
                bounds.MinHeight,
                bounds.MaxHeight,
                w => window.Width = w,
                minH => window.MinHeight = minH,
                maxH => window.MaxHeight = maxH);

            if (layoutChanged)
            {
                window.UpdateLayout();
            }
        }

        int marginPxX = (int)Math.Round(bounds.MarginX * scaleX);
        int marginPxY = (int)Math.Round(bounds.MarginY * scaleY);

        double winWidthDip = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        double winHeightDip = window.ActualHeight > 0 ? window.ActualHeight : Math.Min(bounds.MaxHeight, 480);

        int workWidthPx = Math.Max(1, mi.RcWork.Right - mi.RcWork.Left);
        int workHeightPx = Math.Max(1, mi.RcWork.Bottom - mi.RcWork.Top);
        int winWidthPx = Math.Min(workWidthPx, (int)Math.Round(Math.Min(winWidthDip, bounds.Width) * scaleX));
        int winHeightPx = Math.Min(workHeightPx, (int)Math.Round(Math.Min(winHeightDip, bounds.MaxHeight) * scaleY));

        bool hasTopBar = mi.RcWork.Top > mi.RcMonitor.Top;
        bool hasBottomBar = mi.RcWork.Bottom < mi.RcMonitor.Bottom;
        bool hasLeftBar = mi.RcWork.Left > mi.RcMonitor.Left;
        bool hasRightBar = mi.RcWork.Right < mi.RcMonitor.Right;

        bool hasCursorOnMonitor = GetCursorPos(out var cursor) &&
            cursor.X >= mi.RcMonitor.Left && cursor.X < mi.RcMonitor.Right &&
            cursor.Y >= mi.RcMonitor.Top && cursor.Y < mi.RcMonitor.Bottom;

        bool anchorTop;
        bool anchorLeft;
        if (hasCursorOnMonitor)
        {
            int distTop = Math.Abs(cursor.Y - mi.RcWork.Top);
            int distBottom = Math.Abs(cursor.Y - mi.RcWork.Bottom);
            anchorTop = hasTopBar && (!hasBottomBar ? cursor.Y < (mi.RcMonitor.Top + mi.RcMonitor.Bottom) / 2 : distTop < distBottom);

            int distLeft = Math.Abs(cursor.X - mi.RcWork.Left);
            int distRight = Math.Abs(cursor.X - mi.RcWork.Right);
            anchorLeft = hasLeftBar && (!hasRightBar ? cursor.X < (mi.RcMonitor.Left + mi.RcMonitor.Right) / 2 : distLeft < distRight);
        }
        else
        {
            anchorTop = hasTopBar && !hasBottomBar;
            anchorLeft = hasLeftBar && !hasRightBar;
        }

        int xPx = anchorLeft ? (mi.RcWork.Left + marginPxX) : (mi.RcWork.Right - winWidthPx - marginPxX);
        int yPx = anchorTop ? (mi.RcWork.Top + marginPxY) : (mi.RcWork.Bottom - winHeightPx - marginPxY);

        int minX = mi.RcWork.Left + marginPxX;
        int maxX = mi.RcWork.Right - winWidthPx - marginPxX;
        if (maxX < minX)
        {
            minX = mi.RcWork.Left;
            maxX = Math.Max(minX, mi.RcWork.Right - winWidthPx);
        }

        int minY = mi.RcWork.Top + marginPxY;
        int maxY = mi.RcWork.Bottom - winHeightPx - marginPxY;
        if (maxY < minY)
        {
            minY = mi.RcWork.Top;
            maxY = Math.Max(minY, mi.RcWork.Bottom - winHeightPx);
        }

        xPx = Math.Clamp(xPx, minX, maxX);
        yPx = Math.Clamp(yPx, minY, maxY);

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        bool moved = hwnd != IntPtr.Zero &&
            SetWindowPos(hwnd, IntPtr.Zero, xPx, yPx, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);

        if (!moved)
        {
            var compositionTarget = PresentationSource.FromVisual(window)?.CompositionTarget;
            if (compositionTarget != null)
            {
                Point dipPos = compositionTarget.TransformFromDevice.Transform(new Point(xPx, yPx));
                window.Left = dipPos.X;
                window.Top = dipPos.Y;
            }
            else
            {
                window.Left = xPx / scaleX;
                window.Top = yPx / scaleY;
            }
        }

        return true;
    }

    private static bool TryGetMonitorMetrics(IntPtr anchorMonitor, out MonitorMetrics metrics)
    {
        var mi = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
        IntPtr monitor = anchorMonitor;

        // R12: If the anchored monitor was unplugged while open, fall back to cursor monitor / primary monitor
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref mi))
        {
            monitor = CaptureAnchorMonitor();
            if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref mi))
            {
                metrics = default;
                return false;
            }
        }

        double scaleX = 1.0;
        double scaleY = 1.0;
        if (GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0 && dpiX > 0 && dpiY > 0)
        {
            scaleX = dpiX / 96.0;
            scaleY = dpiY / 96.0;
        }

        // F13: Clamp Width, MinHeight, MaxHeight, and dynamic margins to usable work area so tiny/high-DPI screens never clip
        double workWidthDip = Math.Max(1.0, (mi.RcWork.Right - mi.RcWork.Left) / scaleX);
        double workHeightDip = Math.Max(1.0, (mi.RcWork.Bottom - mi.RcWork.Top) / scaleY);
        var bounds = ComputeLayoutBounds(workWidthDip, workHeightDip);

        metrics = new MonitorMetrics(mi, scaleX, scaleY, bounds);
        return true;
    }

    private readonly record struct MonitorMetrics(
        MonitorInfo MonitorInfo,
        double ScaleX,
        double ScaleY,
        (double Width, double MaxHeight, double MinHeight, double MarginX, double MarginY) Bounds);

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

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out PointStruct lpPoint);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromPoint(PointStruct pt, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
