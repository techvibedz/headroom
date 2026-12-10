using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;

namespace Headroom.App.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => execute();
}

public sealed class TileVm(string label) : ObservableObject
{
    private string _value = "—";
    private string _sub = "";
    private Brush? _accent;

    public string Label { get; } = label;
    public string Value { get => _value; set => Set(ref _value, value); }
    public string Sub { get => _sub; set => Set(ref _sub, value); }
    public Brush? Accent { get => _accent; set => Set(ref _accent, value); }

    public void Update(string value, string sub = "", Brush? accent = null)
    {
        Value = value;
        Sub = sub;
        Accent = accent;
    }
}

public sealed class ProcessRowVm(int pid, string name) : ObservableObject
{
    private string _fps = "";
    public int Pid { get; } = pid;
    public string Name { get; } = name;
    public string Fps { get => _fps; set => Set(ref _fps, value); }
}

public sealed record FindingVm(string Severity, string Title, string Detail, Brush Brush);

public sealed record InfoRow(string Key, string Value);

public sealed record InfoSectionVm(string Title, IReadOnlyList<InfoRow> Rows);

public sealed record VerdictVm(
    string Rank,
    string Title,
    string ConfidenceLabel,
    double ConfidencePct,
    Brush Brush,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<string> Actions);

public sealed record TweakVm(
    string Title,
    string? TargetLabel,
    string Description,
    string Impact,
    string Current,
    string StatusText,
    Brush StatusBrush,
    string? ActionText,
    ICommand? Action)
{
    public bool HasAction => Action != null;
    public bool HasTarget => TargetLabel != null;
}

public sealed record BenchRunVm(string Label, string Status, Brush Brush);

public sealed record MetricRowVm(string Name, string Baseline, string Change, string Delta, string Ci, string Verdict, Brush Brush, string Note)
{
    public bool HasNote => Note.Length > 0;
}
