using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace EarTrumpetNext.App.Services;

public sealed partial class TrayIconService : IDisposable
{
    private const uint WmNull = 0x0000;
    private const uint WmAppCallback = 0x8000 + 0x42;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmMButtonUp = 0x0208;
    private const uint MsgfltAllow = 1;
    internal const uint NimAdd = 0x00000000;
    internal const uint NimModify = 0x00000001;
    internal const uint NimDelete = 0x00000002;
    internal const uint NifMessage = 0x00000001;
    internal const uint NifIcon = 0x00000002;
    internal const uint NifTip = 0x00000004;
    private const uint LcsSrgb = 0x73524742; // 'sRGB'
    internal const int MaxAddRetries = 10;
    private const int DefaultRetryIntervalMs = 1500;
    private const int DefaultDisposeTimeoutMs = 500;
    private const int IconCacheSlots = 8; // 4 volume buckets x 2 taskbar themes

    internal delegate bool ShellNotifyIconDelegate(uint dwMessage, ref NotifyIconData lpData);

    private struct PendingTrayUpdate
    {
        public IntPtr HIcon;
        public string Tooltip;
        public bool IconDirty;
        public bool TipDirty;
        public bool ForceAdd;
    }

    private readonly HwndSource? _messageWindow;
    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreatedMsg;
    private readonly ShellNotifyIconDelegate _shellNotifyIcon;
    private readonly Func<int, bool, IntPtr> _createSpeakerIcon;
    private readonly Func<IntPtr> _loadFallbackIcon;
    private readonly Action<IntPtr> _destroyIcon;
    private readonly int _retryIntervalMs;
    private readonly int _disposeTimeoutMs;

    private readonly IntPtr[] _iconCache = new IntPtr[IconCacheSlots];
    private readonly object _mailboxLock = new();
    private readonly AutoResetEvent _workSignal = new(false);
    private readonly ManualResetEventSlim _idleEvent = new(true);

    private Thread? _workerThread;
    private PendingTrayUpdate _pendingUpdate;
    private bool _hasPendingUpdate;
    private bool _stopRequested;

    private IntPtr _currentHIcon;
    private bool _added;
    private bool _initialized;
    private bool _disposed;

    private float _lastVolume = -1f;
    private bool _lastMuted;
    private bool _lastLightTaskbar;
    private string _tooltip = "EarTrumpetNext";

    public event EventHandler? LeftClicked;
    public event EventHandler? MiddleClicked;
    public event EventHandler? RightClicked;

    public TrayIconService()
    {
        _shellNotifyIcon = Shell_NotifyIconW;
        _createSpeakerIcon = CreateSpeakerIcon;
        _loadFallbackIcon = LoadFallbackIcon;
        _destroyIcon = static h => DestroyIcon(h);
        _retryIntervalMs = DefaultRetryIntervalMs;
        _disposeTimeoutMs = DefaultDisposeTimeoutMs;

        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("EarTrumpetNext.TrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);
        _hwnd = _messageWindow.Handle;
        if (_taskbarCreatedMsg != 0 && _hwnd != IntPtr.Zero)
        {
            try
            {
                ChangeWindowMessageFilterEx(_hwnd, _taskbarCreatedMsg, MsgfltAllow, IntPtr.Zero);
            }
            catch
            {
                // Ignore on unsupported environments
            }
        }
    }

    internal TrayIconService(
        IntPtr messageWindowHandle,
        ShellNotifyIconDelegate shellNotifyIcon,
        Func<int, bool, IntPtr> createSpeakerIcon,
        Func<IntPtr>? loadFallbackIcon = null,
        Action<IntPtr>? destroyIcon = null,
        int retryIntervalMs = DefaultRetryIntervalMs,
        int disposeTimeoutMs = DefaultDisposeTimeoutMs)
    {
        _hwnd = messageWindowHandle;
        _shellNotifyIcon = shellNotifyIcon ?? throw new ArgumentNullException(nameof(shellNotifyIcon));
        _createSpeakerIcon = createSpeakerIcon ?? throw new ArgumentNullException(nameof(createSpeakerIcon));
        _loadFallbackIcon = loadFallbackIcon ?? (static () => IntPtr.Zero);
        _destroyIcon = destroyIcon ?? (static _ => { });
        _retryIntervalMs = Math.Max(1, retryIntervalMs);
        _disposeTimeoutMs = Math.Max(1, disposeTimeoutMs);
    }

    public void ActivateMessageWindow()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        SetForegroundWindow(_hwnd);
        PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);
    }

    public void Initialize(float volume, bool isMuted, bool isLightTaskbar, string tooltip)
    {
        if (_disposed)
        {
            return;
        }

        _initialized = true;
        _tooltip = TruncateTooltip(tooltip);
        _lastVolume = volume;
        _lastMuted = isMuted;
        _lastLightTaskbar = isLightTaskbar;

        int bucket = GetVolumeBucket(volume, isMuted);
        UpdateHIcon(bucket, isLightTaskbar);
        EnsureFallbackIconIfNeeded();
        EnqueueUpdate(iconDirty: true, tipDirty: true, forceAdd: true);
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
        if (!iconChanged && !tipChanged && Volatile.Read(ref _added))
        {
            return;
        }

        _initialized = true;
        _lastVolume = volume;
        _lastMuted = isMuted;
        _lastLightTaskbar = isLightTaskbar;
        _tooltip = safeTip;

        if (iconChanged)
        {
            UpdateHIcon(newBucket, isLightTaskbar);
            EnsureFallbackIconIfNeeded();
        }

        EnqueueUpdate(iconDirty: iconChanged, tipDirty: tipChanged, forceAdd: false);
    }

    internal void HandleTaskbarCreated()
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        Volatile.Write(ref _added, false);
        EnsureFallbackIconIfNeeded();
        EnqueueUpdate(iconDirty: true, tipDirty: true, forceAdd: true);
    }

    internal bool WaitForWorkerIdle(int timeoutMs = 2000)
    {
        return _idleEvent.Wait(timeoutMs);
    }

    private void EnqueueUpdate(bool iconDirty, bool tipDirty, bool forceAdd)
    {
        IntPtr icon = _currentHIcon;
        string tip = _tooltip;

        lock (_mailboxLock)
        {
            if (_stopRequested)
            {
                return;
            }

            if (_hasPendingUpdate)
            {
                _pendingUpdate.HIcon = icon;
                _pendingUpdate.Tooltip = tip;
                _pendingUpdate.IconDirty |= iconDirty;
                _pendingUpdate.TipDirty |= tipDirty;
                _pendingUpdate.ForceAdd |= forceAdd;
            }
            else
            {
                _pendingUpdate = new PendingTrayUpdate
                {
                    HIcon = icon,
                    Tooltip = tip,
                    IconDirty = iconDirty,
                    TipDirty = tipDirty,
                    ForceAdd = forceAdd
                };
                _hasPendingUpdate = true;
            }

            _idleEvent.Reset();

            if (_workerThread == null)
            {
                _workerThread = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = "EarTrumpetNext.TrayIpcWorker"
                };
                _workerThread.Start();
            }

            _workSignal.Set();
        }
    }

    private void WorkerLoop()
    {
        bool workerAdded = false;
        int retryCount = 0;
        bool hasLastState = false;
        IntPtr lastHIcon = IntPtr.Zero;
        string lastTooltip = "EarTrumpetNext";

        try
        {
            while (true)
            {
                PendingTrayUpdate update = default;
                bool hasWork = false;
                bool shouldStop;

                lock (_mailboxLock)
                {
                    shouldStop = _stopRequested;
                    if (!shouldStop && _hasPendingUpdate)
                    {
                        update = _pendingUpdate;
                        _pendingUpdate = default;
                        _hasPendingUpdate = false;
                        hasWork = true;
                    }
                    else if (!shouldStop)
                    {
                        _idleEvent.Set();
                    }
                }

                if (shouldStop)
                {
                    break;
                }

                if (!hasWork)
                {
                    if (!workerAdded && hasLastState && retryCount < MaxAddRetries)
                    {
                        bool signaled = _workSignal.WaitOne(_retryIntervalMs);
                        if (signaled)
                        {
                            continue;
                        }

                        lock (_mailboxLock)
                        {
                            if (_stopRequested || _hasPendingUpdate)
                            {
                                continue;
                            }
                            _idleEvent.Reset();
                        }

                        retryCount++;
                        workerAdded = ExecuteShellAdd(lastHIcon, lastTooltip);
                        Volatile.Write(ref _added, workerAdded);
                        if (workerAdded)
                        {
                            retryCount = 0;
                        }
                        continue;
                    }

                    _workSignal.WaitOne();
                    continue;
                }

                hasLastState = true;
                string tooltip = update.Tooltip ?? "EarTrumpetNext";
                lastHIcon = update.HIcon;
                lastTooltip = tooltip;

                bool doAdd = update.ForceAdd || !workerAdded;
                if (doAdd)
                {
                    if (update.ForceAdd)
                    {
                        retryCount = 0;
                    }

                    workerAdded = ExecuteShellAdd(update.HIcon, tooltip);
                    Volatile.Write(ref _added, workerAdded);
                    if (workerAdded)
                    {
                        retryCount = 0;
                    }
                }
                else
                {
                    uint flags = 0;
                    if (update.TipDirty)
                    {
                        flags |= NifTip;
                    }
                    if (update.IconDirty && update.HIcon != IntPtr.Zero)
                    {
                        flags |= NifIcon;
                    }

                    if (flags == 0)
                    {
                        continue;
                    }

                    bool ok = ExecuteShellModify(flags, update.HIcon, tooltip);
                    if (!ok)
                    {
                        // Explorer may have restarted — fall back to NIM_ADD with full flags
                        retryCount = 0;
                        workerAdded = ExecuteShellAdd(update.HIcon, tooltip);
                        Volatile.Write(ref _added, workerAdded);
                    }
                }
            }

            if (workerAdded)
            {
                var deleteData = new NotifyIconData
                {
                    CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                    HWnd = _hwnd,
                    UId = 1
                };
                _shellNotifyIcon(NimDelete, ref deleteData);
                Volatile.Write(ref _added, false);
            }
        }
        finally
        {
            _idleEvent.Set();
        }
    }

    private bool ExecuteShellAdd(IntPtr hIcon, string tooltip)
    {
        uint flags = NifMessage | NifTip;
        if (hIcon != IntPtr.Zero)
        {
            flags |= NifIcon;
        }

        var data = new NotifyIconData
        {
            CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            HWnd = _hwnd,
            UId = 1,
            UFlags = flags,
            UCallbackMessage = WmAppCallback,
            HIcon = hIcon
        };
        SetTip(ref data, tooltip);
        return _shellNotifyIcon(NimAdd, ref data);
    }

    private bool ExecuteShellModify(uint flags, IntPtr hIcon, string tooltip)
    {
        var data = new NotifyIconData
        {
            CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            HWnd = _hwnd,
            UId = 1,
            UFlags = flags,
            HIcon = (flags & NifIcon) != 0 ? hIcon : IntPtr.Zero
        };
        if ((flags & NifTip) != 0)
        {
            SetTip(ref data, tooltip);
        }
        return _shellNotifyIcon(NimModify, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            // Explorer restarted: restore tray icon automatically!
            HandleTaskbarCreated();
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
        IntPtr icon = GetOrCreateHIcon(bucket, isLightTaskbar);
        if (icon != IntPtr.Zero)
        {
            _currentHIcon = icon;
        }
    }

    private IntPtr GetOrCreateHIcon(int bucket, bool isLightTaskbar)
    {
        int cacheIndex = bucket + (isLightTaskbar ? 4 : 0);
        IntPtr cached = _iconCache[cacheIndex];
        if (cached != IntPtr.Zero)
        {
            return cached;
        }

        IntPtr created = _createSpeakerIcon(bucket, isLightTaskbar);
        if (created != IntPtr.Zero)
        {
            _iconCache[cacheIndex] = created;
        }
        return created;
    }

    private void EnsureFallbackIconIfNeeded()
    {
        if (_currentHIcon != IntPtr.Zero)
        {
            return;
        }

        // System shared IDI_APPLICATION icon (do not DestroyIcon shared handles)
        IntPtr fallback = _loadFallbackIcon();
        if (fallback != IntPtr.Zero)
        {
            _currentHIcon = fallback;
        }
    }

    private static IntPtr LoadFallbackIcon() => LoadIconW(IntPtr.Zero, (IntPtr)32512);

    internal static int GetVolumeBucket(float volume, bool isMuted)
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

    internal static unsafe string GetTip(in NotifyIconData data)
    {
        fixed (char* src = data.SzTip)
        {
            var span = new ReadOnlySpan<char>(src, 128);
            int nullIndex = span.IndexOf('\0');
            return nullIndex >= 0 ? new string(span[..nullIndex]) : new string(span);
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

        Thread? workerToJoin;
        lock (_mailboxLock)
        {
            _stopRequested = true;
            _hasPendingUpdate = false;
            _pendingUpdate = default;
            workerToJoin = _workerThread;
            _workSignal.Set();
        }

        bool workerExited = workerToJoin == null || workerToJoin.Join(_disposeTimeoutMs);

        for (int i = 0; i < _iconCache.Length; i++)
        {
            IntPtr cached = _iconCache[i];
            if (cached != IntPtr.Zero)
            {
                _destroyIcon(cached);
                _iconCache[i] = IntPtr.Zero;
            }
        }
        _currentHIcon = IntPtr.Zero;
        Volatile.Write(ref _added, false);

        if (_messageWindow != null)
        {
            _messageWindow.RemoveHook(WndProc);
            _messageWindow.Dispose();
        }

        if (workerExited)
        {
            _workSignal.Dispose();
            _idleEvent.Dispose();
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
