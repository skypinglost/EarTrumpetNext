using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace EarTrumpetNext.App.Controls;

/// <summary>
/// Win11-style volume slider with smooth mouse-wheel hover adjustment,
/// instant click-to-seek, and integrated real-time PeakLevel property.
/// </summary>
public class VolumeSlider : Slider
{
    public static readonly DependencyProperty PeakLevelProperty =
        DependencyProperty.Register(
            nameof(PeakLevel),
            typeof(double),
            typeof(VolumeSlider),
            new PropertyMetadata(0.0));

    public static readonly DependencyProperty ShowPeakMeterProperty =
        DependencyProperty.Register(
            nameof(ShowPeakMeter),
            typeof(bool),
            typeof(VolumeSlider),
            new PropertyMetadata(true));

    public static readonly DependencyProperty IsMutedProperty =
        DependencyProperty.Register(
            nameof(IsMuted),
            typeof(bool),
            typeof(VolumeSlider),
            new PropertyMetadata(false));

    public double PeakLevel
    {
        get => (double)GetValue(PeakLevelProperty);
        set => SetValue(PeakLevelProperty, value);
    }

    public bool ShowPeakMeter
    {
        get => (bool)GetValue(ShowPeakMeterProperty);
        set => SetValue(ShowPeakMeterProperty, value);
    }

    public bool IsMuted
    {
        get => (bool)GetValue(IsMutedProperty);
        set => SetValue(IsMutedProperty, value);
    }

    static VolumeSlider()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(VolumeSlider), new FrameworkPropertyMetadata(typeof(VolumeSlider)));
    }

    public VolumeSlider()
    {
        Minimum = 0;
        Maximum = 100;
        SmallChange = 2;
        LargeChange = 10;
        IsMoveToPointEnabled = true;
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (!IsEnabled)
        {
            return;
        }

        double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 1.0 : 2.0;
        double delta = e.Delta > 0 ? step : -step;
        Value = Math.Clamp(Math.Round(Value + delta), Minimum, Maximum);
        e.Handled = true;
    }
}
