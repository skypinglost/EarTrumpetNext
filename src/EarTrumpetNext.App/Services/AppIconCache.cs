using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EarTrumpetNext.App.Services;

public sealed class AppIconCache
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint CoInitApartmentThreaded = 0x2;
    private const int MaxCacheEntries = 128;
    internal static readonly TimeSpan FailureRetryTtl = TimeSpan.FromSeconds(30);
    internal const int MaxFailureRetries = 3;
    private static readonly TimeSpan ShellWorkerIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly ShellFallbackStaWorker ShellFallbackWorker = new(ShellWorkerIdleTimeout);

    private sealed record CacheEntry(
        ImageSource? Icon,
        DateTime CachedAtUtc,
        long LastAccessTicks,
        int FailureCount,
        DateTime NextRetryUtc);

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ImageSource?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _concurrencyGate = new(4, 4);
    private readonly Func<string, ImageSource?>? _customIconLoader;
    private readonly Func<DateTime> _utcNowProvider;

    public AppIconCache()
        : this(null, null)
    {
    }

    internal AppIconCache(Func<string, ImageSource?>? iconLoader, Func<DateTime>? utcNowProvider = null)
    {
        _customIconLoader = iconLoader;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public ImageSource? TryGetCachedIcon(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        if (_cache.TryGetValue(executablePath, out var entry))
        {
            var now = _utcNowProvider();
            if (entry.Icon != null || entry.NextRetryUtc == DateTime.MaxValue || now < entry.NextRetryUtc)
            {
                _cache[executablePath] = entry with { LastAccessTicks = now.Ticks };
                return entry.Icon;
            }
        }

        return null;
    }

    public bool ShouldRetryLoad(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        if (!_cache.TryGetValue(executablePath, out var entry))
        {
            return true;
        }

        return entry.Icon == null &&
               entry.NextRetryUtc != DateTime.MaxValue &&
               _utcNowProvider() >= entry.NextRetryUtc;
    }

    public Task<ImageSource?> GetIconAsync(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return Task.FromResult<ImageSource?>(null);
        }

        if (_cache.TryGetValue(executablePath, out var entry))
        {
            var now = _utcNowProvider();
            if (entry.Icon != null || entry.NextRetryUtc == DateTime.MaxValue || now < entry.NextRetryUtc)
            {
                _cache[executablePath] = entry with { LastAccessTicks = now.Ticks };
                return Task.FromResult(entry.Icon);
            }
        }

        // R10: Register a unique TCS before starting background work, and remove by exact (key, value) pair
        // in finally so fast completion can never outrace dictionary insertion or remove another request.
        var candidate = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = _inFlight.GetOrAdd(executablePath, candidate);
        if (!ReferenceEquals(active, candidate))
        {
            return active.Task;
        }

        _ = LoadAndCompleteAsync(executablePath, candidate);
        return candidate.Task;
    }

    private async Task LoadAndCompleteAsync(string path, TaskCompletionSource<ImageSource?> tcs)
    {
        try
        {
            await _concurrencyGate.WaitAsync().ConfigureAwait(false);
            try
            {
                ImageSource? icon;
                try
                {
                    icon = await LoadIconAsyncCore(path).ConfigureAwait(false);
                }
                catch
                {
                    icon = null;
                }

                EvictIfNeeded();
                var now = _utcNowProvider();
                _cache[path] = icon != null
                    ? new CacheEntry(icon, now, now.Ticks, 0, DateTime.MaxValue)
                    : CreateFailureEntry(path, now);
                tcs.TrySetResult(icon);
            }
            finally
            {
                _concurrencyGate.Release();
            }
        }
        catch
        {
            tcs.TrySetResult(null);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, TaskCompletionSource<ImageSource?>>(path, tcs));
        }
    }

    private CacheEntry CreateFailureEntry(string path, DateTime now)
    {
        int previousFailures = _cache.TryGetValue(path, out var existing) && existing.Icon == null
            ? existing.FailureCount
            : 0;
        int failureCount = previousFailures + 1;
        DateTime nextRetryUtc = ComputeNextRetryUtc(now, failureCount);
        return new CacheEntry(null, now, now.Ticks, failureCount, nextRetryUtc);
    }

    private static DateTime ComputeNextRetryUtc(DateTime now, int failureCount)
    {
        if (failureCount > MaxFailureRetries)
        {
            return DateTime.MaxValue;
        }

        var delay = TimeSpan.FromTicks(FailureRetryTtl.Ticks << (failureCount - 1));
        return delay >= DateTime.MaxValue - now ? DateTime.MaxValue : now + delay;
    }

    private void EvictIfNeeded()
    {
        if (_cache.Count < MaxCacheEntries)
        {
            return;
        }

        int toRemove = Math.Max(1, MaxCacheEntries / 4);
        var oldestKeys = _cache
            .OrderBy(kv => kv.Value.LastAccessTicks)
            .Take(toRemove)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var key in oldestKeys)
        {
            _cache.TryRemove(key, out _);
        }
    }

    private async Task<ImageSource?> LoadIconAsyncCore(string path)
    {
        if (_customIconLoader != null)
        {
            return await Task.Run(() => _customIconLoader(path)).ConfigureAwait(false);
        }

        var (exists, extracted) = await Task.Run(() =>
        {
            if (!File.Exists(path))
            {
                return (false, (ImageSource?)null);
            }

            // Fast, pure Win32 icon extraction without COM/STA requirements.
            return (true, TryExtractIconEx(path));
        }).ConfigureAwait(false);

        if (!exists)
        {
            return null;
        }

        if (extracted != null)
        {
            return extracted;
        }

        // Fallback to SHGetFileInfoW on a lazy reusable STA worker without blocking a ThreadPool worker.
        return await ShellFallbackWorker.EnqueueAsync(path).ConfigureAwait(false);
    }

    private static ImageSource? TryExtractIconEx(string path)
    {
        var largeIcons = new IntPtr[1];
        uint count = ExtractIconExW(path, 0, largeIcons, null, 1);
        IntPtr hIcon = largeIcons[0];
        if (hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (count == 0 || count == uint.MaxValue)
            {
                return null;
            }

            return CreateBitmapSourceFromHIcon(hIcon);
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static ImageSource? LoadIconWithShGetFileInfoCore(string path)
    {
        var shfi = new ShFileInfo();
        IntPtr res = SHGetFileInfoW(path, 0, ref shfi, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiIcon | ShgfiLargeIcon);
        if (shfi.HIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (res == IntPtr.Zero)
            {
                return null;
            }

            return CreateBitmapSourceFromHIcon(shfi.HIcon);
        }
        finally
        {
            DestroyIcon(shfi.HIcon);
        }
    }

    private sealed class ShellFallbackStaWorker
    {
        private readonly record struct WorkItem(string Path, TaskCompletionSource<ImageSource?> Completion);

        private readonly object _sync = new();
        private readonly Queue<WorkItem> _queue = new();
        private readonly TimeSpan _idleTimeout;
        private Thread? _workerThread;

        public ShellFallbackStaWorker(TimeSpan idleTimeout)
        {
            _idleTimeout = idleTimeout;
        }

        public Task<ImageSource?> EnqueueAsync(string path)
        {
            var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Thread? threadToStart = null;

            lock (_sync)
            {
                _queue.Enqueue(new WorkItem(path, tcs));
                if (_workerThread == null)
                {
                    var thread = new Thread(RunWorkerLoop)
                    {
                        IsBackground = true,
                        Name = "EarTrumpetNext.IconShellFallback"
                    };
                    thread.SetApartmentState(ApartmentState.STA);
                    _workerThread = thread;
                    threadToStart = thread;
                }
                else
                {
                    Monitor.Pulse(_sync);
                }
            }

            if (threadToStart != null)
            {
                try
                {
                    threadToStart.Start();
                }
                catch
                {
                    List<WorkItem>? failed = null;
                    lock (_sync)
                    {
                        if (ReferenceEquals(_workerThread, threadToStart))
                        {
                            _workerThread = null;
                            if (_queue.Count > 0)
                            {
                                failed = new List<WorkItem>(_queue.Count);
                                while (_queue.Count > 0)
                                {
                                    failed.Add(_queue.Dequeue());
                                }
                            }
                        }
                    }

                    if (failed != null)
                    {
                        foreach (var item in failed)
                        {
                            item.Completion.TrySetResult(null);
                        }
                    }
                }
            }

            return tcs.Task;
        }

        private void RunWorkerLoop()
        {
            int hr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
            bool shouldUninitialize = hr >= 0;
            try
            {
                while (true)
                {
                    WorkItem item;
                    lock (_sync)
                    {
                        if (_queue.Count == 0)
                        {
                            long deadlineTicks = Environment.TickCount64 + (long)_idleTimeout.TotalMilliseconds;
                            while (_queue.Count == 0)
                            {
                                long remainingMs = deadlineTicks - Environment.TickCount64;
                                if (remainingMs <= 0)
                                {
                                    if (ReferenceEquals(_workerThread, Thread.CurrentThread))
                                    {
                                        _workerThread = null;
                                    }
                                    return;
                                }

                                Monitor.Wait(_sync, (int)Math.Min(remainingMs, int.MaxValue));
                            }
                        }

                        item = _queue.Dequeue();
                    }

                    ImageSource? result = null;
                    try
                    {
                        result = LoadIconWithShGetFileInfoCore(item.Path);
                    }
                    catch
                    {
                        result = null;
                    }

                    item.Completion.TrySetResult(result);
                }
            }
            finally
            {
                List<WorkItem>? stranded = null;
                lock (_sync)
                {
                    if (ReferenceEquals(_workerThread, Thread.CurrentThread))
                    {
                        _workerThread = null;
                        if (_queue.Count > 0)
                        {
                            stranded = new List<WorkItem>(_queue.Count);
                            while (_queue.Count > 0)
                            {
                                stranded.Add(_queue.Dequeue());
                            }
                        }
                    }
                }

                if (stranded != null)
                {
                    foreach (var item in stranded)
                    {
                        item.Completion.TrySetResult(null);
                    }
                }

                if (shouldUninitialize)
                {
                    CoUninitialize();
                }
            }
        }
    }

    private static ImageSource? CreateBitmapSourceFromHIcon(IntPtr hIcon)
    {
        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(32, 32));
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr HIcon;
        public int IIcon;
        public uint DwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string SzDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string SzTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, [Out] IntPtr[]? phiconLarge, [Out] IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
