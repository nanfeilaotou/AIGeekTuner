using System.Windows;
using System.Windows.Media;
using AIGeekTuner.ViewModels;

namespace AIGeekTuner.Controls;

/// <summary>仪表盘只读近一分钟实际显示过的值，独立量程，在断点两侧不连线。</summary>
public sealed class OverviewTrace : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(nameof(Series),
        typeof(OverviewMetric), typeof(OverviewTrace),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty StrokeProperty = DependencyProperty.Register("Stroke",
        typeof(Brush), typeof(OverviewTrace), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public OverviewMetric? Series { get => (OverviewMetric?)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    public OverviewTrace() => SetResourceReference(StrokeProperty, "ChartBrush");

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualHeight < 8 || ActualWidth < 12 || Series == null) return;
        var width = ActualWidth - 6;
        var bottom = ActualHeight - 4;
        dc.DrawLine(new Pen((Brush)FindResource("GridLineBrush"), 1), new(0, bottom), new(ActualWidth, bottom));
        var history = Series.History;
        if (history.Count == 0) return;
        var color = (Brush)GetValue(StrokeProperty);
        var pen = new Pen(color, 1.65) { LineJoin = PenLineJoin.Round };
        var limit = Math.Max(Series.Scale, history.Max(p => p.Value));
        var low = Math.Min(0, history.Min(p => p.Value));
        Point? previous = null;
        foreach (var point in history)
        {
            var x = 3 + width * (1 - (Series.At - point.At).TotalSeconds / 60d);
            var y = bottom - (bottom - 3) * (point.Value - low) / (limit - low);
            Point here = new(x, y);
            if (!point.Break && previous.HasValue) dc.DrawLine(pen, previous.Value, here);
            else dc.DrawEllipse(color, null, here, 1.7, 1.7);
            previous = here;
        }
        if (previous.HasValue && double.IsFinite(Series.Level)) dc.DrawEllipse(color, null, previous.Value, 2.8, 2.8);
    }
}
