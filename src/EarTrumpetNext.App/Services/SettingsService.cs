using System.IO;
using System.Text;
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

    internal delegate bool StartupRegistryReader(out bool enabled);
    internal delegate bool StartupRegistryWriter(bool enable);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _syncLock = new();
    private readonly string _settingsPath;
    private readonly string _backupPath;
    private readonly bool _enableRegistrySync;
    private readonly StartupRegistryReader _readStartupRegistry;
    private readonly StartupRegistryWriter _writeStartupRegistry;
    private bool _lastAppliedStartupState;
    private bool _hasKnownStartupState;
    private bool _mainFileValidOnDisk;
    private AppSettings _lastPersistedSnapshot = new();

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
        : this(settingsPath, enableRegistrySync, TryReadStartupRegistryDefault, ApplyStartupRegistryDefault)
    {
    }

    internal SettingsService(
        string settingsPath,
        bool enableRegistrySync,
        StartupRegistryReader? readStartupRegistry,
        StartupRegistryWriter? writeStartupRegistry)
    {
        _settingsPath = settingsPath;
        _backupPath = settingsPath + ".bak";
        _enableRegistrySync = enableRegistrySync;
        _readStartupRegistry = readStartupRegistry ?? TryReadStartupRegistryDefault;
        _writeStartupRegistry = writeStartupRegistry ?? ApplyStartupRegistryDefault;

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
        lock (_syncLock)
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
                if (TryReadStartupRegistry(out bool actualStartup))
                {
                    Current.StartWithWindows = actualStartup;
                    _lastAppliedStartupState = actualStartup;
                    _hasKnownStartupState = true;
                }
                else
                {
                    _lastAppliedStartupState = Current.StartWithWindows;
                    _hasKnownStartupState = false;
                }
            }
            else
            {
                _lastAppliedStartupState = Current.StartWithWindows;
                _hasKnownStartupState = true;
            }

            _lastPersistedSnapshot = CloneSettings(Current);
        }
    }

    public bool Save() => Save(startupExplicitlyChanged: false);

    public bool Save(bool startupExplicitlyChanged)
    {
        bool registryOk = true;
        bool diskOk = false;

        lock (_syncLock)
        {
            var previousSnapshot = CloneSettings(_lastPersistedSnapshot);

            if (_enableRegistrySync)
            {
                bool requestedStartup = Current.StartWithWindows;
                bool needWrite = startupExplicitlyChanged
                    || (_hasKnownStartupState && requestedStartup != _lastAppliedStartupState);

                if (needWrite)
                {
                    bool writeOk = _writeStartupRegistry(requestedStartup);
                    if (TryReadStartupRegistry(out bool actual))
                    {
                        Current.StartWithWindows = actual;
                        _lastAppliedStartupState = actual;
                        _hasKnownStartupState = true;
                        registryOk = writeOk && actual == requestedStartup;
                    }
                    else
                    {
                        // F11: Read-back failed — do NOT silently overwrite StartWithWindows with false and claim success
                        if (!writeOk)
                        {
                            Current.StartWithWindows = _lastAppliedStartupState;
                        }
                        else
                        {
                            _lastAppliedStartupState = requestedStartup;
                        }
                        _hasKnownStartupState = false;
                        registryOk = false;
                    }
                }
                else
                {
                    // N6: Startup was not explicitly changed — never blindly write to registry.
                    // Perform a read-only probe to refresh state if registry access recovered or changed externally.
                    if (TryReadStartupRegistry(out bool probed))
                    {
                        Current.StartWithWindows = probed;
                        _lastAppliedStartupState = probed;
                        _hasKnownStartupState = true;
                    }
                    else
                    {
                        _hasKnownStartupState = false;
                    }
                }
            }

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
                    byte[] utf8Bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
                    using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(utf8Bytes, 0, utf8Bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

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
                    _lastPersistedSnapshot = CloneSettings(Current);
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
                Current = previousSnapshot;
            }
        }

        bool succeeded = diskOk && registryOk;
        if (succeeded)
        {
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        return succeeded;
    }

    public bool SetStartWithWindows(bool enabled)
    {
        lock (_syncLock)
        {
            Current.StartWithWindows = enabled;
        }

        return Save(startupExplicitlyChanged: true);
    }

    public bool IsDeviceHidden(string deviceId)
    {
        lock (_syncLock)
        {
            return Current.HiddenDeviceIds.Contains(deviceId);
        }
    }

    public void SetDeviceHidden(string deviceId, bool hidden)
    {
        lock (_syncLock)
        {
            if (hidden)
            {
                Current.HiddenDeviceIds.Add(deviceId);
            }
            else
            {
                Current.HiddenDeviceIds.Remove(deviceId);
            }
        }

        Save();
    }

    private static AppSettings CloneSettings(AppSettings source)
    {
        return new AppSettings
        {
            HiddenDeviceIds = new HashSet<string>(
                source.HiddenDeviceIds ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase),
            SyncCommunicationsDevice = source.SyncCommunicationsDevice,
            ShowPeakMeters = source.ShowPeakMeters,
            ShowInactiveSessions = source.ShowInactiveSessions,
            StartWithWindows = source.StartWithWindows
        };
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

    internal bool TryReadStartupRegistry(out bool enabled) => _readStartupRegistry(out enabled);

    internal static bool TryReadStartupRegistryDefault(out bool enabled)
    {
        enabled = false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false);
            if (key == null)
            {
                return true;
            }

            if (key.GetValue(AppRegistryValueName) is not string value || string.IsNullOrWhiteSpace(value))
            {
                return true;
            }

            string? currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe))
            {
                enabled = true;
                return true;
            }

            string trimmed = value.Trim().Trim('"');
            enabled = string.Equals(trimmed, currentExe, StringComparison.OrdinalIgnoreCase);
            return true;
        }
        catch
        {
            enabled = false;
            return false;
        }
    }

    internal static bool ApplyStartupRegistryDefault(bool enable)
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
