using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace EarTrumpetNext.App.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected void OnPropertyChanged(PropertyChangedEventArgs args)
    {
        PropertyChanged?.Invoke(this, args);
    }
}

internal static class PeakLevelHelper
{
    internal const double Deadband = 0.004;

    internal static readonly PropertyChangedEventArgs PeakLevelChangedEventArgs = new(nameof(AudioDeviceViewModel.PeakLevel));

    internal static bool ShouldUpdate(double currentValue, double rawNextValue, out double clampedNextValue)
    {
        clampedNextValue = double.IsFinite(rawNextValue) ? Math.Clamp(rawNextValue, 0.0, 1.0) : 0.0;

        if (clampedNextValue == currentValue)
        {
            return false;
        }

        if (clampedNextValue == 0.0)
        {
            return true;
        }

        return Math.Abs(clampedNextValue - currentValue) >= Deadband;
    }
}

public sealed class RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute == null ? null : _ => canExecute())
    {
    }

    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => execute(parameter);

    public event EventHandler? CanExecuteChanged;

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
