namespace Helm.App.ViewModels.Palette;

/// <summary>
/// A page with time graphs whose axis switches between logarithmic and linear time. The palette action "Toggle time
/// axis log/linear" switches every page that implements it at once.
/// </summary>
public interface ITimeAxisMode
{
    bool IsLogarithmic { get; set; }
}
