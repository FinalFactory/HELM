namespace Helm.App.ViewModels.Performance;

/// <summary>A hardware component with its static facts (Hardware page, "Devices").</summary>
/// <param name="Kind">Upper-case kind label ("GPU").</param>
/// <param name="Name">Component name.</param>
/// <param name="Id">Component id.</param>
/// <param name="Facts">Properties as labelled texts.</param>
public sealed record HardwareDeviceViewModel(string Kind, string Name, string Id, IReadOnlyList<FactViewModel> Facts);
