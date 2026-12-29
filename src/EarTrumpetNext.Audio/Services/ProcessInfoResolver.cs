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
    internal const int MaxIndirectStringCacheEntries = 256;

    private static readonly ConcurrentDictionary<string, string?> IndirectStringCache = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<int, ResolvedProcessInfo> _cache = new();
    private readonly Func<int, long>? _processCreationTimeProvider;
    private readonly Func<int, IntPtr> _openProcessQueryHandle;
    private readonly Func<IntPtr, long> _getProcessCreationTimeFromHandle;
    private readonly Func<IntPtr, (string? ExePath, string? PackageFamilyName)> _queryProcessIdentityFromHandle;
    private readonly Action<IntPtr> _closeProcessHandle;

    public ProcessInfoResolver(Func<int, long>? processCreationTimeProvider = null)
        : this(processCreationTimeProvider, null, null, null, null)
    {
    }

    internal ProcessInfoResolver(
        Func<int, long>? processCreationTimeProvider,
        Func<int, IntPtr>? openProcessQueryHandle,
        Func<IntPtr, long>? getProcessCreationTimeFromHandle,
        Func<IntPtr, (string? ExePath, string? PackageFamilyName)>? queryProcessIdentityFromHandle,
        Action<IntPtr>? closeProcessHandle)
    {
        _processCreationTimeProvider = processCreationTimeProvider;
        _openProcessQueryHandle = openProcessQueryHandle ?? TryOpenProcessQueryHandle;
        _getProcessCreationTimeFromHandle = getProcessCreationTimeFromHandle ?? TryGetProcessCreationTimeFromHandle;
        _queryProcessIdentityFromHandle = queryProcessIdentityFromHandle ?? QueryProcessIdentityFromHandle;
        _closeProcessHandle = closeProcessHandle ?? CloseProcessHandle;
    }

    public ResolvedProcessInfo Resolve(int processId, string? sessionDisplayName, bool isSystemSounds)
    {
        if (isSystemSounds)
        {
            return new ResolvedProcessInfo("系统声音", "SystemSounds", null, null, 0);
        }

        string? resolvedSessionName = ResolveIndirectString(sessionDisplayName);

        // R9: Non-system-sounds sessions with PID 0 (e.g. failed GetProcessId) must NEVER be labeled "系统声音"
        if (processId <= 0)
        {
            string fallbackName = !string.IsNullOrWhiteSpace(resolvedSessionName) ? resolvedSessionName : "未知应用";
            return new ResolvedProcessInfo(fallbackName, "Unknown", null, null, 0);
        }

        string? exePath = null;
        string? packageFamilyName = null;
        long creationTime;

        if (_processCreationTimeProvider != null)
        {
            long liveCreationTime = _processCreationTimeProvider(processId);
            if (TryGetCachedProcessInfo(processId, liveCreationTime, resolvedSessionName, out var cachedInfo))
            {
                return cachedInfo;
            }

            (exePath, packageFamilyName, _) = QueryProcessIdentity(processId);
            creationTime = liveCreationTime;
        }
        else
        {
            // Query lightweight process creation time + path/package in a single OpenProcess call
            // when not cached or when validating against PID reuse.
            IntPtr processHandle = _openProcessQueryHandle(processId);
            try
            {
                long liveCreationTime = processHandle != IntPtr.Zero
                    ? _getProcessCreationTimeFromHandle(processHandle)
                    : 0;

                if (TryGetCachedProcessInfo(processId, liveCreationTime, resolvedSessionName, out var cachedInfo))
                {
                    return cachedInfo;
                }

                if (processHandle != IntPtr.Zero)
                {
                    (exePath, packageFamilyName) = _queryProcessIdentityFromHandle(processHandle);
                }

                creationTime = liveCreationTime;
            }
            finally
            {
                _closeProcessHandle(processHandle);
            }
        }

        string processName = string.Empty;
        string? fileDescription = null;

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            processName = Path.GetFileNameWithoutExtension(exePath);
            fileDescription = TryGetFileDescription(exePath);
        }

        if (string.IsNullOrWhiteSpace(processName))
        {
            try
            {
                using var proc = Process.GetProcessById(processId);
                processName = proc.ProcessName;
            }
            catch
            {
                processName = $"PID {processId}";
            }
        }

        string defaultDisplayName = !string.IsNullOrWhiteSpace(fileDescription)
            ? fileDescription
            : FormatProcessName(processName);

        var processInfo = new ResolvedProcessInfo(defaultDisplayName, processName, exePath, packageFamilyName, creationTime);
        if (creationTime != 0)
        {
            _cache[processId] = processInfo;
        }
        else
        {
            _cache.TryRemove(processId, out _);
        }

        if (!string.IsNullOrWhiteSpace(resolvedSessionName) &&
            !string.Equals(processInfo.DisplayName, resolvedSessionName, StringComparison.Ordinal))
        {
            return processInfo with { DisplayName = resolvedSessionName };
        }

        return processInfo;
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
        return ResolveIndirectString(input, LoadIndirectStringNative, IndirectStringCache, MaxIndirectStringCacheEntries);
    }

    internal static string? ResolveIndirectString(
        string? input,
        Func<string, string?> loader,
        ConcurrentDictionary<string, string?> cache,
        int maxEntries = MaxIndirectStringCacheEntries)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        if (!input.StartsWith('@'))
        {
            return input.Trim();
        }

        if (cache.TryGetValue(input, out string? cached))
        {
            return cached;
        }

        string? resolved = loader(input);
        if (maxEntries > 0)
        {
            if (cache.Count >= maxEntries)
            {
                cache.Clear();
            }

            cache[input] = resolved;
        }

        return resolved;
    }

    private bool TryGetCachedProcessInfo(
        int processId,
        long liveCreationTime,
        string? resolvedSessionName,
        out ResolvedProcessInfo info)
    {
        if (liveCreationTime != 0 &&
            _cache.TryGetValue(processId, out var cached) &&
            cached.CreationTimeUtcTicks != 0 &&
            cached.CreationTimeUtcTicks == liveCreationTime)
        {
            info = !string.IsNullOrWhiteSpace(resolvedSessionName) &&
                !string.Equals(cached.DisplayName, resolvedSessionName, StringComparison.Ordinal)
                ? cached with { DisplayName = resolvedSessionName }
                : cached;
            return true;
        }

        info = null!;
        return false;
    }

    private static string? LoadIndirectStringNative(string input)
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

    private static (string? ExePath, string? PackageFamilyName) QueryProcessIdentityFromHandle(IntPtr processHandle)
    {
        if (processHandle == IntPtr.Zero)
        {
            return (null, null);
        }

        string? exePath = null;
        var buffer = new StringBuilder(1024);
        uint size = (uint)buffer.Capacity;
        if (QueryFullProcessImageNameW(processHandle, 0, buffer, ref size) && size > 0)
        {
            exePath = buffer.ToString(0, (int)size);
        }

        string? packageFamilyName = TryGetPackageFamilyName(processHandle);
        return (exePath, packageFamilyName);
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
