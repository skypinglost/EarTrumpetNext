using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace EarTrumpetNext.App.Services;

public sealed class AppSettings
{
    public HashSet<string> HiddenDeviceIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool SyncCommunicationsDevice { get; set; } = true;
    public bool ShowPeakMeters { get; set; } = true;
    public bool ShowInactiveSessions { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
}

public sealed class SettingsService
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryValueName = "EarTrumpetNext";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;
    private readonly string _backupPath;
    private readonly bool _enableRegistrySync;
    private bool _lastAppliedStartupState;
    private bool _mainFileValidOnDisk;

    public AppSettings Current { get; private set; } = new();

    public event EventHandler? SettingsChanged;

    public SettingsService()
        : this(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EarTrumpetNext",
                "settings.json"),
            enableRegistrySync: true)
    {
    }

    internal SettingsService(string settingsPath, bool enableRegistrySync)
    {
        _settingsPath = settingsPath;
        _backupPath = settingsPath + ".bak";
        _enableRegistrySync = enableRegistrySync;

        try
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
        catch
        {
            // Fall back to in-memory settings if directory creation fails
        }

        Load();
    }

    public void Load()
    {
        AppSettings? primary = TryLoadFile(_settingsPath);
        if (primary != null)
        {
            Current = primary;
            _mainFileValidOnDisk = true;
        }
        else
        {
            AppSettings? backup = TryLoadFile(_backupPath);
            Current = backup ?? new AppSettings();
            // R11: Main file is missing or corrupted; do NOT overwrite .bak with the corrupted main file on next Save
            _mainFileValidOnDisk = false;
        }

        if (_enableRegistrySync)
        {
            bool actualStartup = ReadStartupRegistry();
            Current.StartWithWindows = actualStartup;
            _lastAppliedStartupState = actualStartup;
        }
        else
        {
            _lastAppliedStartupState = Current.StartWithWindows;
        }
    }

    public bool Save()
    {
        bool registryOk = true;
        // Only touch the Run registry key when StartWithWindows actually changed
        if (_enableRegistrySync && Current.StartWithWindows != _lastAppliedStartupState)
        {
            registryOk = ApplyStartupRegistry(Current.StartWithWindows);
            // R11: Always reflect actual registry value after write attempt (even on failure / external change)
            bool actual = ReadStartupRegistry();
            Current.StartWithWindows = actual;
            _lastAppliedStartupState = actual;
        }

        bool diskOk = false;
        try
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(Current, JsonOptions);
            string tempPath = _settingsPath + $".{Guid.NewGuid():N}.tmp";

            try
            {
                File.WriteAllText(tempPath, json);
                if (File.Exists(_settingsPath) && _mainFileValidOnDisk)
                {
                    // Main file is known-good: rotate it into .bak atomically
                    File.Replace(tempPath, _settingsPath, _backupPath, ignoreMetadataErrors: true);
                }
                else
                {
                    // R11: Main file was corrupted or absent — preserve existing valid .bak while replacing main
                    File.Move(tempPath, _settingsPath, overwrite: true);
                }

                _mainFileValidOnDisk = true;
                diskOk = true;
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
        catch
        {
            diskOk = false;
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
        return diskOk && registryOk;
    }

    public bool IsDeviceHidden(string deviceId) => Current.HiddenDeviceIds.Contains(deviceId);

    public void SetDeviceHidden(string deviceId, bool hidden)
    {
        if (hidden)
        {
            Current.HiddenDeviceIds.Add(deviceId);
        }
        else
        {
            Current.HiddenDeviceIds.Remove(deviceId);
        }

        Save();
    }

    private static AppSettings? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            string json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded != null)
            {
                loaded.HiddenDeviceIds = new HashSet<string>(
                    loaded.HiddenDeviceIds ?? Enumerable.Empty<string>(),
                    StringComparer.OrdinalIgnoreCase);
            }
            return loaded;
        }
        catch
        {
            return null;
        }
    }

    private static bool ReadStartupRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false);
            if (key?.GetValue(AppRegistryValueName) is not string value || string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            string? currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe))
            {
                return true;
            }

            string trimmed = value.Trim().Trim('"');
            return string.Equals(trimmed, currentExe, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool ApplyStartupRegistry(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistryKey, writable: true);
            if (key == null)
            {
                return false;
            }

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return false;
                }

                key.SetValue(AppRegistryValueName, $"\"{exePath}\"", RegistryValueKind.String);
                return true;
            }
            else
            {
                key.DeleteValue(AppRegistryValueName, throwOnMissingValue: false);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }
}
