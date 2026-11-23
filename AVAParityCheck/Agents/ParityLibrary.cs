using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AVAParityCheck.Agents.Mcp;
using AVAParityCheck.Engine;
using AVAParityCheck.Views;

namespace AVAParityCheck.Agents;

/// <summary>
/// Draws a check's results view as a picture (render_view, render_checkpoint, the chat's timeline): a
/// <see cref="ResultsView"/> of its own, filled as the window's is, inside <paramref name="host"/>, a panel in a window
/// that has no size and clips, so controls take their look but nothing shows on screen.
/// </summary>
public sealed class ParityLibrary(Panel host) : IParityLibrary
{
    /// <summary>How wide the view is drawn before scaling.</summary>
    public const double ViewWidth = 1100;

    public byte[] Picture(Suite suite, string? check, CheckResult? result, bool showValues, double scale, string? root = null)
    {
        var view = new ResultsView { Width = ViewWidth };
        view.Present(suite.Find(check) ?? suite.Current, result, showValues, diffRows: 12, root);
        var frame = new Border { Background = Brushes.White, Child = view };
        // Scaled by a layout transform and drawn at 96 DPI (a bitmap's own DPI would scale it a second time).
        var scaled = new LayoutTransformControl { Child = frame, LayoutTransform = new ScaleTransform(scale, scale) };
        var stage = new Canvas();
        stage.Children.Add(scaled);
        host.Children.Add(stage);
        try
        {
            scaled.Measure(Size.Infinity);
            var want = scaled.DesiredSize;
            scaled.Arrange(new Rect(want));
            scaled.UpdateLayout();
            var pixels = new PixelSize(Math.Max(1, (int)Math.Ceiling(want.Width)), Math.Max(1, (int)Math.Ceiling(want.Height)));
            using var bitmap = new RenderTargetBitmap(pixels, new Vector(96, 96));
            bitmap.Render(scaled);
            using var png = new MemoryStream();
            bitmap.Save(png);
            return png.ToArray();
        }
        finally
        {
            stage.Children.Clear();
            host.Children.Remove(stage);
        }
    }
}
