using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace EarTrumpetNext.Audio.Services;

internal sealed record ResolvedProcessInfo(
    string DisplayName,
    string ProcessName,
    string? ExecutablePath,
    string? PackageFamilyName,
    long CreationTimeUtcTicks);

internal sealed class ProcessInfoResolver
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;
    private const int MaxIndirectStringCacheEntries = 512;
    internal const long DefaultFallbackCacheTtlMs = 30_000;

    private readonly record struct CachedProcessEntry(
        ResolvedProcessInfo Info,
        bool IsFallback,
        long ExpiresAtTick);

    private static readonly ConcurrentDictionary<string, string?> _indirectStringCache = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<int, CachedProcessEntry> _cache = new();
    private readonly Func<int, long>? _processCreationTimeProvider;
    private readonly Func<int, string?>? _fallbackProcessNameProvider;
    private readonly Func<long> _tickProvider;
    private readonly long _fallbackCacheTtlMs;
    private int _resolveCallCount;

    internal int ResolveCallCount => Volatile.Read(ref _resolveCallCount);

    public ProcessInfoResolver(
        Func<int, long>? processCreationTimeProvider = null,
        Func<int, string?>? fallbackProcessNameProvider = null,
        Func<long>? tickProvider = null,
        long fallbackCacheTtlMs = DefaultFallbackCacheTtlMs)
    {
        _processCreationTimeProvider = processCreationTimeProvider;
        _fallbackProcessNameProvider = fallbackProcessNameProvider;
        _tickProvider = tickProvider ?? (() => Environment.TickCount64);
        _fallbackCacheTtlMs = fallbackCacheTtlMs > 0 ? fallbackCacheTtlMs : DefaultFallbackCacheTtlMs;
    }

    public ResolvedProcessInfo Resolve(int processId, string? sessionDisplayName, bool isSystemSounds)
    {
        Interlocked.Increment(ref _resolveCallCount);

        if (isSystemSounds)
        {
            return new ResolvedProcessInfo("系统声音", "SystemSounds", null, null, 0);
        }

        // R9: Non-system-sounds sessions with PID 0 (e.g. failed GetProcessId) must NEVER be labeled "系统声音"
        if (processId <= 0)
        {
            string? resolvedSessionName = ResolveIndirectString(sessionDisplayName);
            string fallbackName = !string.IsNullOrWhiteSpace(resolvedSessionName) ? resolvedSessionName : "未知应用";
            return new ResolvedProcessInfo(fallbackName, "Unknown", null, null, 0);
        }

        ResolvedProcessInfo processInfo;
        if (_processCreationTimeProvider != null)
        {
            long liveCreationTime = _processCreationTimeProvider(processId);
            if (liveCreationTime != 0)
            {
                if (_cache.TryGetValue(processId, out var cached) &&
                    !cached.IsFallback &&
                    cached.Info.CreationTimeUtcTicks == liveCreationTime)
                {
                    return ApplySessionDisplayName(cached.Info, sessionDisplayName);
                }

                var (exePath, packageFamilyName, _) = QueryProcessIdentity(processId);
                processInfo = BuildProcessInfo(processId, exePath, packageFamilyName, liveCreationTime);
                _cache[processId] = new CachedProcessEntry(processInfo, IsFallback: false, ExpiresAtTick: 0);
            }
            else
            {
                processInfo = ResolveOrCacheFallback(processId);
            }
        }
        else
        {
            // Reuse a single OpenProcess handle for both cache validation and cache-miss identity queries.
            IntPtr handle = TryOpenProcessQueryHandle(processId);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    long liveCreationTime = TryGetProcessCreationTimeFromHandle(handle);
                    if (liveCreationTime != 0 &&
                        _cache.TryGetValue(processId, out var cached) &&
                        !cached.IsFallback &&
                        cached.Info.CreationTimeUtcTicks == liveCreationTime)
                    {
                        return ApplySessionDisplayName(cached.Info, sessionDisplayName);
                    }

                    var (exePath, packageFamilyName) = QueryProcessIdentityFromHandle(handle);
                    processInfo = BuildProcessInfo(processId, exePath, packageFamilyName, liveCreationTime);
                    if (liveCreationTime != 0)
                    {
                        _cache[processId] = new CachedProcessEntry(processInfo, IsFallback: false, ExpiresAtTick: 0);
                    }
                    else
                    {
                        long now = _tickProvider();
                        _cache[processId] = new CachedProcessEntry(processInfo, IsFallback: true, ExpiresAtTick: now + _fallbackCacheTtlMs);
                    }
                }
                finally
                {
                    CloseProcessHandle(handle);
                }
            }
            else
            {
                processInfo = ResolveOrCacheFallback(processId);
            }
        }

        return ApplySessionDisplayName(processInfo, sessionDisplayName);
    }

    internal static ResolvedProcessInfo ApplySessionDisplayName(ResolvedProcessInfo processInfo, string? sessionDisplayName)
    {
        if (processInfo.ProcessName == "SystemSounds")
        {
            return processInfo;
        }

        string? resolvedSessionName = ResolveIndirectString(sessionDisplayName);
        if (!string.IsNullOrWhiteSpace(resolvedSessionName) &&
            !string.Equals(processInfo.DisplayName, resolvedSessionName, StringComparison.Ordinal))
        {
            return processInfo with { DisplayName = resolvedSessionName };
        }

        return processInfo;
    }

    private ResolvedProcessInfo ResolveOrCacheFallback(int processId)
    {
        long now = _tickProvider();
        if (_cache.TryGetValue(processId, out var cached) &&
            cached.IsFallback &&
            now < cached.ExpiresAtTick)
        {
            return cached.Info;
        }

        var fallbackInfo = BuildProcessInfo(processId, exePath: null, packageFamilyName: null, creationTime: 0);
        _cache[processId] = new CachedProcessEntry(fallbackInfo, IsFallback: true, ExpiresAtTick: now + _fallbackCacheTtlMs);
        return fallbackInfo;
    }

    private ResolvedProcessInfo BuildProcessInfo(int processId, string? exePath, string? packageFamilyName, long creationTime)
    {
        string processName = string.Empty;
        string? fileDescription = null;

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            processName = Path.GetFileNameWithoutExtension(exePath);
            fileDescription = TryGetFileDescription(exePath);
        }

        if (string.IsNullOrWhiteSpace(processName))
        {
            processName = ResolveFallbackProcessName(processId);
        }

        string defaultDisplayName = !string.IsNullOrWhiteSpace(fileDescription)
            ? fileDescription
            : FormatProcessName(processName);

        return new ResolvedProcessInfo(defaultDisplayName, processName, exePath, packageFamilyName, creationTime);
    }

    private string ResolveFallbackProcessName(int processId)
    {
        if (_fallbackProcessNameProvider != null)
        {
            string? provided = _fallbackProcessNameProvider(processId);
            return !string.IsNullOrWhiteSpace(provided) ? provided : $"PID {processId}";
        }

        try
        {
            using var proc = Process.GetProcessById(processId);
            return proc.ProcessName;
        }
        catch
        {
            return $"PID {processId}";
        }
    }

    public void Prune(HashSet<int> activeProcessIds)
    {
        foreach (int pid in _cache.Keys)
        {
            if (!activeProcessIds.Contains(pid))
            {
                _cache.TryRemove(pid, out _);
            }
        }
    }

    public static string? ResolveIndirectString(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        if (!input.StartsWith('@'))
        {
            return input.Trim();
        }

        if (_indirectStringCache.TryGetValue(input, out var cached))
        {
            return cached;
        }

        string? resolved = LoadIndirectStringCore(input);
        if (_indirectStringCache.Count < MaxIndirectStringCacheEntries)
        {
            _indirectStringCache.TryAdd(input, resolved);
        }

        return resolved;
    }

    private static string? LoadIndirectStringCore(string input)
    {
        var buffer = new StringBuilder(512);
        int hr = SHLoadIndirectString(input, buffer, (uint)buffer.Capacity, IntPtr.Zero);
        if (hr == 0)
        {
            string result = buffer.ToString().Trim();
            return string.IsNullOrWhiteSpace(result) ? null : result;
        }

        return null;
    }

    internal static IntPtr TryOpenProcessQueryHandle(int processId)
    {
        if (processId <= 0)
        {
            return IntPtr.Zero;
        }

        return OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
    }

    internal static long TryGetProcessCreationTimeFromHandle(IntPtr processHandle)
    {
        if (processHandle == IntPtr.Zero)
        {
            return 0;
        }

        return GetProcessTimes(processHandle, out long creation, out _, out _, out _) ? creation : 0;
    }

    internal static void CloseProcessHandle(IntPtr processHandle)
    {
        if (processHandle != IntPtr.Zero)
        {
            CloseHandle(processHandle);
        }
    }

    internal static long TryGetProcessCreationTime(int processId)
    {
        IntPtr handle = TryOpenProcessQueryHandle(processId);
        if (handle == IntPtr.Zero)
        {
            return 0;
        }

        try
        {
            return TryGetProcessCreationTimeFromHandle(handle);
        }
        finally
        {
            CloseProcessHandle(handle);
        }
    }

    private static (string? ExePath, string? PackageFamilyName, long CreationTime) QueryProcessIdentity(int processId)
    {
        IntPtr handle = TryOpenProcessQueryHandle(processId);
        if (handle == IntPtr.Zero)
        {
            return (null, null, 0);
        }

        try
        {
            var (exePath, packageFamilyName) = QueryProcessIdentityFromHandle(handle);
            long creation = TryGetProcessCreationTimeFromHandle(handle);
            return (exePath, packageFamilyName, creation);
        }
        finally
        {
            CloseProcessHandle(handle);
        }
    }

    private static (string? ExePath, string? PackageFamilyName) QueryProcessIdentityFromHandle(IntPtr handle)
    {
        string? exePath = null;
        var buffer = new StringBuilder(1024);
        uint size = (uint)buffer.Capacity;
        if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
        {
            exePath = buffer.ToString(0, (int)size);
        }

        string? packageFamilyName = TryGetPackageFamilyName(handle);
        return (exePath, packageFamilyName);
    }

    private static string? TryGetPackageFamilyName(IntPtr processHandle)
    {
        try
        {
            uint length = 0;
            int err = GetPackageFamilyName(processHandle, ref length, null);
            if (err != ErrorInsufficientBuffer || length == 0)
            {
                return null;
            }

            var sb = new StringBuilder((int)length);
            err = GetPackageFamilyName(processHandle, ref length, sb);
            if (err == 0 && sb.Length > 0)
            {
                return sb.ToString();
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetFileDescription(string exePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(info.FileDescription))
            {
                return info.FileDescription.Trim();
            }

            if (!string.IsNullOrWhiteSpace(info.ProductName))
            {
                return info.ProductName.Trim();
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatProcessName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "未知应用";
        }

        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(IntPtr hProcess, ref uint packageFamilyNameLength, StringBuilder? packageFamilyName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, uint cchOutBuf, IntPtr ppvReserved);
}
