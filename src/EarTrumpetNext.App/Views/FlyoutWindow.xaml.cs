using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.App.ViewModels;
using Microsoft.Win32;

namespace EarTrumpetNext.App.Views;

public partial class FlyoutWindow : Window
{
    private readonly FlyoutViewModel _viewModel;
    private readonly ThemeService _themeService;
    private DateTime _lastDeactivatedUtc = DateTime.MinValue;
    private int _openContextMenuCount;
    private bool _allowClose;
    private IntPtr _anchorMonitor;

    public FlyoutWindow(FlyoutViewModel viewModel, ThemeService themeService)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeService = themeService;
        DataContext = viewModel;

        _themeService.ConfigureWindowChrome(this);

        SourceInitialized += (_, _) => _themeService.ApplyWindowBackdrop(this);
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                FlyoutPositioner.PositionNearTray(this, _anchorMonitor);
            }
        };
        Deactivated += OnWindowDeactivated;
        _themeService.ThemeChanged += OnThemeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Closed += OnWindowClosed;
    }

    public void AllowCloseForShutdown()
    {
        _allowClose = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            HideFlyout();
            return;
        }

        base.OnClosing(e);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _themeService.ApplyWindowBackdrop(this);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible)
            {
                FlyoutPositioner.PositionNearTray(this, _anchorMonitor);
            }
        });
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _themeService.ThemeChanged -= OnThemeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    /// <summary>
    /// Pre-warms WPF layout and HWND so the very first tray click opens instantaneously.
    /// </summary>
    public void PreWarm()
    {
        Opacity = 0;
        Left = -10000;
        Top = -10000;
        Show();
        Hide();
        Opacity = 1;
    }

    public void ToggleFlyout()
    {
        if (IsVisible)
        {
            HideFlyout();
            return;
        }

        // Prevent immediate reopen when user clicks the tray icon to dismiss an already-open flyout
        if ((DateTime.UtcNow - _lastDeactivatedUtc).TotalMilliseconds < 220)
        {
            return;
        }

        ShowFlyout();
    }

    public void ShowFlyout()
    {
        _anchorMonitor = FlyoutPositioner.CaptureAnchorMonitor();
        _viewModel.OnFlyoutOpened();
        UpdateLayout();
        FlyoutPositioner.PositionNearTray(this, _anchorMonitor);
        Show();
        Activate();
        Focus();
        // Reposition once layout pass finishes so dynamic height aligns cleanly with taskbar
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible)
            {
                FlyoutPositioner.PositionNearTray(this, _anchorMonitor);
            }
        });
    }

    public void HideFlyout()
    {
        if (!IsVisible)
        {
            return;
        }

        Hide();
        _viewModel.OnFlyoutClosed();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_openContextMenuCount > 0)
        {
            return;
        }

        _lastDeactivatedUtc = DateTime.UtcNow;
        HideFlyout();
    }

    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        _openContextMenuCount++;
    }

    private void OnContextMenuClosed(object sender, RoutedEventArgs e)
    {
        if (_openContextMenuCount > 0)
        {
            _openContextMenuCount--;
        }

        if (_openContextMenuCount == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (IsVisible && !IsActive && _openContextMenuCount == 0)
                {
                    _lastDeactivatedUtc = DateTime.UtcNow;
                    HideFlyout();
                }
            });
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideFlyout();
            e.Handled = true;
        }
    }

    private void OnRouteSessionButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not AudioSessionViewModel session)
        {
            return;
        }

        var targets = _viewModel.BuildRouteTargets(session);
        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        var header = new MenuItem
        {
            Header = $"将「{session.DisplayName}」输出到：",
            IsEnabled = false
        };
        menu.Items.Add(header);
        menu.Items.Add(new Separator());

        foreach (var target in targets)
        {
            var item = new MenuItem
            {
                Header = target.DisplayName,
                IsChecked = target.IsCurrent,
                Command = session.RouteToDeviceCommand,
                CommandParameter = target.DeviceId
            };
            menu.Items.Add(item);
        }

        menu.Opened += OnContextMenuOpened;
        menu.Closed += OnContextMenuClosed;
        menu.IsOpen = true;
    }
}
