using Helm.App.ViewModels.Pages;
using Helm.Runtime;

namespace Helm.App.ViewModels;

/// <summary>Creates the view model for a navigation key. One page class per key, each in its own file.</summary>
public static class PageFactory
{
    /// <param name="key">Navigation key.</param>
    /// <param name="title">Title of placeholder pages.</param>
    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    /// <param name="background">Runs slow session calls off the UI thread (system lists); null uses the thread pool.</param>
    public static PageViewModel Create(string key, string title, IHelmSession session, Action<Action>? post,
        Action<Action>? background = null) =>
        key switch
        {
            "overview" => new OverviewViewModel(session, post),
            "processes" => new ProcessesPageViewModel(session, post),
            "performance" => new PerformancePageViewModel(session, post),
            "network" => new NetworkPageViewModel(session, post),
            "storage" => new StoragePageViewModel(session, post),
            "services" => new ServicesPageViewModel(session, post, background),
            "startup" => new StartupPageViewModel(session, post, background),
            "users" => new UsersPageViewModel(session, post, background),
            "hardware" => new HardwarePageViewModel(session, post),
            "history" => new HistoryPageViewModel(session, post),
            "incidents" => new IncidentsPageViewModel(session, post),
            "power" => new PowerPageViewModel(session, post),
            "activity" => new ActivityPageViewModel(session, post, background),
            "settings" => new SettingsPageViewModel(session, post),
            _ => new PlaceholderPageViewModel(key, title),
        };
}
