using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.App.ViewModels;

namespace EarTrumpetNext.App.Views;

public partial class FlyoutWindow : Window
{
    private readonly FlyoutViewModel _viewModel;
    private readonly ThemeService _themeService;
    private DateTime _lastDeactivatedUtc = DateTime.MinValue;
    private bool _isContextMenuOpen;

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
                FlyoutPositioner.PositionNearTray(this);
            }
        };
        Deactivated += OnWindowDeactivated;
        _themeService.ThemeChanged += (_, _) => _themeService.ApplyWindowBackdrop(this);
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
        _viewModel.OnFlyoutOpened();
        UpdateLayout();
        FlyoutPositioner.PositionNearTray(this);
        Show();
        Activate();
        Focus();
        // Reposition once layout pass finishes so dynamic height aligns cleanly with taskbar
        Dispatcher.BeginInvoke(() => FlyoutPositioner.PositionNearTray(this));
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
        if (_isContextMenuOpen)
        {
            return;
        }

        _lastDeactivatedUtc = DateTime.UtcNow;
        HideFlyout();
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

        menu.Opened += (_, _) => _isContextMenuOpen = true;
        menu.Closed += (_, _) => _isContextMenuOpen = false;
        menu.IsOpen = true;
    }
}
