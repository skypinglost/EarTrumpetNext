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
    private static readonly object ShellFallbackLock = new();

    private sealed record CacheEntry(ImageSource? Icon, DateTime CachedAtUtc, long LastAccessTicks);

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ImageSource?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _concurrencyGate = new(4, 4);
    private readonly Func<string, ImageSource?> _iconLoader;

    public AppIconCache()
        : this(LoadIcon)
    {
    }

    internal AppIconCache(Func<string, ImageSource?> iconLoader)
    {
        _iconLoader = iconLoader ?? LoadIcon;
    }

    public ImageSource? TryGetCachedIcon(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        if (_cache.TryGetValue(executablePath, out var entry))
        {
            if (entry.Icon != null || (DateTime.UtcNow - entry.CachedAtUtc) < FailureRetryTtl)
            {
                _cache[executablePath] = entry with { LastAccessTicks = DateTime.UtcNow.Ticks };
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

        return entry.Icon == null && (DateTime.UtcNow - entry.CachedAtUtc) >= FailureRetryTtl;
    }

    public Task<ImageSource?> GetIconAsync(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return Task.FromResult<ImageSource?>(null);
        }

        if (_cache.TryGetValue(executablePath, out var entry))
        {
            if (entry.Icon != null || (DateTime.UtcNow - entry.CachedAtUtc) < FailureRetryTtl)
            {
                _cache[executablePath] = entry with { LastAccessTicks = DateTime.UtcNow.Ticks };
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
                var icon = await Task.Run(() => _iconLoader(path)).ConfigureAwait(false);
                EvictIfNeeded();
                var now = DateTime.UtcNow;
                _cache[path] = new CacheEntry(icon, now, now.Ticks);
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

    private static ImageSource? LoadIcon(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        // Fast, pure Win32 icon extraction without COM/STA requirements.
        var extracted = TryExtractIconEx(path);
        if (extracted != null)
        {
            return extracted;
        }

        // Fallback to SHGetFileInfoW on a serialized STA thread to avoid MTA concurrency failures.
        return LoadIconViaShellFallback(path);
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

    private static ImageSource? LoadIconViaShellFallback(string path)
    {
        lock (ShellFallbackLock)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                return LoadIconWithShGetFileInfoCore(path);
            }

            ImageSource? result = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    result = LoadIconWithShGetFileInfoCore(path);
                }
                catch
                {
                    result = null;
                }
            })
            {
                IsBackground = true,
                Name = "EarTrumpetNext.IconShellFallback"
            };
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            return result;
        }
    }

    private static ImageSource? LoadIconWithShGetFileInfoCore(string path)
    {
        int hr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
        bool shouldUninitialize = hr >= 0;
        try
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
        finally
        {
            if (shouldUninitialize)
            {
                CoUninitialize();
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
