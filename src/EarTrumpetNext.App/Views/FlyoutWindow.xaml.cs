using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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
    private bool _isPreWarming;
    private bool _isOpening;
    private bool _isPositioning;
    private bool _backdropDirty;
    private IntPtr _anchorMonitor;
    private double _lastPositionedWidth = double.NaN;
    private double _lastPositionedHeight = double.NaN;

    public FlyoutWindow(FlyoutViewModel viewModel, ThemeService themeService)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeService = themeService;
        DataContext = viewModel;

        _themeService.ConfigureWindowChrome(this);

        SourceInitialized += (_, _) =>
        {
            MarkBackdropAppliedOnSourceInitialized(ref _backdropDirty);
            _themeService.ApplyWindowBackdrop(this);
        };
        SizeChanged += (_, _) =>
        {
            if (ShouldRepositionOnSizeChanged(IsVisible, _isPreWarming, _isOpening))
            {
                PositionNearTrayGuarded();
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
        if (ShouldApplyBackdropOnThemeChanged(IsVisible, ref _backdropDirty))
        {
            _themeService.ApplyWindowBackdrop(this);
        }
    }

    internal static bool ShouldApplyBackdropOnThemeChanged(bool isVisible, ref bool backdropDirty)
    {
        if (isVisible)
        {
            backdropDirty = false;
            return true;
        }

        backdropDirty = true;
        return false;
    }

    internal static bool ConsumePendingBackdropUpdate(ref bool backdropDirty)
    {
        if (!backdropDirty)
        {
            return false;
        }

        backdropDirty = false;
        return true;
    }

    internal static void MarkBackdropAppliedOnSourceInitialized(ref bool backdropDirty)
    {
        backdropDirty = false;
    }

    internal static bool ShouldRepositionOnSizeChanged(bool isVisible, bool isPreWarming, bool isOpening)
    {
        return isVisible && !isPreWarming && !isOpening;
    }

    internal static bool ShouldRepositionAfterShow(
        bool isVisible,
        double actualWidth,
        double actualHeight,
        double lastPositionedWidth,
        double lastPositionedHeight)
    {
        if (!isVisible)
        {
            return false;
        }

        if (!double.IsFinite(lastPositionedWidth) || !double.IsFinite(lastPositionedHeight) ||
            !double.IsFinite(actualWidth) || !double.IsFinite(actualHeight) ||
            actualWidth <= 0 || actualHeight <= 0)
        {
            return true;
        }

        return Math.Abs(actualWidth - lastPositionedWidth) > 0.5 ||
               Math.Abs(actualHeight - lastPositionedHeight) > 0.5;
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
                PositionNearTrayGuarded();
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
        bool previousShowActivated = ShowActivated;
        _isPreWarming = true;
        try
        {
            ShowActivated = false;
            Opacity = 0;
            Left = -32000;
            Top = -32000;
            _ = new WindowInteropHelper(this).EnsureHandle();
            _themeService.SetWindowCloak(this, true);
            Show();
            Hide();
        }
        finally
        {
            _themeService.SetWindowCloak(this, false);
            Opacity = 1;
            ShowActivated = previousShowActivated;
            _isPreWarming = false;
        }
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
        _isOpening = true;
        try
        {
            _anchorMonitor = FlyoutPositioner.CaptureAnchorMonitor();
            _viewModel.OnFlyoutOpened();
            FlyoutPositioner.ApplyMonitorLayoutBounds(this, _anchorMonitor);
            UpdateLayout();
            PositionNearTrayGuarded(applyLayoutBounds: false);
            if (ConsumePendingBackdropUpdate(ref _backdropDirty))
            {
                _themeService.ApplyWindowBackdrop(this);
            }
            Show();
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetForegroundWindow(hwnd);
            }
            Activate();
            Focus();
        }
        finally
        {
            _isOpening = false;
        }

        // Reposition only if rendered dimensions diverged from the pre-Show positioned bounds
        Dispatcher.BeginInvoke(() =>
        {
            if (ShouldRepositionAfterShow(
                IsVisible,
                ActualWidth,
                ActualHeight,
                _lastPositionedWidth,
                _lastPositionedHeight))
            {
                PositionNearTrayGuarded();
            }
        });
    }

    private void PositionNearTrayGuarded(bool applyLayoutBounds = true)
    {
        if (_isPositioning)
        {
            return;
        }

        _isPositioning = true;
        try
        {
            if (FlyoutPositioner.PositionNearTray(this, _anchorMonitor, applyLayoutBounds))
            {
                _lastPositionedWidth = ActualWidth > 0 ? ActualWidth : double.NaN;
                _lastPositionedHeight = ActualHeight > 0 ? ActualHeight : double.NaN;
            }
        }
        finally
        {
            _isPositioning = false;
        }
    }

    public void HideFlyout()
    {
        if (!IsVisible)
        {
            return;
        }

        _lastPositionedWidth = double.NaN;
        _lastPositionedHeight = double.NaN;
        Hide();
        _viewModel.OnFlyoutClosed();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_isPreWarming || _openContextMenuCount > 0)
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

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);
}
