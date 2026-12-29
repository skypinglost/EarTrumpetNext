using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EarTrumpetNext.App.Services;

public sealed partial class AppIconCache
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    internal const int MaxCacheEntries = 128;
    private static readonly ShellFallbackStaWorker ShellFallback = new();

    internal sealed record CacheEntry(ImageSource? Icon, long LastAccessTicks, int FailureCount, DateTime NextRetryUtc)
    {
        public bool CanRetry(DateTime now) =>
            Icon == null && NextRetryUtc != DateTime.MaxValue && now >= NextRetryUtc;
    }

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ImageSource?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _concurrencyGate = new(4, 4);
    private readonly Func<string, Task<ImageSource?>> _iconLoader;
    private readonly Func<DateTime> _utcNow;

    public AppIconCache()
        : this(null)
    {
    }

    internal AppIconCache(Func<string, ImageSource?>? iconLoader, Func<DateTime>? utcNow = null)
    {
        _iconLoader = iconLoader == null ? LoadIconAsync : path => Task.FromResult(iconLoader(path));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    internal CacheEntry? GetEntry(string path) => _cache.GetValueOrDefault(path);

    private ImageSource? ReadIcon(string path, CacheEntry entry)
    {
        if (entry.Icon != null)
        {
            _cache.TryUpdate(path, entry with { LastAccessTicks = _utcNow().Ticks }, entry);
        }

        return entry.Icon;
    }

    public ImageSource? TryGetCachedIcon(string? executablePath)
    {
        return !string.IsNullOrWhiteSpace(executablePath) && GetEntry(executablePath) is { } entry
            ? ReadIcon(executablePath, entry)
            : null;
    }

    public bool ShouldRetryLoad(string? executablePath) =>
        !string.IsNullOrWhiteSpace(executablePath) && (GetEntry(executablePath)?.CanRetry(_utcNow()) ?? true);

    public Task<ImageSource?> GetIconAsync(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return Task.FromResult<ImageSource?>(null);
        }

        if (GetEntry(executablePath) is { } entry && !entry.CanRetry(_utcNow()))
        {
            return Task.FromResult(ReadIcon(executablePath, entry));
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
        ImageSource? icon = null;
        try
        {
            // A previous load may have finished between the lookup and registration.
            var previous = GetEntry(path);
            if (previous != null && !previous.CanRetry(_utcNow()))
            {
                icon = ReadIcon(path, previous);
                return;
            }

            await _concurrencyGate.WaitAsync().ConfigureAwait(false);
            try
            {
                icon = await Task.Run(() => _iconLoader(path)).ConfigureAwait(false);
            }
            catch
            {
                // A throwing loader follows the same backoff as a missing icon.
                icon = null;
            }
            finally
            {
                _concurrencyGate.Release();
            }

            if (!_cache.ContainsKey(path))
            {
                EvictIfNeeded();
            }

            var now = _utcNow();
            int failures = icon == null ? (previous?.FailureCount ?? 0) + 1 : 0;
            var nextRetry = failures switch
            {
                0 => DateTime.MinValue,
                1 => now.AddSeconds(30),
                2 => now.AddSeconds(60),
                3 => now.AddSeconds(120),
                _ => DateTime.MaxValue
            };
            _cache[path] = new CacheEntry(icon, now.Ticks, failures, nextRetry);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, TaskCompletionSource<ImageSource?>>(path, tcs));
            tcs.TrySetResult(icon);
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

    private static async Task<ImageSource?> LoadIconAsync(string path)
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
        return await ShellFallback.RunAsync(() => LoadIconWithShGetFileInfoCore(path)).ConfigureAwait(false);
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
            return res == IntPtr.Zero ? null : CreateBitmapSourceFromHIcon(shfi.HIcon);
        }
        finally
        {
            DestroyIcon(shfi.HIcon);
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
    private unsafe struct ShFileInfo
    {
        public IntPtr HIcon;
        public int IIcon;
        public uint DwAttributes;
        public fixed char SzDisplayName[260];
        public fixed char SzTypeName[80];
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconExW(string lpszFile, int nIconIndex, [Out] IntPtr[]? phiconLarge, [Out] IntPtr[]? phiconSmall, uint nIcons);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr hIcon);
}

internal sealed partial class ShellFallbackStaWorker
{
    private const uint CoInitApartmentThreaded = 0x2;
    private readonly TimeSpan _idleTimeout;
    private readonly Queue<Action<int>> _queue = new();
    private bool _running;

    internal ShellFallbackStaWorker(TimeSpan? idleTimeout = null)
    {
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(30);
        if (_idleTimeout <= TimeSpan.Zero || _idleTimeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        }
    }

    internal Task<T> RunAsync<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_queue)
        {
            if (!_running)
            {
                var thread = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "EarTrumpetNext.IconShellFallback"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                _running = true;
            }

            _queue.Enqueue(hr =>
            {
                try
                {
                    Marshal.ThrowExceptionForHR(hr);
                    completion.SetResult(work());
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            });
            Monitor.Pulse(_queue);
        }

        return completion.Task;
    }

    private void Run()
    {
        int hr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
        try
        {
            while (true)
            {
                Action<int>? request;
                lock (_queue)
                {
                    if (_queue.Count == 0)
                    {
                        Monitor.Wait(_queue, _idleTimeout);
                    }

                    // Check for late arrivals and retire under the same lock as enqueue.
                    if (!_queue.TryDequeue(out request))
                    {
                        _running = false;
                        return;
                    }
                }

                request(hr);
            }
        }
        finally
        {
            if (hr >= 0)
            {
                CoUninitialize();
            }
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();
}
