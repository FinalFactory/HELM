using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Helm.App.ViewModels.Settings;

namespace Helm.App.Views.Settings;

public sealed partial class AlertsSectionView : UserControl
{
    private AlertRulesField? _rules;

    public AlertsSectionView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Subscribe();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Unsubscribe();
        base.OnDetachedFromVisualTree(e);
    }

    private void Subscribe()
    {
        Unsubscribe();
        _rules = (DataContext as AlertsSectionViewModel)?.Rules;
        if (_rules is not null)
        {
            _rules.PropertyChanged += OnRulesPropertyChanged;
        }
    }

    private void Unsubscribe()
    {
        if (_rules is not null)
        {
            _rules.PropertyChanged -= OnRulesPropertyChanged;
            _rules = null;
        }
    }

    /// <summary>An opened rule editor scrolls into view, so Save and Cancel are not below the fold.</summary>
    private void OnRulesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AlertRulesField.Editor) || _rules?.Editor is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var editor = this.GetVisualDescendants().OfType<Border>().FirstOrDefault(static b => b.Name == "RuleEditor");
            editor?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }
}
