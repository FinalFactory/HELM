using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.Runtime;

namespace Helm.App.ViewModels.SystemLists;

/// <summary>A sortable column header of a system list: "STATE ↑" while sorted by it.</summary>
public sealed partial class ListColumnViewModel : ObservableObject
{
    private readonly Action<ListColumnViewModel> _sort;

    internal ListColumnViewModel(string key, string title, bool descendingFirst, Action<ListColumnViewModel> sort)
    {
        Key = key;
        Title = title;
        DescendingFirst = descendingFirst;
        _sort = sort;
        Text = title;
    }

    public string Key { get; }

    public string Title { get; }

    /// <summary>Numbers and times sort largest / newest first; text sorts A–Z first.</summary>
    public bool DescendingFirst { get; }

    [ObservableProperty]
    public partial bool IsSorted { get; private set; }

    /// <summary>The title, with an arrow while sorted by this column.</summary>
    [ObservableProperty]
    public partial string Text { get; private set; }

    internal void Refresh(bool sorted, bool descending)
    {
        IsSorted = sorted;
        Text = sorted ? Title + (descending ? " ↓" : " ↑") : Title;
    }

    [RelayCommand]
    private void Sort() => _sort(this);
}

/// <summary>
/// The table behind the System pages (spec section 7: "platform-specific lists behind one common table control"):
/// a list read from the session on demand, filtered by text, sorted by any column, with the selection kept across
/// refreshes. A list the platform cannot provide is null: the page then explains that instead of showing an empty
/// table.
/// </summary>
/// <remarks>
/// The lists are read off the UI thread (a remote collector answers over IPC; Windows takes a few milliseconds to
/// enumerate services), at most one read at a time, when the page is shown, on Refresh, and every
/// <see cref="RefreshInterval"/> while it is shown. Nothing is read while the page is hidden.
/// </remarks>
/// <typeparam name="TItem">The platform record (<c>ServiceInfo</c>, <c>StartupItem</c>, <c>UserSession</c>).</typeparam>
/// <typeparam name="TRow">Its row view model.</typeparam>
public abstract partial class SystemListPageViewModel<TItem, TRow> : PageViewModel
    where TRow : class
{
    private readonly Action<Action>? _post;
    private readonly Action<Action> _background;
    private readonly UiCoalescer _samples;
    private IReadOnlyList<TItem>? _items;
    private bool _active;
    private bool _loading;
    private bool _again;
    private bool _rebuilding;
    private DateTimeOffset _lastLoad = DateTimeOffset.MinValue;
    private ListColumnViewModel _sortColumn;
    private bool _sortDescending;

    /// <param name="key">Navigation key.</param>
    /// <param name="title">Page title.</param>
    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    /// <param name="background">Runs the reads off the UI thread; null uses the thread pool (tests run them inline).</param>
    /// <param name="columns">Sortable columns: key, title, whether it sorts descending first.</param>
    /// <param name="sortKey">The column sorted by at first.</param>
    protected SystemListPageViewModel(string key, string title, IHelmSession session, Action<Action>? post,
        Action<Action>? background, IReadOnlyList<(string Key, string Title, bool DescendingFirst)> columns,
        string sortKey)
        : base(key, title)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(columns);
        Session = session;
        _post = post;
        _background = background ?? (static work => ThreadPool.QueueUserWorkItem(static w => w(), work, false));
        Columns = [.. columns.Select(c => new ListColumnViewModel(c.Key, c.Title, c.DescendingFirst, Sort))];
        _sortColumn = Columns.FirstOrDefault(c => c.Key == sortKey) ?? Columns[0];
        _sortDescending = _sortColumn.DescendingFirst;
        RefreshHeaders();
        _samples = new UiCoalescer(OnSample, post);
    }

    protected IHelmSession Session { get; }

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    /// <summary>How often the list is read again while the page is shown; <see cref="TimeSpan.Zero"/> only on demand.</summary>
    protected virtual TimeSpan RefreshInterval => TimeSpan.FromSeconds(5);

    public IReadOnlyList<ListColumnViewModel> Columns { get; }

    /// <summary>The filtered, sorted rows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows), nameof(HasNoMatches))]
    public partial IReadOnlyList<TRow> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial TRow? SelectedRow { get; set; }

    /// <summary>Case-insensitive text filter over the row's texts.</summary>
    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    /// <summary>The first read is under way: the table shows "Reading …".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsTable), nameof(ShowsMessage), nameof(MessageText))]
    public partial bool IsLoading { get; private set; } = true;

    /// <summary>The platform (or the collector) cannot provide this list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsTable), nameof(ShowsMessage), nameof(MessageText))]
    public partial bool IsUnsupported { get; private set; }

    /// <summary>Why the last read failed (the OS or IPC message); null after a good read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; private set; }

    public bool HasError => ErrorText is not null;

    /// <summary>"212 services · 87 running", or the match count while filtering.</summary>
    [ObservableProperty]
    public partial string CountText { get; private set; } = "";

    public bool HasRows => Rows.Count > 0;

    /// <summary>A filter is set and nothing matches it.</summary>
    public bool HasNoMatches => Rows.Count == 0 && _items is { Count: > 0 };

    /// <summary>The table is shown (rather than a message instead of it).</summary>
    public bool ShowsTable => !IsUnsupported && !(IsLoading && _items is null);

    public bool ShowsMessage => !ShowsTable;

    /// <summary>Why there is no table: reading, or not available here.</summary>
    public string MessageText => IsUnsupported ? UnsupportedText : "Reading …";

    /// <summary>Why the list is not available on this platform or with this collector, and what would make it so.</summary>
    protected abstract string UnsupportedText { get; }

    /// <summary>Reads the list on a background thread; null when it is not available.</summary>
    protected abstract IReadOnlyList<TItem>? Fetch();

    /// <summary>A row for an item; <paramref name="previous"/> is the row of the same key from the last read, to update.</summary>
    protected abstract TRow CreateRow(TItem item, TRow? previous);

    /// <summary>Identity of an item across reads (selection and row reuse).</summary>
    protected abstract string ItemKey(TItem item);

    /// <summary>The <see cref="ItemKey"/> of the item a row shows.</summary>
    protected abstract string RowKey(TRow row);

    protected abstract bool Matches(TRow row, string filter);

    /// <summary>Compares two rows by a column, ascending.</summary>
    protected abstract int Compare(TRow a, TRow b, string column);

    /// <summary>The count line for all rows and the shown ones.</summary>
    protected abstract string Count(IReadOnlyList<TRow> all, int shown, bool filtered);

    /// <summary>All rows of the last read, unfiltered.</summary>
    protected IReadOnlyList<TRow> AllRows { get; private set; } = [];

    public override void SetActive(bool active)
    {
        if (active == _active)
        {
            return;
        }

        _active = active;
        if (active)
        {
            Session.SampleArrived += _samples.Request;
            Refresh();
        }
        else
        {
            Session.SampleArrived -= _samples.Request;
        }
    }

    /// <summary>Reads the list again (a read under way is followed by one more).</summary>
    [RelayCommand]
    public void Refresh()
    {
        if (_loading)
        {
            _again = true;
            return;
        }

        _loading = true;
        _lastLoad = Now();
        Background(() =>
        {
            IReadOnlyList<TItem>? items;
            string? error = null;
            try
            {
                items = Fetch();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or Win32Exception or ObjectDisposedException)
            {
                items = null;
                error = ex.Message;
            }

            Post(() => Loaded(items, error));
        });
    }

    partial void OnFilterTextChanged(string value) => Rebuild();

    partial void OnSelectedRowChanged(TRow? value)
    {
        // A rebuild replaces the rows: the list clears its selection for a moment before the row is selected again.
        // That is not the user moving the selection (it would drop a pending confirmation); Rebuild reports a real change.
        if (!_rebuilding)
        {
            OnSelectionChanged();
        }
    }

    /// <summary>The selected row changed (by the user, or because a refresh replaced it).</summary>
    protected virtual void OnSelectionChanged()
    {
    }

    /// <summary>Runs work off the UI thread (reads, actions).</summary>
    protected void Background(Action work) => _background(work);

    /// <summary>Called with the result of an action (start, stop) so the row shows its new state soon.</summary>
    protected void RefreshSoon() => Refresh();

    private void Loaded(IReadOnlyList<TItem>? items, string? error)
    {
        _loading = false;
        ErrorText = error is null ? null : "Could not read the list: " + error;
        if (error is not null && _items is not null)
        {
            // A failed re-read keeps the list it had; the next interval tries again.
        }
        else
        {
            _items = items;
            IsUnsupported = items is null && error is null;
            var previous = new Dictionary<string, TRow>(StringComparer.Ordinal);
            foreach (var row in AllRows)
            {
                previous.TryAdd(RowKey(row), row);
            }

            var rows = new List<TRow>(items?.Count ?? 0);
            foreach (var item in items ?? [])
            {
                // A key the list repeats gets a row of its own (only the first reuses the previous row).
                rows.Add(CreateRow(item, previous.Remove(ItemKey(item), out var existing) ? existing : null));
            }

            AllRows = rows;
            Rebuild();
            OnLoaded();
        }

        IsLoading = false;
        if (_again)
        {
            _again = false;
            Refresh();
        }
    }

    /// <summary>A read finished and the rows were rebuilt (session capabilities may have changed with it).</summary>
    protected virtual void OnLoaded()
    {
    }

    private void Rebuild()
    {
        var filter = FilterText.Trim();
        var shown = new List<TRow>(AllRows.Count);
        foreach (var row in AllRows)
        {
            if (filter.Length == 0 || Matches(row, filter))
            {
                shown.Add(row);
            }
        }

        var column = _sortColumn.Key;
        var descending = _sortDescending;
        shown.Sort((a, b) =>
        {
            var order = Compare(a, b, column);
            if (order == 0)
            {
                // Stable, readable tie-break: the row key ascending.
                return string.Compare(RowKey(a), RowKey(b), StringComparison.OrdinalIgnoreCase);
            }

            return descending ? -order : order;
        });

        var selectedKey = SelectedRow is { } selected ? RowKey(selected) : null;
        var previous = SelectedRow;
        _rebuilding = true;
        try
        {
            Rows = shown;
            SelectedRow = selectedKey is null ? null : shown.FirstOrDefault(r => RowKey(r) == selectedKey);
        }
        finally
        {
            _rebuilding = false;
        }

        if (!ReferenceEquals(previous, SelectedRow))
        {
            // Same key, new row (actions follow its new state), or the row is gone (filtered out, removed).
            OnSelectionChanged();
        }
        CountText = _items is null ? "" : Count(AllRows, shown.Count, filter.Length > 0);
        OnPropertyChanged(nameof(ShowsTable));
        OnPropertyChanged(nameof(ShowsMessage));
    }

    private void Sort(ListColumnViewModel column)
    {
        if (ReferenceEquals(column, _sortColumn))
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = column;
            _sortDescending = column.DescendingFirst;
        }

        RefreshHeaders();
        Rebuild();
    }

    private void RefreshHeaders()
    {
        foreach (var column in Columns)
        {
            column.Refresh(ReferenceEquals(column, _sortColumn), _sortDescending);
        }
    }

    private void OnSample()
    {
        if (_active && RefreshInterval > TimeSpan.Zero && Now() - _lastLoad >= RefreshInterval)
        {
            Refresh();
        }
    }

    /// <summary>The session's clock: the latest sample (so tests with a manual clock control refreshes).</summary>
    private DateTimeOffset Now() => Session.Latest is { Sequence: > 0 } latest ? latest.Time : DateTimeOffset.UtcNow;

    /// <summary>Runs work on the UI thread.</summary>
    protected void Post(Action action)
    {
        if (_post is not null)
        {
            _post(action);
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _active)
        {
            Session.SampleArrived -= _samples.Request;
            _active = false;
        }

        base.Dispose(disposing);
    }
}
