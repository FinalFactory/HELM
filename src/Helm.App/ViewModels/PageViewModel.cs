using CommunityToolkit.Mvvm.ComponentModel;

namespace Helm.App.ViewModels;

/// <summary>A page in the content area. Pages are created once and kept, so switching back is instant.</summary>
public abstract class PageViewModel : ObservableObject, IDisposable
{
    protected PageViewModel(string key, string title)
    {
        Key = key;
        Title = title;
    }

    /// <summary>Navigation key ("overview", "processes", …).</summary>
    public string Key { get; }

    public string Title { get; }

    /// <summary>Called when the page becomes visible or hidden, so it can ask the session for what it shows.</summary>
    public virtual void SetActive(bool active)
    {
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
    }
}

/// <summary>Stand-in for pages that are not built yet.</summary>
public sealed class PlaceholderPageViewModel(string key, string title) : PageViewModel(key, title)
{
    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    public string Message { get; } = "This view is not built yet.";
}
