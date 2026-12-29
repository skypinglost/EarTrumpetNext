using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace EarTrumpetNext.App.Services;

public sealed partial class TrayIconService : IDisposable
{
    private const uint WmNull = 0x0000;
    private const uint WmAppCallback = 0x8000 + 0x42;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmMButtonUp = 0x0208;
    private const uint MsgfltAllow = 1;
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint LcsSrgb = 0x73524742; // 'sRGB'
    private const int MaxAddRetries = 10;

    private readonly HwndSource _messageWindow;
    private readonly uint _taskbarCreatedMsg;
    private readonly DispatcherTimer _addRetryTimer;
    private readonly IconHandleCache _iconCache = new(CreateSpeakerIcon, static handle => DestroyIcon(handle));
    private IntPtr _currentHIcon;
    private bool _added;
    private bool _disposed;
    private int _addRetryCount;

    private float _lastVolume = -1f;
    private bool _lastMuted;
    private bool _lastLightTaskbar;
    private string _tooltip = "EarTrumpetNext";

    public event EventHandler? LeftClicked;
    public event EventHandler? MiddleClicked;
    public event EventHandler? RightClicked;

    public TrayIconService()
    {
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("EarTrumpetNext.TrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);
        if (_taskbarCreatedMsg != 0 && _messageWindow.Handle != IntPtr.Zero)
        {
            try
            {
                ChangeWindowMessageFilterEx(_messageWindow.Handle, _taskbarCreatedMsg, MsgfltAllow, IntPtr.Zero);
            }
            catch
            {
                // Ignore on unsupported environments
            }
        }

        _addRetryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        _addRetryTimer.Tick += OnAddRetryTick;
    }

    public void ActivateMessageWindow()
    {
        if (_disposed || _messageWindow.Handle == IntPtr.Zero)
        {
            return;
        }

        SetForegroundWindow(_messageWindow.Handle);
        PostMessageW(_messageWindow.Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
    }

    public void Initialize(float volume, bool isMuted, bool isLightTaskbar, string tooltip)
    {
        if (_disposed)
        {
            return;
        }

        _tooltip = TruncateTooltip(tooltip);
        _lastVolume = volume;
        _lastMuted = isMuted;
        _lastLightTaskbar = isLightTaskbar;

        UpdateHIcon(GetVolumeBucket(volume, isMuted), isLightTaskbar);
        EnsureFallbackIconIfNeeded();
        AddOrUpdateIcon(add: true);
    }

    public void UpdateState(float volume, bool isMuted, bool isLightTaskbar, string tooltip)
    {
        if (_disposed)
        {
            return;
        }

        string safeTip = TruncateTooltip(tooltip);
        int oldBucket = GetVolumeBucket(_lastVolume, _lastMuted);
        int newBucket = GetVolumeBucket(volume, isMuted);

        bool iconChanged = oldBucket != newBucket || _lastLightTaskbar != isLightTaskbar || _currentHIcon == IntPtr.Zero;
        bool tipChanged = !string.Equals(_tooltip, safeTip, StringComparison.Ordinal);

        // If the tray icon was never added (e.g. Explorer wasn't ready), always retry adding.
        if (!iconChanged && !tipChanged && _added)
        {
            return;
        }

        _lastVolume = volume;
        _lastMuted = isMuted;
        _lastLightTaskbar = isLightTaskbar;
        _tooltip = safeTip;

        if (iconChanged)
        {
            UpdateHIcon(newBucket, isLightTaskbar);
            EnsureFallbackIconIfNeeded();
        }

        AddOrUpdateIcon(add: !_added);
    }

    private void OnAddRetryTick(object? sender, EventArgs e)
    {
        if (_disposed || _added)
        {
            _addRetryTimer.Stop();
            return;
        }

        _addRetryCount++;
        EnsureFallbackIconIfNeeded();
        AddOrUpdateIcon(add: true);

        if (_added || _addRetryCount >= MaxAddRetries)
        {
            _addRetryTimer.Stop();
        }
    }

    private void AddOrUpdateIcon(bool add)
    {
        uint flags = NifMessage | NifTip;
        if (_currentHIcon != IntPtr.Zero)
        {
            flags |= NifIcon;
        }

        var data = new NotifyIconData
        {
            CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            HWnd = _messageWindow.Handle,
            UId = 1,
            UFlags = flags,
            UCallbackMessage = WmAppCallback,
            HIcon = _currentHIcon
        };
        SetTip(ref data, _tooltip);

        bool ok = Shell_NotifyIconW(add ? NimAdd : NimModify, ref data);
        if (add)
        {
            _added = ok;
        }
        else if (!ok)
        {
            // Explorer may have restarted — try re-adding
            _added = Shell_NotifyIconW(NimAdd, ref data);
        }

        if (_added)
        {
            _addRetryCount = 0;
            _addRetryTimer.Stop();
        }
        else if (_addRetryCount < MaxAddRetries && !_addRetryTimer.IsEnabled)
        {
            _addRetryTimer.Start();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            // Explorer restarted: restore tray icon automatically!
            _added = false;
            _addRetryCount = 0;
            AddOrUpdateIcon(add: true);
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == WmAppCallback)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            switch (mouseMsg)
            {
                case WmLButtonUp:
                    LeftClicked?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
                case WmMButtonUp:
                    MiddleClicked?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
                case WmRButtonUp:
                    RightClicked?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
            }
        }

        return IntPtr.Zero;
    }

    private void UpdateHIcon(int bucket, bool isLightTaskbar)
    {
        IntPtr newIcon = _iconCache.GetOrCreate(bucket, isLightTaskbar);
        if (newIcon == IntPtr.Zero)
        {
            return;
        }

        _currentHIcon = newIcon;
    }

    private void EnsureFallbackIconIfNeeded()
    {
        if (_currentHIcon != IntPtr.Zero)
        {
            return;
        }

        // System shared IDI_APPLICATION icon (do not DestroyIcon shared handles)
        IntPtr fallback = LoadIconW(IntPtr.Zero, (IntPtr)32512);
        if (fallback != IntPtr.Zero)
        {
            _currentHIcon = fallback;
        }
    }

    private static int GetVolumeBucket(float volume, bool isMuted)
    {
        if (isMuted || volume <= 0.001f) return 0;
        if (volume < 0.34f) return 1;
        if (volume < 0.67f) return 2;
        return 3;
    }

    private static string TruncateTooltip(string tip)
    {
        if (string.IsNullOrWhiteSpace(tip))
        {
            return "EarTrumpetNext";
        }
        return tip.Length > 120 ? tip[..120] : tip;
    }

    internal static unsafe void SetTip(ref NotifyIconData data, string? tip)
    {
        fixed (char* dst = data.SzTip)
        {
            var span = new Span<char>(dst, 128);
            span.Clear();
            if (!string.IsNullOrEmpty(tip))
            {
                int len = Math.Min(tip.Length, 127);
                tip.AsSpan(0, len).CopyTo(span);
            }
        }
    }

    /// <summary>
    /// Draws a crisp 32x32 vector speaker icon via WPF DrawingVisual and converts it to a Win32 HICON.
    /// Zero System.Drawing / WinForms dependency!
    /// </summary>
    private static IntPtr CreateSpeakerIcon(int bucket, bool isLightTaskbar)
    {
        const int size = 32;
        var fgColor = isLightTaskbar ? Color.FromRgb(0x1B, 0x1B, 0x1B) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        var fgBrush = new SolidColorBrush(fgColor);
        fgBrush.Freeze();

        var strokePen = new Pen(fgBrush, 2.2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        strokePen.Freeze();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // Speaker cone
            var cone = new StreamGeometry();
            using (var ctx = cone.Open())
            {
                ctx.BeginFigure(new Point(4, 12), true, true);
                ctx.LineTo(new Point(9, 12), true, false);
                ctx.LineTo(new Point(15, 7), true, false);
                ctx.LineTo(new Point(15, 25), true, false);
                ctx.LineTo(new Point(9, 20), true, false);
                ctx.LineTo(new Point(4, 20), true, false);
            }
            cone.Freeze();
            dc.DrawGeometry(fgBrush, null, cone);

            if (bucket == 0)
            {
                // Muted X
                dc.DrawLine(strokePen, new Point(20, 12), new Point(28, 20));
                dc.DrawLine(strokePen, new Point(28, 12), new Point(20, 20));
            }
            else
            {
                if (bucket >= 1)
                {
                    DrawArc(dc, strokePen, 16, 16, 4.5, -42, 42);
                }
                if (bucket >= 2)
                {
                    DrawArc(dc, strokePen, 16, 16, 8.5, -48, 48);
                }
                if (bucket >= 3)
                {
                    DrawArc(dc, strokePen, 16, 16, 12.5, -52, 52);
                }
            }
        }

        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        byte[] pixels = new byte[size * size * 4];
        rtb.CopyPixels(pixels, size * 4, 0);

        return CreateIconFromBgra(pixels, size, size);
    }

    private static void DrawArc(DrawingContext dc, Pen pen, double cx, double cy, double r, double startDeg, double endDeg)
    {
        double startRad = startDeg * Math.PI / 180.0;
        double endRad = endDeg * Math.PI / 180.0;
        var startPt = new Point(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        var endPt = new Point(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(startPt, false, false);
            ctx.ArcTo(endPt, new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    private static IntPtr CreateIconFromBgra(byte[] bgraPixels, int width, int height)
    {
        var bi = new BitmapV5Header
        {
            BSize = (uint)Marshal.SizeOf<BitmapV5Header>(),
            BWidth = width,
            BHeight = -height, // top-down DIB
            BPlanes = 1,
            BBitCount = 32,
            BCompression = 3, // BI_BITFIELDS
            BRedMask = 0x00FF0000,
            BGreenMask = 0x0000FF00,
            BBlueMask = 0x000000FF,
            BAlphaMask = 0xFF000000,
            BCSType = LcsSrgb
        };

        IntPtr hdc = GetDC(IntPtr.Zero);
        IntPtr colorBitmap = IntPtr.Zero;
        IntPtr maskBitmap = IntPtr.Zero;

        try
        {
            colorBitmap = CreateDIBSection(hdc, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (colorBitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            Marshal.Copy(bgraPixels, 0, bits, bgraPixels.Length);
            int maskStride = ((width + 15) / 16) * 2;
            byte[] maskBits = new byte[maskStride * height];
            maskBitmap = CreateBitmap(width, height, 1, 1, maskBits);

            var iconInfo = new IconInfo
            {
                FIcon = 1,
                HbmColor = colorBitmap,
                HbmMask = maskBitmap
            };

            return CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (colorBitmap != IntPtr.Zero) DeleteObject(colorBitmap);
            if (maskBitmap != IntPtr.Zero) DeleteObject(maskBitmap);
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _addRetryTimer.Stop();
        _addRetryTimer.Tick -= OnAddRetryTick;

        if (_added)
        {
            var data = new NotifyIconData
            {
                CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                HWnd = _messageWindow.Handle,
                UId = 1
            };
            Shell_NotifyIconW(NimDelete, ref data);
            _added = false;
        }

        _currentHIcon = IntPtr.Zero;
        _iconCache.Dispose();

        _messageWindow.RemoveHook(WndProc);
        _messageWindow.Dispose();
    }

    internal sealed class IconHandleCache : IDisposable
    {
        private const int BucketCount = 4;
        private const int SlotCount = BucketCount * 2;

        private readonly IntPtr[] _handles = new IntPtr[SlotCount];
        private readonly Func<int, bool, IntPtr> _createIcon;
        private readonly Action<IntPtr> _destroyIcon;
        private bool _disposed;

        internal IconHandleCache(Func<int, bool, IntPtr> createIcon, Action<IntPtr> destroyIcon)
        {
            _createIcon = createIcon ?? throw new ArgumentNullException(nameof(createIcon));
            _destroyIcon = destroyIcon ?? throw new ArgumentNullException(nameof(destroyIcon));
        }

        internal static int GetSlotIndex(int bucket, bool isLightTaskbar)
        {
            if ((uint)bucket >= BucketCount)
            {
                throw new ArgumentOutOfRangeException(nameof(bucket), bucket, "Volume bucket must be between 0 and 3.");
            }

            return (isLightTaskbar ? BucketCount : 0) + bucket;
        }

        internal IntPtr GetOrCreate(int bucket, bool isLightTaskbar)
        {
            int index = GetSlotIndex(bucket, isLightTaskbar);
            if (_disposed)
            {
                return IntPtr.Zero;
            }

            IntPtr existing = _handles[index];
            if (existing != IntPtr.Zero)
            {
                return existing;
            }

            IntPtr created = _createIcon(bucket, isLightTaskbar);
            if (created != IntPtr.Zero)
            {
                _handles[index] = created;
            }

            return created;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            for (int i = 0; i < _handles.Length; i++)
            {
                IntPtr handle = _handles[i];
                if (handle != IntPtr.Zero)
                {
                    _handles[i] = IntPtr.Zero;
                    _destroyIcon(handle);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal unsafe struct NotifyIconData
    {
        public uint CbSize;
        public IntPtr HWnd;
        public uint UId;
        public uint UFlags;
        public uint UCallbackMessage;
        public IntPtr HIcon;
        public fixed char SzTip[128];
        public uint DwState;
        public uint DwStateMask;
        public fixed char SzInfo[256];
        public uint UTimeoutOrVersion;
        public fixed char SzInfoTitle[64];
        public uint DwInfoFlags;
        public Guid GuidItem;
        public IntPtr HBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IconInfo
    {
        public int FIcon;
        public int XHotspot;
        public int YHotspot;
        public IntPtr HbmMask;
        public IntPtr HbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CieXyz
    {
        public int X;
        public int Y;
        public int Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CieXyzTriple
    {
        public CieXyz Red;
        public CieXyz Green;
        public CieXyz Blue;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BitmapV5Header
    {
        public uint BSize;
        public int BWidth;
        public int BHeight;
        public ushort BPlanes;
        public ushort BBitCount;
        public uint BCompression;
        public uint BSizeImage;
        public int BXPelsPerMeter;
        public int BYPelsPerMeter;
        public uint BClrUsed;
        public uint BClrImportant;
        public uint BRedMask;
        public uint BGreenMask;
        public uint BBlueMask;
        public uint BAlphaMask;
        public uint BCSType;
        public CieXyzTriple BEndpoints;
        public uint BGammaRed;
        public uint BGammaGreen;
        public uint BGammaBlue;
        public uint BIntent;
        public uint BProfileData;
        public uint BProfileSize;
        public uint BReserved;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string lpString);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDC(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateDIBSection(IntPtr hdc, ref BitmapV5Header pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr hObject);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CreateIconIndirect(ref IconInfo piconinfo);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr hIcon);

    [LibraryImport("user32.dll")]
    private static partial IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr pChangeFilterStruct);
}
