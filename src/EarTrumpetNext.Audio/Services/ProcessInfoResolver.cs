using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace EarTrumpetNext.Audio.Services;

internal sealed record ResolvedProcessInfo(
    string DisplayName,
    string ProcessName,
    string? ExecutablePath);

internal sealed class ProcessInfoResolver
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly ConcurrentDictionary<int, ResolvedProcessInfo> _cache = new();

    public ResolvedProcessInfo Resolve(int processId, string? sessionDisplayName, bool isSystemSounds)
    {
        if (isSystemSounds || processId == 0)
        {
            return new ResolvedProcessInfo("系统声音", "SystemSounds", null);
        }

        string? resolvedSessionName = ResolveIndirectString(sessionDisplayName);

        if (_cache.TryGetValue(processId, out var cached))
        {
            if (!string.IsNullOrWhiteSpace(resolvedSessionName) &&
                !string.Equals(cached.DisplayName, resolvedSessionName, StringComparison.Ordinal))
            {
                return cached with { DisplayName = resolvedSessionName };
            }

            return cached;
        }

        string? exePath = TryGetProcessExecutablePath(processId);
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

        string displayName = !string.IsNullOrWhiteSpace(resolvedSessionName)
            ? resolvedSessionName
            : !string.IsNullOrWhiteSpace(fileDescription)
                ? fileDescription
                : FormatProcessName(processName);

        var info = new ResolvedProcessInfo(displayName, processName, exePath);
        _cache[processId] = info;
        return info;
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

        var buffer = new StringBuilder(512);
        int hr = SHLoadIndirectString(input, buffer, (uint)buffer.Capacity, IntPtr.Zero);
        if (hr == 0)
        {
            string result = buffer.ToString().Trim();
            return string.IsNullOrWhiteSpace(result) ? null : result;
        }

        return null;
    }

    private static string? TryGetProcessExecutablePath(int processId)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            uint size = (uint)buffer.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
            {
                return buffer.ToString(0, (int)size);
            }

            return null;
        }
        finally
        {
            CloseHandle(handle);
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
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, uint cchOutBuf, IntPtr ppvReserved);
}
