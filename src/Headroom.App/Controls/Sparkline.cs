using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Headroom.App.Controls;

/// <summary>Lightweight line chart drawn directly in OnRender — no charting dependency.</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(Sparkline),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(Sparkline),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Series to plot, oldest first. NaN values break the line.</summary>
    public IReadOnlyList<double>? Values { get => (IReadOnlyList<double>?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

    /// <summary>Fixed y-axis maximum; NaN = auto-scale to 110% of the visible peak.</summary>
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(bool), typeof(Sparkline),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Shade the area under the line (gradient of the stroke colour).</summary>
    public bool Fill { get => (bool)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)), 1));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x5D, 0x66, 0x7C)));
    private static readonly Typeface LabelFace = new("Segoe UI");

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 4 || h < 4) return;

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        for (int i = 1; i < 4; i++)
        {
            var y = Math.Round(h * i / 4) + 0.5;
            dc.DrawLine(GridPen, new Point(0, y), new Point(w, y));
        }

        var v = Values;
        if (v == null || v.Count < 2) return;

        var max = Maximum;
        if (double.IsNaN(max))
        {
            var peak = v.Where(x => !double.IsNaN(x)).DefaultIfEmpty(1).Max();
            max = Math.Max(peak * 1.1, 1e-6);
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var label = new FormattedText($"{max:0.#}{Unit}", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelFace, 10, LabelBrush, dpi);
        dc.DrawText(label, new Point(2, 0));

        var step = w / (v.Count - 1);
        Point P(int i) => new(i * step, h - Math.Clamp(v[i] / max, 0, 1) * (h - 2) - 1);

        // Area under each continuous run, fading out toward the bottom.
        if (Fill)
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                var i = 0;
                while (i < v.Count)
                {
                    while (i < v.Count && double.IsNaN(v[i])) i++;
                    if (i >= v.Count) break;
                    var start = i;
                    ctx.BeginFigure(new Point(start * step, h), true, true);
                    while (i < v.Count && !double.IsNaN(v[i])) { ctx.LineTo(P(i), false, false); i++; }
                    ctx.LineTo(new Point((i - 1) * step, h), false, false);
                }
            }
            area.Freeze();
            var c = (Stroke as SolidColorBrush)?.Color ?? Colors.Teal;
            var grad = new LinearGradientBrush(Color.FromArgb(70, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B), 90);
            grad.Freeze();
            dc.DrawGeometry(grad, null, area);
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            var started = false;
            for (int i = 0; i < v.Count; i++)
            {
                if (double.IsNaN(v[i])) { started = false; continue; }
                if (!started) { ctx.BeginFigure(P(i), false, false); started = true; }
                else ctx.LineTo(P(i), true, false);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, new Pen(Stroke, 1.8) { LineJoin = PenLineJoin.Round }, geo);
    }
}
