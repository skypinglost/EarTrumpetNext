using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Win32;

namespace EarTrumpetNext.App.Services;

public sealed partial class ThemeService : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private const int DwmwaCloak = 13;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaSystemBackdropType = 38;

    private const int DwmwcpRound = 2;
    private const int DwmsbtTransientWindow = 3; // Win11 Acrylic

    private volatile bool _disposed;
    private int _themeReloadScheduled;
    private bool _hasAppliedTheme;

    public bool IsLightTheme { get; private set; }
    public bool IsTaskbarLightTheme { get; private set; }
    public Color AccentColor { get; private set; } = Color.FromRgb(0x00, 0x67, 0xC0);

    public event EventHandler? ThemeChanged;

    public ThemeService()
    {
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void ApplyCurrentTheme()
    {
        if (_disposed)
        {
            return;
        }

        // Follow Windows shell / taskbar theme for tray flyouts (falls back to AppsUseLightTheme)
        bool nextTaskbarLight = ReadRegistryBool(PersonalizeKey, "SystemUsesLightTheme", defaultValue: true);
        bool nextLight = ReadRegistryBool(PersonalizeKey, "AppsUseLightTheme", defaultValue: nextTaskbarLight);
        Color nextAccent = ReadSystemAccentColor(nextLight);

        if (!ShouldReloadTheme(
            _hasAppliedTheme,
            IsTaskbarLightTheme,
            IsLightTheme,
            AccentColor,
            nextTaskbarLight,
            nextLight,
            nextAccent))
        {
            return;
        }

        IsTaskbarLightTheme = nextTaskbarLight;
        IsLightTheme = nextLight;
        AccentColor = nextAccent;

        var app = Application.Current;
        if (app == null)
        {
            return;
        }

        string uri = IsLightTheme
            ? "Themes/Colors.Light.xaml"
            : "Themes/Colors.Dark.xaml";

        var newDict = new ResourceDictionary
        {
            Source = new Uri(uri, UriKind.Relative)
        };

        // Inject live Windows Accent Color
        newDict["AccentBrush"] = CreateFrozenBrush(AccentColor);
        newDict["AccentHoverBrush"] = CreateFrozenBrush(AdjustBrightness(AccentColor, IsLightTheme ? -0.10 : 0.10));
        newDict["AccentSubtleBrush"] = CreateFrozenBrush(Color.FromArgb(IsLightTheme ? (byte)0x20 : (byte)0x30, AccentColor.R, AccentColor.G, AccentColor.B));
        newDict["PeakMeterBrush"] = CreateFrozenBrush(Color.FromArgb(IsLightTheme ? (byte)0xB0 : (byte)0xC8, AccentColor.R, AccentColor.G, AccentColor.B));
        newDict["InfoBannerBackgroundBrush"] = CreateFrozenBrush(Color.FromArgb(IsLightTheme ? (byte)0x1A : (byte)0x28, AccentColor.R, AccentColor.G, AccentColor.B));
        newDict["InfoBannerBorderBrush"] = CreateFrozenBrush(Color.FromArgb(IsLightTheme ? (byte)0x4D : (byte)0x66, AccentColor.R, AccentColor.G, AccentColor.B));

        double accentLuma = 0.2126 * AccentColor.R + 0.7152 * AccentColor.G + 0.0722 * AccentColor.B;
        newDict["SwitchOnKnobBrush"] = CreateFrozenBrush(accentLuma >= 140 ? Color.FromRgb(0x1A, 0x1A, 0x1A) : Colors.White);

        FreezeFreezableResources(newDict);

        var merged = app.Resources.MergedDictionaries;

        // Remove ALL previously loaded Colors.*.xaml dictionaries so later entries can never shadow the new theme
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var src = merged[i].Source?.OriginalString;
            if (src != null && src.Contains("Colors.", StringComparison.OrdinalIgnoreCase))
            {
                merged.RemoveAt(i);
            }
        }

        merged.Insert(0, newDict);
        _hasAppliedTheme = true;
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    internal static bool ShouldReloadTheme(
        bool hasAppliedTheme,
        bool currentTaskbarLight,
        bool currentLight,
        Color currentAccent,
        bool nextTaskbarLight,
        bool nextLight,
        Color nextAccent)
    {
        return !hasAppliedTheme
            || currentTaskbarLight != nextTaskbarLight
            || currentLight != nextLight
            || currentAccent != nextAccent;
    }

    public void ConfigureWindowChrome(Window window)
    {
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 0,
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(-1),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });
    }

    public void SetWindowCloak(Window window, bool cloaked)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int value = cloaked ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaCloak, ref value, sizeof(int));
    }

    public void ApplyWindowBackdrop(Window window)
    {
        var helper = new WindowInteropHelper(window);
        IntPtr hwnd = helper.Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int darkMode = IsLightTheme ? 0 : 1;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkMode, sizeof(int));

        int corner = DwmwcpRound;
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));

        // Subtle Win11 hairline border (0x00BBGGRR)
        int borderColor = IsLightTheme ? 0x00CFCFCF : 0x003F3F3F;
        DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));

        int backdrop = DwmsbtTransientWindow;
        int hr = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));

        var hwndSource = HwndSource.FromHwnd(hwnd);
        if (hr == 0)
        {
            // Extend DWM glass frame into full client area for native Win11 Acrylic
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            if (hwndSource?.CompositionTarget != null)
            {
                hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
            }
            window.Background = Brushes.Transparent;
        }
        else
        {
            // Fallback for Windows 10 without DWMWA_SYSTEMBACKDROP_TYPE
            var zeroMargins = new Margins { Left = 0, Right = 0, Top = 0, Bottom = 0 };
            DwmExtendFrameIntoClientArea(hwnd, ref zeroMargins);
            window.SetResourceReference(Window.BackgroundProperty, "WindowFallbackBackgroundBrush");
        }
    }

    internal static void FreezeFreezableResources(ResourceDictionary dictionary)
    {
        ArgumentNullException.ThrowIfNull(dictionary);

        foreach (object? value in dictionary.Values)
        {
            if (value is Freezable { IsFrozen: false, CanFreeze: true } freezable)
            {
                freezable.Freeze();
            }
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal bool TryScheduleThemeReload(Action<Action> dispatch, Action? reloadAction = null)
    {
        if (_disposed)
        {
            return false;
        }

        if (Interlocked.Exchange(ref _themeReloadScheduled, 1) != 0)
        {
            return false;
        }

        var action = reloadAction ?? ApplyCurrentTheme;
        try
        {
            dispatch(() =>
            {
                Interlocked.Exchange(ref _themeReloadScheduled, 0);
                if (!_disposed)
                {
                    action();
                }
            });
            return true;
        }
        catch
        {
            Interlocked.Exchange(ref _themeReloadScheduled, 0);
            throw;
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            TryScheduleThemeReload(action => _ = dispatcher.BeginInvoke(action));
        }
    }

    private static bool ReadRegistryBool(string keyPath, string valueName, bool defaultValue)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, false);
            if (key?.GetValue(valueName) is int intVal)
            {
                return intVal != 0;
            }
        }
        catch
        {
            // Ignore
        }

        return defaultValue;
    }

    private static Color ReadSystemAccentColor(bool isLight)
    {
        try
        {
            if (DwmGetColorizationColor(out uint argb, out _) == 0)
            {
                byte r = (byte)((argb >> 16) & 0xFF);
                byte g = (byte)((argb >> 8) & 0xFF);
                byte b = (byte)(argb & 0xFF);
                var raw = Color.FromRgb(r, g, b);
                return isLight ? EnsureDarkEnoughAccent(raw) : EnsureLightEnoughAccent(raw);
            }
        }
        catch
        {
            // Ignore
        }

        return isLight ? Color.FromRgb(0x00, 0x67, 0xC0) : Color.FromRgb(0x60, 0xCD, 0xFF);
    }

    private static Color EnsureLightEnoughAccent(Color c)
    {
        double luma = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        return luma < 120 ? AdjustBrightness(c, 0.35) : c;
    }

    private static Color EnsureDarkEnoughAccent(Color c)
    {
        double luma = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        return luma > 165 ? AdjustBrightness(c, -0.35) : c;
    }

    private static Color AdjustBrightness(Color c, double delta)
    {
        byte Adj(byte channel)
        {
            double v = delta > 0
                ? channel + (255 - channel) * delta
                : channel * (1 + delta);
            return (byte)Math.Clamp((int)Math.Round(v), 0, 255);
        }

        return Color.FromRgb(Adj(c.R), Adj(c.G), Adj(c.B));
    }

    public void Dispose()
    {
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins pMarInset);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetColorizationColor(out uint pcrColorization, [MarshalAs(UnmanagedType.Bool)] out bool pfOpaqueBlend);
}
