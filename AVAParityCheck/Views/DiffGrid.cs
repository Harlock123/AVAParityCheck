using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AVAParityCheck.Engine;

namespace AVAParityCheck.Views;

/// <summary>
/// The differing rows side by side: each pair as two lines, Old above New, with the cells that differ shaded (red, or
/// amber when the difference's kind is accepted). Drawn directly (LAWgrid has no per-cell colours), so thousands of
/// rows stay quick; put it in a ScrollViewer. Values are masked when <see cref="ShowValues"/> is off.
/// </summary>
public sealed class DiffGrid : Control
{
    private static readonly IBrush Header = new SolidColorBrush(Color.Parse("#E8ECF0"));
    private static readonly IBrush Changed = new SolidColorBrush(Color.Parse("#FFD7D5"));
    private static readonly IBrush Accepted = new SolidColorBrush(Color.Parse("#FFF2CC"));
    private static readonly IBrush Stripe = new SolidColorBrush(Color.Parse("#F7F9FB"));
    private static readonly IBrush Ink = new SolidColorBrush(Color.Parse("#1B1F24"));
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#6A737D"));
    private static readonly IPen Line = new Pen(new SolidColorBrush(Color.Parse("#D6DBE1")), 1);
    private static readonly Typeface Face = new(FontFamily.Default);
    private static readonly Typeface Bold = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private const double RowHeight = 22;
    private const double FontSize = 12;
    private const double Pad = 6;

    private CheckResult? _result;
    private List<double> _widths = [];
    private int _rows;

    public bool ShowValues { get; private set; } = true;

    /// <summary>The most row pairs drawn.</summary>
    public int MaxRows { get; set; } = 2000;

    public int RowsShown => _rows;

    /// <summary>Shows <paramref name="result"/>'s differing rows (none: an empty grid).</summary>
    public void Present(CheckResult? result, bool showValues)
    {
        _result = result is { Columns.Count: > 0, Rows.Count: > 0 } ? result : null;
        ShowValues = showValues;
        _rows = _result is null ? 0 : Math.Min(MaxRows, _result.Rows.Count);
        _widths = [];
        if (_result != null)
        {
            _widths.Add(Math.Max(ColumnWidth(Enumerable.Range(0, _rows).Select(i => Text(_result.Rows[i].Key)), 220), ColumnWidth(["Key"], 220, Bold)));
            _widths.Add(ColumnWidth(["Old", "New"], 60));
            for (var c = 0; c < _result.Columns.Count; c++)
            {
                var col = c;
                _widths.Add(Math.Max(ColumnWidth(Enumerable.Range(0, _rows).SelectMany(i => new[] { Text(_result.Rows[i].Old[col]), Text(_result.Rows[i].New[col]) }), 260, Bold), ColumnWidth([_result.Columns[c]], 200, Bold)));
            }
        }
        InvalidateMeasure();
        InvalidateVisual();
    }

    private string Text(string v) => Mask.Show(v, ShowValues);

    private static double ColumnWidth(IEnumerable<string> texts, double max, Typeface? face = null)
    {
        var widest = 0.0;
        foreach (var t in texts.Take(4000))
            widest = Math.Max(widest, Measure(t, face ?? Face).Width);
        return Math.Min(max, Math.Ceiling(widest) + 2 * Pad + 2);
    }

    private static FormattedText Measure(string text, Typeface face) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, FontSize, Ink);

    protected override Size MeasureOverride(Size availableSize) =>
        _result is null ? new Size(0, RowHeight) : new Size(_widths.Sum(), RowHeight * (1 + 2 * _rows));

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.White, new Rect(Bounds.Size));
        if (_result is null)
        {
            context.DrawText(Measure("No differing rows.", Face), new Point(Pad, 3));
            return;
        }
        var r = _result;
        var headers = new List<string> { "Key", "" };
        headers.AddRange(r.Columns);
        var x = 0.0;
        for (var c = 0; c < headers.Count; c++)
        {
            var cell = new Rect(x, 0, _widths[c], RowHeight);
            context.FillRectangle(Header, cell);
            context.DrawRectangle(null, Line, cell);
            Cell(context, headers[c], cell, Bold, Ink);
            x += _widths[c];
        }
        for (var i = 0; i < _rows; i++)
        {
            var d = r.Rows[i];
            var top = RowHeight * (1 + 2 * i);
            if (i % 2 == 1) context.FillRectangle(Stripe, new Rect(0, top, _widths.Sum(), 2 * RowHeight));
            var key = new Rect(0, top, _widths[0], 2 * RowHeight);
            context.DrawRectangle(null, Line, key);
            Cell(context, Text(d.Key), new Rect(0, top, _widths[0], RowHeight), Face, Ink);
            if (d.Score is { } score) Cell(context, $"match {score:0.00}", new Rect(0, top + RowHeight, _widths[0], RowHeight), Face, Muted);
            for (var side = 0; side < 2; side++)
            {
                var y = top + side * RowHeight;
                var values = side == 0 ? d.Old : d.New;
                var at = _widths[0];
                var label = new Rect(at, y, _widths[1], RowHeight);
                context.DrawRectangle(null, Line, label);
                Cell(context, side == 0 ? "Old" : "New", label, Face, Muted);
                at += _widths[1];
                for (var c = 0; c < values.Length; c++)
                {
                    var cell = new Rect(at, y, _widths[c + 2], RowHeight);
                    if (d.Changed.Contains(c)) context.FillRectangle(d.Accepted.Contains(c) ? Accepted : Changed, cell);
                    context.DrawRectangle(null, Line, cell);
                    Cell(context, Text(values[c]), cell, d.Changed.Contains(c) && side == 1 ? Bold : Face, Ink);
                    at += _widths[c + 2];
                }
            }
        }
    }

    private static void Cell(DrawingContext context, string text, Rect cell, Typeface face, IBrush brush)
    {
        // Spaces that matter (a padded value) show as middle dots.
        var shown = text.Length > 0 && (text[0] == ' ' || text[^1] == ' ') ? text.Replace(' ', '·') : text;
        var ft = new FormattedText(shown, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, FontSize, brush)
        {
            MaxTextWidth = Math.Max(1, cell.Width - 2 * Pad),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        context.DrawText(ft, new Point(cell.X + Pad, cell.Y + (cell.Height - ft.Height) / 2));
    }
}
