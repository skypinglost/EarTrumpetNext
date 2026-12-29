using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace EarTrumpetNext.Audio.Services;

internal sealed record ResolvedProcessInfo(
    string DisplayName,
    string ProcessName,
    string? ExecutablePath,
    string? PackageFamilyName,
    long CreationTimeUtcTicks);

internal sealed partial class ProcessInfoResolver
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;

    private readonly ConcurrentDictionary<int, ResolvedProcessInfo> _cache = new();
    private readonly Func<int, long>? _processCreationTimeProvider;

    public ProcessInfoResolver(Func<int, long>? processCreationTimeProvider = null)
    {
        _processCreationTimeProvider = processCreationTimeProvider;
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

        // Query lightweight process creation time + path/package in a single OpenProcess call
        // when not cached or when validating against PID reuse.
        long liveCreationTime = _processCreationTimeProvider != null
            ? _processCreationTimeProvider(processId)
            : TryGetProcessCreationTime(processId);

        if (liveCreationTime != 0 &&
            _cache.TryGetValue(processId, out var cached) &&
            cached.CreationTimeUtcTicks != 0 &&
            cached.CreationTimeUtcTicks == liveCreationTime)
        {
            if (!string.IsNullOrWhiteSpace(resolvedSessionName) &&
                !string.Equals(cached.DisplayName, resolvedSessionName, StringComparison.Ordinal))
            {
                return cached with { DisplayName = resolvedSessionName };
            }

            return cached;
        }

        var (exePath, packageFamilyName, queriedCreationTime) = QueryProcessIdentity(processId);
        long creationTime = _processCreationTimeProvider != null
            ? liveCreationTime
            : (queriedCreationTime != 0 ? queriedCreationTime : liveCreationTime);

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
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        if (!input.StartsWith('@'))
        {
            return input.Trim();
        }

        Span<char> buffer = stackalloc char[512];
        int hr = SHLoadIndirectString(input, buffer, (uint)buffer.Length, IntPtr.Zero);
        if (hr == 0)
        {
            int nullIndex = buffer.IndexOf('\0');
            ReadOnlySpan<char> slice = nullIndex >= 0 ? buffer[..nullIndex] : buffer;
            string result = slice.Trim().ToString();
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
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == IntPtr.Zero)
        {
            return (null, null, 0);
        }

        try
        {
            string? exePath = null;
            Span<char> buffer = stackalloc char[1024];
            uint size = (uint)buffer.Length;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
            {
                int count = (int)Math.Min(size, (uint)buffer.Length);
                ReadOnlySpan<char> slice = buffer[..count];
                int nullIndex = slice.IndexOf('\0');
                if (nullIndex >= 0)
                {
                    slice = slice[..nullIndex];
                }

                if (!slice.IsEmpty)
                {
                    exePath = slice.ToString();
                }
            }

            long creation = 0;
            GetProcessTimes(handle, out creation, out _, out _, out _);

            string? packageFamilyName = TryGetPackageFamilyName(handle);
            return (exePath, packageFamilyName, creation);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string? TryGetPackageFamilyName(IntPtr processHandle)
    {
        try
        {
            uint length = 0;
            int err = GetPackageFamilyName(processHandle, ref length, Span<char>.Empty);
            if (err != ErrorInsufficientBuffer || length == 0 || length > int.MaxValue)
            {
                return null;
            }

            char[] buffer = new char[(int)length];
            err = GetPackageFamilyName(processHandle, ref length, buffer);
            if (err == 0 && length > 0)
            {
                int count = (int)Math.Min(length, (uint)buffer.Length);
                ReadOnlySpan<char> slice = buffer.AsSpan(0, count);
                int nullIndex = slice.IndexOf('\0');
                if (nullIndex >= 0)
                {
                    slice = slice[..nullIndex];
                }

                return slice.IsEmpty ? null : slice.ToString();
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

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, Span<char> lpExeName, ref uint lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetPackageFamilyName(IntPtr hProcess, ref uint packageFamilyNameLength, Span<char> packageFamilyName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHLoadIndirectString(string pszSource, Span<char> pszOutBuf, uint cchOutBuf, IntPtr ppvReserved);
}
