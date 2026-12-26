using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Helm.App.Diagnostics;
using Helm.App.ViewModels;

namespace Helm.App.Views.Processes;

/// <summary>
/// One row of the process list. The name cell is a real child (expander, name, count); every other visible column is
/// drawn by this panel from the row's values: a mono text in the column's tone, right-aligned for numbers, a thin
/// inline bar under CPU, memory, disk, network and GPU, and an arrow for the memory trend. Drawing instead of one
/// TextBlock per cell keeps a row at one control however many columns are shown, and a changed value costs one text
/// layout and a redraw of this row, never a layout pass of the list (the row's height and the column widths do not
/// depend on values). Texts that the mono font covers and that fit are drawn as glyph runs from a shared glyph map
/// (no text shaping: the font has fixed advances); anything else (other scripts, text to trim) goes through
/// <see cref="FormattedText"/>. Cell tooltips (the memory change, the power estimate, why a value is missing, long
/// paths) follow the pointer.
/// </summary>
public sealed class ProcessRowPanel : ProcessColumnsPanel
{
    private const double BarHeight = 2;
    private const double BarGap = 3;
    private const double ArrowWidth = 7;
    private const double ArrowHeight = 6;
    private const double ArrowGap = 4;

    private static readonly StreamGeometry UpArrow = Triangle(ProcessCellEmphasis.Up);
    private static readonly StreamGeometry DownArrow = Triangle(ProcessCellEmphasis.Down);
    private static readonly StreamGeometry FlatArrow = Triangle(ProcessCellEmphasis.Flat);

    private readonly string?[] _texts = new string?[ProcessColumns.Count];
    private readonly GlyphRun?[] _runs = new GlyphRun?[ProcessColumns.Count];
    private readonly FormattedText?[] _layouts = new FormattedText?[ProcessColumns.Count];
    private readonly double[] _textWidths = new double[ProcessColumns.Count];
    private readonly double[] _layoutWidths = new double[ProcessColumns.Count];
    private readonly IBrush?[] _brushes = new IBrush?[ProcessColumns.Count];
    private readonly CellLayer _layer;
    private ProcessRowViewModel? _row;
    private bool _attached;
    private ProcessColumn? _tipColumn;
    private CellPalette? _palette;

    public ProcessRowPanel()
    {
        // Below the name cell, so the expander and the name stay on top for pointer and focus.
        _layer = new CellLayer(this);
        Children.Insert(0, _layer);
    }

    /// <summary>The row shown (the DataContext).</summary>
    public ProcessRowViewModel? Row => _row;

    /// <summary>The text a cell shows now (tests, accessibility); formats it when it was not drawn yet.</summary>
    public string CellText(ProcessColumn column) =>
        _row is null ? "" : _texts[(int)column] ?? _row.CellText(column);

    /// <summary>Drawn columns: every visible column without a child control.</summary>
    public IEnumerable<ProcessColumn> DrawnColumns
    {
        get
        {
            foreach (var column in CurrentLayout.Columns)
            {
                if (!HasChild(column))
                {
                    yield return column;
                }
            }
        }
    }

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
        Attach(DataContext as ProcessRowViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        Attach(null);
    }

    protected override bool IsCell(Control child) => !ReferenceEquals(child, _layer);

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        _layer.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        _layer.Arrange(new Rect(finalSize));
        foreach (var column in CurrentLayout.Columns)
        {
            var i = (int)column;
            if (!_layoutWidths[i].Equals(ColumnWidth(column)))
            {
                // Narrower or wider: trimmed differently.
                Forget(i);
            }
        }

        return size;
    }

    private void RenderCells(DrawingContext context)
    {
        // Transparent, not empty: the whole row takes the pointer (tooltips), as a cell control would.
        context.FillRectangle(Brushes.Transparent, new Rect(_layer.Bounds.Size));
        if (_row is not { } row)
        {
            return;
        }

        using var measure = PerfCounters.Start(PerfCounter.InlineBarRender);
        var palette = _palette ??= CellPalette.From(this);
        var height = Bounds.Height;
        if (row.ShowMilestoneRail && row.Milestone.HasLabel && !row.Milestone.IsTop)
        {
            // Subtle band divider spanning the row when a sorted value-threshold milestone crosses.
            context.FillRectangle(palette.BandLine, new Rect(0, 0, Bounds.Width, 1));
        }

        var lineHeight = palette.LineHeight;
        foreach (var column in CurrentLayout.Columns)
        {
            if (HasChild(column))
            {
                continue;
            }

            var i = (int)column;
            var spec = ProcessColumns.Spec(column);
            var x = ColumnX(column);
            var width = ColumnWidth(column);
            var emphasis = row.Emphasis(column);
            var text = _texts[i] ??= row.CellText(column);
            if (_runs[i] is null && _layouts[i] is null)
            {
                Prepare(i, text, column, width, palette, palette.Foreground(spec.Tone, emphasis));
            }

            var bar = spec.Bar != ProcessCellBar.None;
            var top = Math.Round((height - (lineHeight + (bar ? BarGap + BarHeight : 0))) / 2);
            var left = spec.IsNumeric ? x + width - _textWidths[i] : x;
            if (_runs[i] is { } run)
            {
                using (context.PushTransform(Matrix.CreateTranslation(left, top)))
                {
                    context.DrawGlyphRun(_brushes[i], run);
                }
            }
            else if (_layouts[i] is { } layout && text.Length > 0)
            {
                context.DrawText(layout, new Point(left, top));
            }

            if (bar)
            {
                var barTop = top + lineHeight + BarGap;
                context.FillRectangle(palette.Track, new Rect(x, barTop, width, BarHeight));
                var fraction = row.BarFraction(column);
                if (fraction > 0)
                {
                    context.FillRectangle(palette.BarBrush(spec.Bar), new Rect(x, barTop, width * fraction, BarHeight));
                }
            }

            if (column == ProcessColumn.MemoryTrend)
            {
                DrawTrend(context, palette, emphasis, text.Length > 0 ? left - ArrowGap : x + width, height);
            }
        }
    }

    /// <summary>
    /// Builds what draws a cell's text: a glyph run when the mono font has every character and the text fits, else a
    /// formatted text that trims.
    /// </summary>
    private void Prepare(int i, string text, ProcessColumn column, double width, CellPalette palette, IBrush brush)
    {
        var available = column == ProcessColumn.MemoryTrend ? width - ArrowWidth - ArrowGap : width;
        _layoutWidths[i] = width;
        _brushes[i] = brush;
        if (palette.TryCreateRun(text, available, column == ProcessColumn.Path, out var run, out var runWidth))
        {
            _runs[i] = run;
            _textWidths[i] = runWidth;
            return;
        }

        var layout = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            palette.Typeface, palette.FontSize, brush)
        {
            MaxTextWidth = Math.Max(1, available),
            MaxLineCount = 1,
            Trimming = column == ProcessColumn.Path ? TextTrimming.PrefixCharacterEllipsis
                : TextTrimming.CharacterEllipsis,
        };
        _layouts[i] = layout;
        _textWidths[i] = layout.WidthIncludingTrailingWhitespace;
    }

    private void Forget(int i)
    {
        _runs[i] = null;
        _layouts[i] = null;
        _layoutWidths[i] = double.NaN;
    }

    private void OnLayerPointerMoved(PointerEventArgs e)
    {
        var column = ColumnAt(e.GetPosition(this).X);
        if (column == _tipColumn)
        {
            return;
        }

        _tipColumn = column;
        ToolTip.SetTip(_layer, column is { } c && !HasChild(c) ? _row?.CellToolTip(c) : null);
    }

    private void OnLayerPointerExited()
    {
        _tipColumn = null;
        ToolTip.SetTip(_layer, null);
    }

    /// <summary>The tooltip of the cell under the pointer, or null (tests).</summary>
    internal object? CurrentToolTip => ToolTip.GetTip(_layer);

    /// <summary>Shows the tooltip of a cell as if the pointer were over it (tests).</summary>
    internal void PointAt(ProcessColumn column)
    {
        _tipColumn = column;
        ToolTip.SetTip(_layer, HasChild(column) ? null : _row?.CellToolTip(column));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this);

    private bool HasChild(ProcessColumn column)
    {
        foreach (var child in Children)
        {
            if (IsCell(child) && GetColumn(child) == column)
            {
                return true;
            }
        }

        return false;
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
        Array.Clear(_texts);
        Array.Clear(_runs);
        Array.Clear(_layouts);
        _tipColumn = null;
        if (row is not null)
        {
            row.PropertyChanged += OnRowChanged;
            Layout = row.Layout;
        }

        _layer.InvalidateVisual();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_row is not { } row)
        {
            return;
        }

        if (e.PropertyName == nameof(ProcessRowViewModel.ChangedColumns))
        {
            var changed = row.ChangedColumns;
            for (var i = 0; i < _texts.Length; i++)
            {
                if ((changed & (1UL << i)) != 0)
                {
                    _texts[i] = null;
                    Forget(i);
                }
            }

            if (_tipColumn is { } column && (changed & ProcessColumns.Bit(column)) != 0)
            {
                // The tooltip under the pointer follows the value.
                ToolTip.SetTip(_layer, row.CellToolTip(column));
            }

            _layer.InvalidateVisual();
        }
        else if (e.PropertyName == nameof(ProcessRowViewModel.Layout))
        {
            Layout = row.Layout;
            _layer.InvalidateVisual();
        }
        else if (e.PropertyName is nameof(ProcessRowViewModel.Milestone) or nameof(ProcessRowViewModel.ShowMilestoneRail))
        {
            _layer.InvalidateVisual();
        }
    }

    private static void DrawTrend(DrawingContext context, CellPalette palette, ProcessCellEmphasis emphasis, double right,
        double height)
    {
        var brush = palette.Foreground(ProcessCellTone.Primary, emphasis);
        var left = right - ArrowWidth;
        var top = Math.Round((height - ArrowHeight) / 2);
        // Up, down, or pointing ahead for steady: never a bar, which would read like the dash of a missing value.
        var arrow = emphasis switch
        {
            ProcessCellEmphasis.Up => UpArrow,
            ProcessCellEmphasis.Down => DownArrow,
            ProcessCellEmphasis.Flat => FlatArrow,
            _ => null,
        };
        if (arrow is not null)
        {
            using (context.PushTransform(Matrix.CreateTranslation(left, top)))
            {
                context.DrawGeometry(brush, null, arrow);
            }
        }
    }

    private static StreamGeometry Triangle(ProcessCellEmphasis direction)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        switch (direction)
        {
            case ProcessCellEmphasis.Up:
                g.BeginFigure(new Point(0, ArrowHeight), true);
                g.LineTo(new Point(ArrowWidth / 2, 0));
                g.LineTo(new Point(ArrowWidth, ArrowHeight));
                break;
            case ProcessCellEmphasis.Down:
                g.BeginFigure(new Point(0, 0), true);
                g.LineTo(new Point(ArrowWidth / 2, ArrowHeight));
                g.LineTo(new Point(ArrowWidth, 0));
                break;
            default:
                // Steady: a smaller triangle pointing right, in the muted colour.
                g.BeginFigure(new Point(1.5, 0.5), true);
                g.LineTo(new Point(ArrowWidth - 1, ArrowHeight / 2));
                g.LineTo(new Point(1.5, ArrowHeight - 0.5));
                break;
        }

        g.EndFigure(true);
        return geometry;
    }

    /// <summary>Draws the cells of its row panel (a panel cannot draw itself) and takes the pointer for tooltips.</summary>
    private sealed class CellLayer(ProcessRowPanel owner) : Control
    {
        public override void Render(DrawingContext context) => owner.RenderCells(context);

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            owner.OnLayerPointerMoved(e);
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            owner.OnLayerPointerExited();
        }
    }

    /// <summary>
    /// Theme brushes, the mono font and its glyph map, from the app's tokens. Shared by every row while the tokens are
    /// the same objects (they are static resources), so the glyph map fills once.
    /// </summary>
    private sealed class CellPalette
    {
        private static CellPalette? s_shared;

        private readonly Dictionary<char, (ushort Glyph, double Advance)> _glyphs = [];
        private readonly GlyphTypeface? _glyphTypeface;
        private readonly double _scale;
        private readonly double _ascent;

        private CellPalette(StyledElement owner, FontFamily family, double fontSize)
        {
            Family = family;
            Typeface = new Typeface(family);
            FontSize = fontSize;
            Primary = Brush(owner, "Helm.Brush.Text.Primary", 0xFFE6EBF2);
            Secondary = Brush(owner, "Helm.Brush.Text.Secondary", 0xFF9AA6B8);
            Muted = Brush(owner, "Helm.Brush.Text.Muted", 0xFF7C8798);
            Track = Brush(owner, "Helm.Brush.Line.Faint", 0xFF1A202A);
            BandLine = Brush(owner, "Helm.Brush.Line", 0xFF222A36);
            Warn = Brush(owner, "Helm.Brush.State.Warn", 0xFFF2B45A);
            Ok = Brush(owner, "Helm.Brush.State.Ok", 0xFF5FD39A);
            Cpu = Brush(owner, "Helm.Brush.Metric.Cpu", 0xFF4FD1E0);
            Memory = Brush(owner, "Helm.Brush.Metric.Memory", 0xFFA78BFA);
            Disk = Brush(owner, "Helm.Brush.Metric.Disk", 0xFF6BA6FF);
            Network = Brush(owner, "Helm.Brush.Metric.Network", 0xFF5FD39A);
            Gpu = Brush(owner, "Helm.Brush.Metric.Gpu", 0xFFF2B45A);
            var glyphs = Typeface.GlyphTypeface;
            var metrics = glyphs.Metrics;
            _scale = metrics.DesignEmHeight > 0 ? fontSize / metrics.DesignEmHeight : 0;
            _ascent = -metrics.Ascent * _scale;
            LineHeight = (metrics.Descent - metrics.Ascent + metrics.LineGap) * _scale;
            _glyphTypeface = _scale > 0 ? glyphs : null;
            if (LineHeight <= 0)
            {
                LineHeight = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface,
                    fontSize, Primary).Height;
            }
        }

        public FontFamily Family { get; }
        public Typeface Typeface { get; }

        /// <summary>Height of a line of the mono font at the cell size.</summary>
        public double LineHeight { get; }
        public double FontSize { get; }
        public IBrush Primary { get; }
        public IBrush Secondary { get; }
        public IBrush Muted { get; }
        public IBrush Track { get; }
        public IBrush BandLine { get; }
        public IBrush Warn { get; }
        public IBrush Ok { get; }
        public IBrush Cpu { get; }
        public IBrush Memory { get; }
        public IBrush Disk { get; }
        public IBrush Network { get; }
        public IBrush Gpu { get; }

        public static CellPalette From(StyledElement owner)
        {
            var family = Find<FontFamily>(owner, "Helm.Font.Mono") ?? FontFamily.Default;
            var size = Find<double?>(owner, "Helm.FontSize.Small") ?? 11;
            var primary = Find<IBrush>(owner, "Helm.Brush.Text.Primary");
            if (s_shared is { } shared && ReferenceEquals(shared.Family, family) && shared.FontSize.Equals(size) &&
                primary is not null && ReferenceEquals(shared.Primary, primary))
            {
                return shared;
            }

            return s_shared = new CellPalette(owner, family, size);
        }

        /// <summary>
        /// A glyph run of <paramref name="text"/> with its baseline at the line's ascent, when the font has every
        /// character: mono advances need no shaping. Text wider than <paramref name="available"/> is trimmed with an
        /// ellipsis at the end, or at the start when <paramref name="keepEnd"/> (paths: the file name matters).
        /// </summary>
        public bool TryCreateRun(string text, double available, bool keepEnd,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out GlyphRun? run, out double width)
        {
            run = null;
            width = 0;
            if (_glyphTypeface is not { } typeface || text.Length == 0 || !TryGlyph(Ellipsis, out var ellipsis))
            {
                return false;
            }

            foreach (var c in text)
            {
                if (!TryGlyph(c, out var glyph))
                {
                    // Another script or a symbol the font lacks: shaping finds a fallback font.
                    return false;
                }

                width += glyph.Advance;
            }

            if (width > available)
            {
                text = Trim(text, available - ellipsis.Advance, keepEnd, out width);
                width += ellipsis.Advance;
            }

            var indices = new ushort[text.Length];
            for (var i = 0; i < text.Length; i++)
            {
                indices[i] = _glyphs[text[i]].Glyph;
            }

            run = new GlyphRun(typeface, FontSize, text.AsMemory(), indices, new Point(0, _ascent));
            return true;
        }

        private const char Ellipsis = '…';
        private const string EllipsisText = "…";

        /// <summary>The longest start (or end) of <paramref name="text"/> that fits, with the ellipsis added.</summary>
        private string Trim(string text, double room, bool keepEnd, out double width)
        {
            width = 0;
            var count = 0;
            for (; count < text.Length; count++)
            {
                var advance = _glyphs[text[keepEnd ? text.Length - 1 - count : count]].Advance;
                if (width + advance > room)
                {
                    break;
                }

                width += advance;
            }

            return keepEnd
                ? string.Concat(EllipsisText, text.AsSpan(text.Length - count))
                : string.Concat(text.AsSpan(0, count), EllipsisText);
        }

        private bool TryGlyph(char c, out (ushort Glyph, double Advance) glyph)
        {
            if (_glyphs.TryGetValue(c, out glyph))
            {
                return true;
            }

            if (_glyphTypeface is not { } typeface || !typeface.CharacterToGlyphMap.TryGetGlyph(c, out var index) ||
                index == 0 || !typeface.TryGetHorizontalGlyphAdvance(index, out var advance))
            {
                return false;
            }

            _glyphs[c] = glyph = (index, advance * _scale);
            return true;
        }

        public IBrush Foreground(ProcessCellTone tone, ProcessCellEmphasis emphasis) => emphasis switch
        {
            ProcessCellEmphasis.Warn or ProcessCellEmphasis.Up => Warn,
            ProcessCellEmphasis.Down => Ok,
            ProcessCellEmphasis.Flat => Muted,
            _ => tone switch
            {
                ProcessCellTone.Secondary => Secondary,
                ProcessCellTone.Muted => Muted,
                _ => Primary,
            },
        };

        public IBrush BarBrush(ProcessCellBar bar) => bar switch
        {
            ProcessCellBar.Memory => Memory,
            ProcessCellBar.Disk => Disk,
            ProcessCellBar.Network => Network,
            ProcessCellBar.Gpu => Gpu,
            _ => Cpu,
        };

        private static T? Find<T>(StyledElement owner, string key) =>
            owner.TryFindResource(key, out var value) && value is T typed ? typed : default;

        private static IBrush Brush(StyledElement owner, string key, uint fallback) =>
            Find<IBrush>(owner, key) ?? new ImmutableSolidColorBrush(fallback);
    }

    /// <summary>Reads the row to assistive technology: the name and every visible column with its value.</summary>
    private sealed class RowPeer(ProcessRowPanel owner) : ControlAutomationPeer(owner)
    {
        protected override string? GetNameCore()
        {
            if (owner._row is not { } row)
            {
                return base.GetNameCore();
            }

            var text = new StringBuilder(row.Name);
            if (row.Count > 1)
            {
                text.Append(' ').Append(row.CountText);
            }

            foreach (var column in owner.CurrentLayout.Columns)
            {
                if (column != ProcessColumn.Name)
                {
                    text.Append(", ").Append(ProcessColumns.DisplayName(column)).Append(' ')
                        .Append(row.CellText(column));
                }
            }

            return text.ToString();
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
    }
}
