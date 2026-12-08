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

    public AppSettings Current { get; private set; } = new();

    public event EventHandler? SettingsChanged;

    public SettingsService()
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EarTrumpetNext");
        Directory.CreateDirectory(folder);
        _settingsPath = Path.Combine(folder, "settings.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.HiddenDeviceIds = new HashSet<string>(loaded.HiddenDeviceIds, StringComparer.OrdinalIgnoreCase);
                    Current = loaded;
                }
            }
        }
        catch
        {
            Current = new AppSettings();
        }

        Current.StartWithWindows = ReadStartupRegistry();
    }

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Ignore disk errors
        }

        ApplyStartupRegistry(Current.StartWithWindows);
        SettingsChanged?.Invoke(this, EventArgs.Empty);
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

    private static bool ReadStartupRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false);
            return key?.GetValue(AppRegistryValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyStartupRegistry(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true);
            if (key == null)
            {
                return;
            }

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppRegistryValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(AppRegistryValueName, false);
            }
        }
        catch
        {
            // Ignore registry permission errors
        }
    }
}
