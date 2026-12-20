using System.Globalization;
using Avalonia.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.Core.Processes;
using Helm.Runtime;

namespace Helm.App.ViewModels.Palette;

public enum PaletteItemKind
{
    Page,
    Action,
    Process,
}

/// <summary>A page or an action the palette offers.</summary>
/// <param name="Title">"Processes", "Sample now".</param>
/// <param name="Detail">A short explanation, or empty.</param>
/// <param name="Keywords">More words that find it ("snapshot", "slow").</param>
/// <param name="Execute">What it does.</param>
public sealed record PaletteCommand(PaletteItemKind Kind, string Title, string Detail, string Keywords, Action Execute);

/// <summary>One result row of the palette.</summary>
public sealed partial class PaletteItemViewModel : ObservableObject
{
    private readonly Action _execute;
    private readonly Action<PaletteItemViewModel> _run;

    internal PaletteItemViewModel(PaletteItemKind kind, string title, string detail, Action execute,
        Action<PaletteItemViewModel> run)
    {
        Kind = kind;
        Title = title;
        Detail = detail;
        _execute = execute;
        _run = run;
    }

    public PaletteItemKind Kind { get; }

    /// <summary>"PAGE", "ACTION", "PROCESS".</summary>
    public string KindLabel => Kind switch
    {
        PaletteItemKind.Page => "PAGE",
        PaletteItemKind.Action => "ACTION",
        _ => "PROCESS",
    };

    public string Title { get; }

    public string Detail { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    internal void Execute() => _execute();

    [RelayCommand]
    private void Run() => _run(this);
}

/// <summary>
/// The command palette behind the title-bar search box (Ctrl+K): go to any page, find a process by name or PID, run
/// an action. Matching is case-insensitive: an exact match ranks first, then a prefix, a word prefix, a substring.
/// Arrow keys move the selection, Enter runs it, Esc closes.
/// </summary>
/// <remarks>UI thread only. Processes are read from <see cref="IHelmSession.Processes"/> when the query changes.</remarks>
public sealed partial class CommandPaletteViewModel : ObservableObject
{
    /// <summary>At most this many processes are listed.</summary>
    public const int MaxProcesses = 8;

    private readonly IHelmSession _session;
    private readonly IReadOnlyList<PaletteCommand> _commands;
    private readonly Action<int> _showProcess;
    private int _selectedIndex = -1;

    /// <param name="session">Process source.</param>
    /// <param name="commands">Pages and actions.</param>
    /// <param name="showProcess">Opens the Processes page on a process id.</param>
    public CommandPaletteViewModel(IHelmSession session, IReadOnlyList<PaletteCommand> commands, Action<int> showProcess)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(showProcess);
        _session = session;
        _commands = commands;
        _showProcess = showProcess;
    }

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResults), nameof(IsEmpty))]
    public partial IReadOnlyList<PaletteItemViewModel> Results { get; private set; } = [];

    public bool HasResults => Results.Count > 0;

    /// <summary>"Nothing matches" is shown.</summary>
    public bool IsEmpty => Results.Count == 0;

    public PaletteItemViewModel? SelectedItem => _selectedIndex >= 0 && _selectedIndex < Results.Count
        ? Results[_selectedIndex]
        : null;

    public int SelectedIndex => _selectedIndex;

    /// <summary>Shows the list for the current query.</summary>
    public void Open()
    {
        Refresh();
        IsOpen = true;
    }

    /// <summary>Hides the list and clears the query.</summary>
    [RelayCommand]
    public void Close()
    {
        IsOpen = false;
        Query = "";
    }

    /// <summary>Moves the selection by <paramref name="delta"/> rows, wrapping around.</summary>
    public void MoveSelection(int delta)
    {
        if (Results.Count == 0)
        {
            return;
        }

        var index = _selectedIndex < 0 ? (delta > 0 ? 0 : Results.Count - 1)
            : ((_selectedIndex + delta) % Results.Count + Results.Count) % Results.Count;
        Select(index);
    }

    /// <summary>Runs the selected result. Returns false when nothing is selected.</summary>
    public bool ExecuteSelected()
    {
        if (SelectedItem is not { } item)
        {
            return false;
        }

        Run(item);
        return true;
    }

    /// <summary>Keyboard handling of the search box. Returns true when the key was used.</summary>
    public bool HandleKey(Key key)
    {
        switch (key)
        {
            case Key.Down:
                if (!IsOpen)
                {
                    Open();
                }
                else
                {
                    MoveSelection(+1);
                }

                return true;
            case Key.Up:
                MoveSelection(-1);
                return IsOpen;
            case Key.Enter:
                return ExecuteSelected();
            case Key.Escape:
                var wasOpen = IsOpen || Query.Length > 0;
                Close();
                return wasOpen;
            default:
                return false;
        }
    }

    partial void OnQueryChanged(string value)
    {
        Refresh();
        if (value.Length > 0)
        {
            IsOpen = true;
        }
    }

    /// <summary>
    /// How well <paramref name="text"/> matches <paramref name="query"/> (case-insensitive): 0 exact, 1 prefix, 2 a
    /// word starts with it, 3 substring; -1 no match. An empty query matches everything with 3.
    /// </summary>
    public static int Score(string text, string query)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length == 0)
        {
            return 3;
        }

        var index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return -1;
        }

        if (index == 0)
        {
            return text.Length == query.Length ? 0 : 1;
        }

        // A later word start ("now" in "Sample now", "app" in "my-app.exe").
        for (var i = index; i >= 0; i = i + 1 < text.Length ? text.IndexOf(query, i + 1, StringComparison.OrdinalIgnoreCase) : -1)
        {
            if (!char.IsLetterOrDigit(text[i - 1]))
            {
                return 2;
            }
        }

        return 3;
    }

    private void Refresh()
    {
        var query = Query.Trim();
        var ranked = new List<(int Score, int Order, PaletteItemViewModel Item)>();
        for (var i = 0; i < _commands.Count; i++)
        {
            var command = _commands[i];
            var score = Best(Score(command.Title, query), Score(command.Keywords, query) is var k and >= 0 ? k + 1 : -1);
            if (score >= 0)
            {
                ranked.Add((score, i, new PaletteItemViewModel(command.Kind, command.Title, command.Detail,
                    command.Execute, Run)));
            }
        }

        if (query.Length > 0)
        {
            AddProcesses(query, ranked);
        }

        ranked.Sort(static (a, b) => a.Score != b.Score ? a.Score.CompareTo(b.Score) : a.Order.CompareTo(b.Order));
        Results = [.. ranked.Select(static r => r.Item)];
        _selectedIndex = -1;
        Select(Results.Count > 0 ? 0 : -1);
    }

    /// <summary>
    /// Processes whose PID starts with the query are listed one by one; name matches are one row per name (the
    /// busiest process, with the count), so "fire" finds Firefox once rather than twelve times.
    /// </summary>
    private void AddProcesses(string query, List<(int Score, int Order, PaletteItemViewModel Item)> ranked)
    {
        var isNumber = query.All(char.IsAsciiDigit);
        var matches = new Dictionary<string, (int Score, ProcessInfo Process, int Count)>(StringComparer.Ordinal);
        foreach (var process in _session.Processes.Processes)
        {
            if (isNumber)
            {
                var pid = process.ProcessId.ToString(CultureInfo.InvariantCulture);
                var pidScore = pid == query ? 0 : pid.StartsWith(query, StringComparison.Ordinal) ? 1 : -1;
                if (pidScore >= 0)
                {
                    matches["#" + pid] = (pidScore, process, 1);
                    continue;
                }
            }

            var score = Score(process.Name, query);
            if (score < 0)
            {
                continue;
            }

            var key = "n" + process.Name;
            matches[key] = matches.TryGetValue(key, out var group)
                ? (group.Score, Cpu(process) > Cpu(group.Process) ? process : group.Process, group.Count + 1)
                : (score, process, 1);
        }

        // Best match first; among equals the busiest process, which is most likely the one meant.
        var sorted = matches.Values.ToList();
        sorted.Sort(static (a, b) => a.Score != b.Score
            ? a.Score.CompareTo(b.Score)
            : Cpu(b.Process).CompareTo(Cpu(a.Process)));
        var formatter = ValueFormatter.Default;
        var order = 1000;
        foreach (var (score, process, count) in sorted.Take(MaxProcesses))
        {
            var pid = process.ProcessId;
            var detail = "PID " + pid.ToString(CultureInfo.InvariantCulture) + " · " +
                formatter.Format(process.CpuPercent, Core.Sensors.SensorUnit.Percent) + " · " +
                formatter.Format(process.WorkingSetBytes, Core.Sensors.SensorUnit.Byte) +
                (count > 1 ? " · ×" + count.ToString(CultureInfo.InvariantCulture) : "");
            // Processes rank after pages and actions of the same quality: navigation is what Ctrl+K is mostly for.
            ranked.Add((score, order++, new PaletteItemViewModel(PaletteItemKind.Process, process.Name, detail,
                () => _showProcess(pid), Run)));
        }
    }

    private void Run(PaletteItemViewModel item)
    {
        Close();
        item.Execute();
    }

    private void Select(int index)
    {
        if (SelectedItem is { } previous)
        {
            previous.IsSelected = false;
        }

        _selectedIndex = index;
        if (SelectedItem is { } current)
        {
            current.IsSelected = true;
        }

        OnPropertyChanged(nameof(SelectedItem));
        OnPropertyChanged(nameof(SelectedIndex));
    }

    private static int Best(int a, int b) => a < 0 ? b : b < 0 ? a : Math.Min(a, b);

    private static double Cpu(ProcessInfo process) => double.IsNaN(process.CpuPercent) ? -1 : process.CpuPercent;
}
