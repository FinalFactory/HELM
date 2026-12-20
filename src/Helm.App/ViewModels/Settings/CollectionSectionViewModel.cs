namespace Helm.App.ViewModels.Settings;

/// <summary>
/// Settings → Collection: the Run Mode group, the interactive background service management card right beneath it, and
/// the remaining Collection setting groups.
/// </summary>
public sealed class CollectionSectionViewModel
{
    public CollectionSectionViewModel(FormSectionViewModel form, CollectorServicePanelViewModel service)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(service);
        Form = form;
        Service = service;
        RunModeGroup = form.Groups[0];
        OtherGroups = [.. form.Groups.Skip(1)];
    }

    public FormSectionViewModel Form { get; }

    public CollectorServicePanelViewModel Service { get; }

    public SettingGroupViewModel RunModeGroup { get; }

    public IReadOnlyList<SettingGroupViewModel> OtherGroups { get; }
}
