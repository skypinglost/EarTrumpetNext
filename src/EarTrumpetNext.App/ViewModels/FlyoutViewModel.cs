using System.Collections.ObjectModel;
using System.Windows;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.Audio;
using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.App.ViewModels;

public sealed class FlyoutViewModel : ObservableObject, IDisposable
{
    private readonly IAudioEngine _engine;
    private readonly SettingsService _settings;
    private readonly AppIconCache _iconCache;

    private bool _isConnected = true;
    private string? _statusMessage;
    private bool _showHiddenDevices;
    private int _hiddenDeviceCount;

    public ObservableCollection<AudioDeviceViewModel> VisibleDevices { get; } = new();
    public ObservableCollection<AudioDeviceViewModel> AllDevices { get; } = new();

    public bool IsConnected
    {
        get => _isConnected;
        private set => SetProperty(ref _isConnected, value);
    }

    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatusMessage));
            }
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public bool ShowHiddenDevices
    {
        get => _showHiddenDevices;
        set
        {
            if (SetProperty(ref _showHiddenDevices, value))
            {
                ApplySnapshot(_engine.CurrentState);
            }
        }
    }

    public int HiddenDeviceCount
    {
        get => _hiddenDeviceCount;
        private set
        {
            if (SetProperty(ref _hiddenDeviceCount, value))
            {
                OnPropertyChanged(nameof(HasHiddenDevices));
            }
        }
    }

    public bool HasHiddenDevices => HiddenDeviceCount > 0;
    public bool ShowPeakMeters => _settings.Current.ShowPeakMeters;

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ToggleShowHiddenCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenSoundSettingsCommand { get; }

    public event EventHandler? SettingsRequested;

    public FlyoutViewModel(IAudioEngine engine, SettingsService settings, AppIconCache iconCache)
    {
        _engine = engine;
        _settings = settings;
        _iconCache = iconCache;

        RefreshCommand = new RelayCommand(() => _ = _engine.RefreshAsync());
        ToggleShowHiddenCommand = new RelayCommand(() => ShowHiddenDevices = !ShowHiddenDevices);
        OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke(this, EventArgs.Empty));
        OpenSoundSettingsCommand = new RelayCommand(OpenWindowsSoundSettings);

        _engine.StateChanged += OnEngineStateChanged;
        _engine.PeaksUpdated += OnEnginePeaksUpdated;
        _settings.SettingsChanged += OnSettingsChanged;

        ApplySnapshot(_engine.CurrentState);
    }

    public void OnFlyoutOpened()
    {
        _engine.SetPeakMeteringEnabled(_settings.Current.ShowPeakMeters);
    }

    public void OnFlyoutClosed()
    {
        _engine.SetPeakMeteringEnabled(false);
        foreach (var dev in AllDevices)
        {
            dev.ClearPeaks();
        }
    }

    public IReadOnlyList<RouteTargetItem> BuildRouteTargets(AudioSessionViewModel session)
    {
        var list = new List<RouteTargetItem>
        {
            new(null, "跟随系统默认", string.IsNullOrWhiteSpace(session.PersistedDeviceId))
        };

        foreach (var dev in AllDevices)
        {
            bool isCurrent = string.Equals(session.PersistedDeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase);
            list.Add(new RouteTargetItem(dev.DeviceId, dev.FriendlyName, isCurrent));
        }

        return list;
    }

    private void OnEngineStateChanged(object? sender, AudioStateSnapshot snapshot)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
    }

    private void OnEnginePeaksUpdated(object? sender, AudioPeakSnapshot peaks)
    {
        if (!_settings.Current.ShowPeakMeters)
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            foreach (var device in VisibleDevices)
            {
                device.ApplyPeaks(peaks);
            }
        });
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(ShowPeakMeters));
            ApplySnapshot(_engine.CurrentState);
        });
    }

    private void ApplySnapshot(AudioStateSnapshot snapshot)
    {
        IsConnected = snapshot.IsConnected;
        StatusMessage = snapshot.ErrorMessage;

        var existingById = AllDevices.ToDictionary(d => d.DeviceId, StringComparer.OrdinalIgnoreCase);
        var incomingIds = new HashSet<string>(snapshot.Devices.Select(d => d.DeviceId), StringComparer.OrdinalIgnoreCase);

        for (int i = AllDevices.Count - 1; i >= 0; i--)
        {
            if (!incomingIds.Contains(AllDevices[i].DeviceId))
            {
                AllDevices.RemoveAt(i);
            }
        }

        for (int i = 0; i < snapshot.Devices.Count; i++)
        {
            var snap = snapshot.Devices[i];
            if (existingById.TryGetValue(snap.DeviceId, out var existing))
            {
                existing.UpdateFrom(snap);
                int currentIdx = AllDevices.IndexOf(existing);
                if (currentIdx >= 0 && currentIdx != i)
                {
                    AllDevices.Move(currentIdx, i);
                }
            }
            else
            {
                var created = new AudioDeviceViewModel(snap, _engine, _settings, _iconCache);
                if (i <= AllDevices.Count)
                {
                    AllDevices.Insert(i, created);
                }
                else
                {
                    AllDevices.Add(created);
                }
            }
        }

        int hiddenCount = 0;
        var desiredVisible = new List<AudioDeviceViewModel>();
        foreach (var dev in AllDevices)
        {
            bool isHidden = _settings.IsDeviceHidden(dev.DeviceId) && !dev.IsDefaultMultimedia;
            if (isHidden)
            {
                hiddenCount++;
            }

            if (!isHidden || ShowHiddenDevices)
            {
                desiredVisible.Add(dev);
            }
        }

        HiddenDeviceCount = hiddenCount;

        // Reconcile VisibleDevices in-place
        for (int i = VisibleDevices.Count - 1; i >= 0; i--)
        {
            if (!desiredVisible.Contains(VisibleDevices[i]))
            {
                VisibleDevices.RemoveAt(i);
            }
        }

        for (int i = 0; i < desiredVisible.Count; i++)
        {
            var item = desiredVisible[i];
            int idx = VisibleDevices.IndexOf(item);
            if (idx < 0)
            {
                VisibleDevices.Insert(i, item);
            }
            else if (idx != i)
            {
                VisibleDevices.Move(idx, i);
            }
        }
    }

    private static void OpenWindowsSoundSettings()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ms-settings:sound",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore
        }
    }

    public void Dispose()
    {
        _engine.StateChanged -= OnEngineStateChanged;
        _engine.PeaksUpdated -= OnEnginePeaksUpdated;
        _settings.SettingsChanged -= OnSettingsChanged;
    }
}
