using System.Windows;
using EarTrumpetNext.App.Services;

namespace EarTrumpetNext.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _settings;
    private readonly ThemeService _themeService;
    private bool _loading;

    public SettingsWindow(SettingsService settings, ThemeService themeService)
    {
        InitializeComponent();
        _settings = settings;
        _themeService = themeService;
        MaxHeight = Math.Min(680, Math.Max(360, SystemParameters.WorkArea.Height - 40));

        SourceInitialized += (_, _) => _themeService.ApplyWindowBackdrop(this);
        _themeService.ThemeChanged += OnThemeChanged;
        _settings.SettingsChanged += OnSettingsChanged;
        Closed += (_, _) =>
        {
            _themeService.ThemeChanged -= OnThemeChanged;
            _settings.SettingsChanged -= OnSettingsChanged;
        };
        LoadState();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _themeService.ApplyWindowBackdrop(this);
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(LoadState);
            return;
        }

        LoadState();
    }

    private void LoadState()
    {
        _loading = true;
        try
        {
            StartWithWindowsCheck.IsChecked = _settings.Current.StartWithWindows;
            SyncCommsCheck.IsChecked = _settings.Current.SyncCommunicationsDevice;
            PeakMetersCheck.IsChecked = _settings.Current.ShowPeakMeters;
            ShowInactiveCheck.IsChecked = _settings.Current.ShowInactiveSessions;

            int hiddenCount = _settings.Current.HiddenDeviceIds.Count;
            HiddenSummaryText.Text = hiddenCount == 0
                ? "当前没有隐藏的音频设备"
                : $"已隐藏 {hiddenCount} 个音频设备";
            ClearHiddenButton.IsEnabled = hiddenCount > 0;
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnSettingToggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        bool startupExplicitlyChanged = ReferenceEquals(sender, StartWithWindowsCheck);
        if (startupExplicitlyChanged)
        {
            _settings.Current.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        }

        _settings.Current.SyncCommunicationsDevice = SyncCommsCheck.IsChecked == true;
        _settings.Current.ShowPeakMeters = PeakMetersCheck.IsChecked == true;
        _settings.Current.ShowInactiveSessions = ShowInactiveCheck.IsChecked == true;
        bool saved = _settings.Save(startupExplicitlyChanged: startupExplicitlyChanged);
        UpdateSaveStatus(saved);
        // Reflect true persisted state (e.g. if startup registry write failed or read-only probe refreshed it)
        LoadState();
    }

    private void OnClearHiddenClick(object sender, RoutedEventArgs e)
    {
        _settings.Current.HiddenDeviceIds.Clear();
        bool saved = _settings.Save();
        UpdateSaveStatus(saved);
        LoadState();
    }

    private void UpdateSaveStatus(bool saved)
    {
        if (saved)
        {
            StatusMessageText.Text = string.Empty;
            StatusBanner.Visibility = Visibility.Collapsed;
        }
        else
        {
            StatusMessageText.Text = "保存设置或更新开机自启失败，请检查权限或磁盘空间。";
            StatusBanner.Visibility = Visibility.Visible;
        }
    }
}
