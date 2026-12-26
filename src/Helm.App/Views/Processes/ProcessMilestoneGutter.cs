using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Processes;

namespace Helm.App.Views.Processes;

/// <summary>
/// Left-side value-threshold milestone ruler for one row of a sorted process list. Draws a quiet vertical hairline
/// rail; on rows where the sorted column crosses a magnitude threshold (for example 75%, 50%, 25%, 10%, 5% for CPU,
/// or 4 GiB, 1 GiB, 256 MiB for memory), draws a metric-tinted tick at the top boundary and a compact mono label.
/// </summary>
public sealed class ProcessMilestoneGutter : Control
{
    private const double FontSize = 10;

    private ProcessRowViewModel? _row;
    private bool _attached;
    private GutterPalette? _palette;
    private string? _cachedLabel;
    private IBrush? _cachedBrush;
    private FormattedText? _cachedText;

    /// <summary>The milestone label currently rendered (for tests).</summary>
    public string? Label => _row?.Milestone.Label;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Attach(DataContext as ProcessRowViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _palette = null;
        _cachedText = null;
        Attach(DataContext as ProcessRowViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        Attach(null);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        ToolTip.SetTip(this, _row?.MilestoneToolTip());
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ToolTip.SetTip(this, null);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        // Transparent fill so hovering anywhere on the gutter shows the band tooltip.
        context.FillRectangle(Brushes.Transparent, bounds);
        if (_row is not { ShowMilestoneRail: true } row)
        {
            return;
        }

        var palette = _palette ??= GutterPalette.From(this);
        var railX = Math.Round(bounds.Width - 4) + 0.5;
        var milestone = row.Milestone;
        var railTop = milestone.IsTop ? 0.5 : 0;
        context.DrawLine(palette.RailPen, new Point(railX, railTop), new Point(railX, bounds.Height));

        if (!milestone.HasLabel || milestone.Label is not { } label)
        {
            return;
        }

        var tickPen = palette.TickPen(row.MilestoneBar);
        // Horizontal boundary tick at the top edge of the row, plus a short corner drop on the rail.
        context.DrawLine(tickPen, new Point(railX - 4, 0.5), new Point(bounds.Width, 0.5));
        context.DrawLine(tickPen, new Point(railX, 0.5), new Point(railX, Math.Min(5.5, bounds.Height)));

        var textBrush = milestone.Band <= 0 ? palette.Muted : palette.Secondary;
        var formatted = GetFormattedText(label, textBrush, palette.Typeface);
        var x = Math.Max(0, railX - 7 - formatted.WidthIncludingTrailingWhitespace);
        var y = bounds.Height <= 26 ? 2 : 3;
        context.DrawText(formatted, new Point(x, y));
    }

    private FormattedText GetFormattedText(string label, IBrush brush, Typeface typeface)
    {
        if (_cachedText is not null && ReferenceEquals(_cachedBrush, brush) &&
            string.Equals(_cachedLabel, label, StringComparison.Ordinal))
        {
            return _cachedText;
        }

        _cachedLabel = label;
        _cachedBrush = brush;
        _cachedText = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, FontSize, brush)
        {
            MaxLineCount = 1,
        };
        return _cachedText;
    }

    private void Attach(ProcessRowViewModel? row)
    {
        row = _attached ? row : null;
        if (ReferenceEquals(row, _row))
        {
            return;
        }

        if (_row is not null)
        {
            _row.PropertyChanged -= OnRowChanged;
        }

        _row = row;
        if (row is not null)
        {
            row.PropertyChanged += OnRowChanged;
        }

        InvalidateVisual();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProcessRowViewModel.Milestone) or nameof(ProcessRowViewModel.ShowMilestoneRail))
        {
            if (IsPointerOver)
            {
                ToolTip.SetTip(this, _row?.MilestoneToolTip());
            }

            InvalidateVisual();
        }
    }

    private sealed class GutterPalette
    {
        private static GutterPalette? s_shared;

        private GutterPalette(StyledElement owner, FontFamily family)
        {
            Family = family;
            Typeface = new Typeface(family);
            Secondary = Brush(owner, "Helm.Brush.Text.Secondary", 0xFF9AA6B8);
            Muted = Brush(owner, "Helm.Brush.Text.Muted", 0xFF7C8798);
            Line = Brush(owner, "Helm.Brush.Line", 0xFF222A36);
            RailPen = new Pen(Line, 1);
            DefaultTickPen = new Pen(Muted, 1);
            CpuTickPen = new Pen(Brush(owner, "Helm.Brush.Metric.Cpu", 0xFF4FD1E0), 1);
            MemoryTickPen = new Pen(Brush(owner, "Helm.Brush.Metric.Memory", 0xFFA78BFA), 1);
            DiskTickPen = new Pen(Brush(owner, "Helm.Brush.Metric.Disk", 0xFF6BA6FF), 1);
            NetworkTickPen = new Pen(Brush(owner, "Helm.Brush.Metric.Network", 0xFF5FD39A), 1);
            GpuTickPen = new Pen(Brush(owner, "Helm.Brush.Metric.Gpu", 0xFFF2B45A), 1);
        }

        public FontFamily Family { get; }
        public Typeface Typeface { get; }
        public IBrush Secondary { get; }
        public IBrush Muted { get; }
        public IBrush Line { get; }
        public Pen RailPen { get; }
        private Pen DefaultTickPen { get; }
        private Pen CpuTickPen { get; }
        private Pen MemoryTickPen { get; }
        private Pen DiskTickPen { get; }
        private Pen NetworkTickPen { get; }
        private Pen GpuTickPen { get; }

        public Pen TickPen(ProcessCellBar bar) => bar switch
        {
            ProcessCellBar.Cpu => CpuTickPen,
            ProcessCellBar.Memory => MemoryTickPen,
            ProcessCellBar.Disk => DiskTickPen,
            ProcessCellBar.Network => NetworkTickPen,
            ProcessCellBar.Gpu => GpuTickPen,
            _ => DefaultTickPen,
        };

        public static GutterPalette From(StyledElement owner)
        {
            var family = Find<FontFamily>(owner, "Helm.Font.Mono") ?? FontFamily.Default;
            var line = Find<IBrush>(owner, "Helm.Brush.Line");
            if (s_shared is { } shared && ReferenceEquals(shared.Family, family) &&
                line is not null && ReferenceEquals(shared.Line, line))
            {
                return shared;
            }

            return s_shared = new GutterPalette(owner, family);
        }

        private static T? Find<T>(StyledElement owner, string key) =>
            owner.TryFindResource(key, out var value) && value is T typed ? typed : default;

        private static IBrush Brush(StyledElement owner, string key, uint fallback) =>
            Find<IBrush>(owner, key) ?? new ImmutableSolidColorBrush(fallback);
    }
}
