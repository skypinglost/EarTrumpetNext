using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace EarTrumpetNext.App.Services;

public sealed class ThemeService : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaSystemBackdropType = 38;

    private const int DwmwcpRound = 2;
    private const int DwmsbtTransientWindow = 3; // Win11 Acrylic

    private ResourceDictionary? _currentThemeDict;

    public bool IsLightTheme { get; private set; }
    public bool IsTaskbarLightTheme { get; private set; }
    public Color AccentColor { get; private set; } = Color.FromRgb(0x60, 0xCD, 0xFF);

    public event EventHandler? ThemeChanged;

    public ThemeService()
    {
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void ApplyCurrentTheme()
    {
        IsLightTheme = ReadRegistryBool(PersonalizeKey, "AppsUseLightTheme", defaultValue: false);
        IsTaskbarLightTheme = ReadRegistryBool(PersonalizeKey, "SystemUsesLightTheme", defaultValue: false);
        AccentColor = ReadSystemAccentColor(IsLightTheme);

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
        newDict["AccentBrush"] = new SolidColorBrush(AccentColor);
        newDict["AccentHoverBrush"] = new SolidColorBrush(AdjustBrightness(AccentColor, IsLightTheme ? -0.10 : 0.10));
        newDict["AccentSubtleBrush"] = new SolidColorBrush(Color.FromArgb(IsLightTheme ? (byte)0x22 : (byte)0x30, AccentColor.R, AccentColor.G, AccentColor.B));

        var merged = app.Resources.MergedDictionaries;
        if (_currentThemeDict != null)
        {
            int idx = merged.IndexOf(_currentThemeDict);
            if (idx >= 0)
            {
                merged[idx] = newDict;
            }
            else
            {
                merged.Insert(0, newDict);
            }
        }
        else
        {
            merged.Insert(0, newDict);
        }

        _currentThemeDict = newDict;
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyWindowChrome(Window window)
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

        // Subtle Win11 border color (0x00BBGGRR)
        int borderColor = IsLightTheme ? 0x00D8D8D8 : 0x003D3D3D;
        DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));

        // Win11 Acrylic backdrop (silently ignored on Win10)
        int backdrop = DwmsbtTransientWindow;
        int hr = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));

        // If system backdrop succeeded, let WPF background be semi-transparent so Acrylic shines through
        if (hr == 0 && window.Background is SolidColorBrush)
        {
            window.Background = new SolidColorBrush(IsLightTheme
                ? Color.FromArgb(0xC8, 0xF9, 0xF9, 0xF9)
                : Color.FromArgb(0xB8, 0x20, 0x20, 0x20));
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Application.Current?.Dispatcher.BeginInvoke(ApplyCurrentTheme);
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
                // Ensure good contrast on dark backgrounds
                return isLight ? raw : EnsureLightAccent(raw);
            }
        }
        catch
        {
            // Ignore
        }

        return isLight ? Color.FromRgb(0x00, 0x67, 0xC0) : Color.FromRgb(0x60, 0xCD, 0xFF);
    }

    private static Color EnsureLightAccent(Color c)
    {
        double luma = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        if (luma < 110)
        {
            return AdjustBrightness(c, 0.35);
        }
        return c;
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
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetColorizationColor(out uint pcrColorization, [MarshalAs(UnmanagedType.Bool)] out bool pfOpaqueBlend);
}
