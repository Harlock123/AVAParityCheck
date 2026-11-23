using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AVAParityCheck.Engine;

namespace AVAParityCheck.Views;

/// <summary>
/// A check's results at a glance: its sides, the verdict, the counts, differences per column, the difference classes
/// and (optionally) the first differing rows. The window's Summary tab shows it, and agents' render_view draws it, so
/// what an agent describes is what the person sees. Values are masked when they may not be shown.
/// </summary>
public sealed class ResultsView : StackPanel
{
    private static readonly IBrush PassBrush = new SolidColorBrush(Color.Parse("#1A7F37"));
    private static readonly IBrush FailBrush = new SolidColorBrush(Color.Parse("#C62828"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#8A4B00"));
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#5B6470"));
    private static readonly IBrush Tile = new SolidColorBrush(Color.Parse("#F3F5F7"));
    private static readonly IBrush Bar = new SolidColorBrush(Color.Parse("#E57373"));
    private static readonly IBrush AcceptedBar = new SolidColorBrush(Color.Parse("#E0B84C"));

    public ResultsView()
    {
        Spacing = 10;
        Margin = new Thickness(14);
    }

    /// <summary>Fills the view for <paramref name="check"/> (null: the suite has none) and its <paramref name="result"/>.</summary>
    public void Present(CheckSpec? check, CheckResult? result, bool showValues, int diffRows, string? root = null)
    {
        Children.Clear();
        if (check is null)
        {
            Children.Add(Words("No checks yet. Add a check (Old and New sides), or ask the AI Chat (F12) to set one up.", 14, Muted));
            return;
        }
        Children.Add(Words(check.Name, 20, Brushes.Black, FontWeight.SemiBold));
        Children.Add(Words($"Old: {check.Old.Describe(root)}    New: {check.New.Describe(root)}", 12, Muted));
        var how = check.Old.ResolvedKind switch { "folder" => "file by file", "text" => "line by line", _ => check.Matching switch { "key" => $"by key ({string.Join(", ", check.Keys)})", "fuzzy" => $"fuzzily (threshold {check.Fuzzy?.Threshold:0.##})", _ => "by position" } };
        var setup = new List<string> { $"Rows matched {how}" };
        if (check.Mapping.Count > 0) setup.Add($"renamed: {string.Join(", ", check.Mapping.Select(m => $"{m.Key} → {m.Value}"))}");
        if (check.Ignored.Count > 0) setup.Add($"ignored: {string.Join(", ", check.Ignored)}");
        if (check.Rules.Count > 0) setup.Add($"rules: {string.Join("; ", check.Rules.Select(r => $"{r.Column} {r.Describe()}"))}");
        if (check.Accept.Count > 0) setup.Add($"accepted: {string.Join(", ", check.Accept)}");
        Children.Add(Words(string.Join(" · ", setup), 12, Muted));
        if (result is null)
        {
            Children.Add(Words("Not run yet: Run Check (F5) compares the two sides.", 14, Muted));
            return;
        }
        var stale = result.Fingerprint.Length > 0 && result.Fingerprint != SuiteFile.Fingerprint(check);
        var colour = result.Error != null ? ErrorBrush : result.Pass ? PassBrush : FailBrush;
        Children.Add(new Border
        {
            Background = colour, CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 14,
                Children =
                {
                    Words(result.Verdict, 22, Brushes.White, FontWeight.Bold),
                    Words(result.Line()[(result.Verdict.Length + 2)..] + (stale ? "   (the setup has changed since: run it again)" : ""), 13, Brushes.White),
                },
            },
        });
        if (result.Error != null) return;
        var tiles = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddTile(string label, int n, IBrush? ink = null) => tiles.Children.Add(new Border
        {
            Background = Tile, CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 6), Margin = new Thickness(0, 0, 8, 8), MinWidth = 104,
            Child = new StackPanel { Children = { Words(n.ToString("N0"), 20, ink ?? Brushes.Black, FontWeight.SemiBold), Words(label, 11, Muted) } },
        });
        AddTile("Old rows", result.OldRows);
        AddTile("New rows", result.NewRows);
        AddTile("Equal", result.Equal, PassBrush);
        AddTile("Differing", result.Differing, result.Differing > 0 ? FailBrush : null);
        AddTile("Only in Old", result.OnlyOld, result.OnlyOld > 0 ? FailBrush : null);
        AddTile("Only in New", result.OnlyNew, result.OnlyNew > 0 ? FailBrush : null);
        if (result.AcceptedRows > 0) AddTile("Accepted", result.AcceptedRows);
        if (result.Files.Count > 0) AddTile("Files", result.Files.Count);
        Children.Add(tiles);
        Children.Add(Words($"Matched by {result.Matching} · {result.Seconds:0.##} s · {result.RanAt:HH:mm:ss}", 11, Muted));

        var columns = result.ColumnCounts.Where(c => c.Value > 0).OrderByDescending(c => c.Value).Take(12).ToList();
        if (columns.Count > 0)
        {
            Children.Add(Heading("Differences per column"));
            var max = columns.Max(c => c.Value);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), ColumnSpacing = 10, RowSpacing = 3 };
            for (var i = 0; i < columns.Count; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Place(grid, Words(columns[i].Key, 12, Brushes.Black), i, 0);
                Place(grid, Words(columns[i].Value.ToString("N0"), 12, Brushes.Black), i, 1);
                Place(grid, new Border { Background = Bar, Height = 10, Width = Math.Max(3, 260.0 * columns[i].Value / max), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center }, i, 2);
            }
            Children.Add(grid);
        }
        if (result.ColumnsOnlyOld.Count > 0) Children.Add(Words($"Columns missing in New: {string.Join(", ", result.ColumnsOnlyOld)}", 12, FailBrush));
        if (result.ColumnsOnlyNew.Count > 0) Children.Add(Words($"Columns only in New: {string.Join(", ", result.ColumnsOnlyNew)}", 12, FailBrush));

        if (result.Classes.Count > 0)
        {
            Children.Add(Heading($"Difference classes ({result.Classes.Count})"));
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*"), ColumnSpacing = 12, RowSpacing = 3 };
            var shown = result.Classes.Take(12).ToList();
            for (var i = 0; i < shown.Count; i++)
            {
                var c = shown[i];
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Place(grid, Words(c.Id, 12, Muted), i, 0);
                Place(grid, new Border { Background = c.Accepted ? AcceptedBar : Bar, CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 1), Child = Words(c.Count.ToString("N0"), 12, Brushes.White, FontWeight.SemiBold), HorizontalAlignment = HorizontalAlignment.Right }, i, 1);
                Place(grid, Words(c.Label + (c.Accepted ? "  (accepted)" : ""), 12, Brushes.Black), i, 2);
                if (c.Examples.FirstOrDefault() is { } x)
                    Place(grid, Words($"{Mask.Show(x.Key, showValues)}:  “{Mask.Show(x.Old, showValues)}” → “{Mask.Show(x.New, showValues)}”", 12, Muted), i, 3);
            }
            Children.Add(grid);
            if (result.Classes.Count > shown.Count) Children.Add(Words($"… and {result.Classes.Count - shown.Count} more (Difference Classes tab).", 11, Muted));
        }
        if (diffRows > 0 && result.Rows.Count > 0)
        {
            Children.Add(Heading($"Differing rows (first {Math.Min(diffRows, result.Rows.Count)} of {result.Differing:N0})"));
            var grid = new DiffGrid { MaxRows = diffRows, HorizontalAlignment = HorizontalAlignment.Left };
            grid.Present(result, showValues);
            Children.Add(grid);
        }
        foreach (var w in result.Warnings.Take(6)) Children.Add(Words("Note: " + w, 12, Muted));
        if (!showValues) Children.Add(Words("Values are masked: AI › Let AI Agents See Values shows them to agents.", 11, Muted));
    }

    private static TextBlock Heading(string text) => Words(text, 14, Brushes.Black, FontWeight.SemiBold);

    private static TextBlock Words(string text, double size, IBrush brush, FontWeight weight = FontWeight.Normal) =>
        new() { Text = text, FontSize = size, Foreground = brush, FontWeight = weight, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    private static void Place(Grid grid, Control c, int row, int column)
    {
        Grid.SetRow(c, row);
        Grid.SetColumn(c, column);
        grid.Children.Add(c);
    }
}
