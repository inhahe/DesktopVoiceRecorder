using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>Property-change plumbing for the view models.</summary>
public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Sets <paramref name="field"/> and raises PropertyChanged; returns false when the value didn't change.</summary>
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Raises PropertyChanged for several properties, e.g. derived ones after their source changed.</summary>
    protected void Raise(params string[] names)
    {
        foreach (var n in names) Raise(n);
    }
}

/// <summary>A command over a delegate. <see cref="Refresh"/> re-queries <see cref="CanExecute"/>.</summary>
public sealed class RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter)) execute(parameter);
    }

    public static void Refresh() => CommandManager.InvalidateRequerySuggested();
}

/// <summary>One entry of a picker: the value, how it reads, and whether it can be picked.</summary>
public sealed record Choice<T>(T Value, string Label, bool IsEnabled = true, string? ToolTip = null)
{
    public override string ToString() => Label;
}
