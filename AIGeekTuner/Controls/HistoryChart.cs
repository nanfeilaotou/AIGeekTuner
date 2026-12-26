using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.ViewModels;

namespace AIGeekTuner.Controls;

/// <summary>单一绘图元素。使用真实 UTC 时间定位，缺测处断线，键盘和鼠标共享同一游标。</summary>
public sealed class HistoryChart : FrameworkElement
{
    private const double Left = 60, Right = 13, Top = 19, Bottom = 26;
    public static readonly DependencyProperty PlotProperty = DependencyProperty.Register(
        nameof(Plot), typeof(object), typeof(HistoryChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IndexProperty = DependencyProperty.Register(
        nameof(Index), typeof(int), typeof(HistoryChart),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        "Ink", typeof(Brush), typeof(HistoryChart),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    public object? Plot { get => GetValue(PlotProperty); set => SetValue(PlotProperty, value); }
    public int Index { get => (int)GetValue(IndexProperty); set => SetValue(IndexProperty, value); }

    private double? _selectionStart;
    private double _selectionEnd;
    internal int CurveBuildCount { get; private set; }

    public HistoryChart()
    {
        Focusable = true;
        Cursor = Cursors.Cross;
        SetResourceReference(InkProperty, "ChartBrush");
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var x = e.GetPosition(this).X;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _selectionEnd = Math.Clamp(x, Left, ActualWidth - Right);
            _selectionStart = _selectionEnd;
        }
        else Select(x);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        var x = e.GetPosition(this).X;
        if (_selectionStart == null) Select(x);
        else
        {
            _selectionEnd = Math.Clamp(x, Left, ActualWidth - Right);
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var start = _selectionStart;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (start is { } x && Math.Abs(x - _selectionEnd) > 3 &&
            DataContext is TimelineViewModel vm && Plot is MetricHistory history)
        {
            _ = vm.SelectSpanAsync(TimeAt(x, history), TimeAt(_selectionEnd, history));
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _selectionStart = null;
        InvalidateVisual();
        base.OnLostMouseCapture(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (DataContext is not TimelineViewModel vm || Plot is not MetricHistory history) return;
        if (e.Key == Key.Escape)
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            else vm.Whole.Execute(null);
            e.Handled = true;
            return;
        }
        var index = e.Key switch
        {
            Key.Left => Index - 1, Key.Right => Index + 1, Key.Home => 0,
            Key.End => history.Frames.Count - 1, _ => (int?)null
        };
        if (index == null) { base.OnKeyDown(e); return; }
        vm.FocusPoint(index.Value);
        e.Handled = true;
    }

    private void Select(double x)
    {
        if (DataContext is not TimelineViewModel vm || Plot is not MetricHistory history) return;
        vm.FocusAt(TimeAt(x, history));
    }

    private DateTimeOffset TimeAt(double x, MetricHistory history)
    {
        var ratio = Math.Clamp((x - Left) / Math.Max(1, ActualWidth - Left - Right), 0, 1);
        return history.From.AddTicks((long)(((history.Until - history.From).Ticks - 1) * ratio));
    }

    private Brush ColorOf(string key) => (Brush)FindResource(key + "Brush");

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth - Left - Right;
        var height = ActualHeight - Top - Bottom;
        if (width < 50 || height < 32) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var text = ColorOf("MutedText");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string value, double x, double y, double align = 0)
        {
            var label = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI, Microsoft YaHei UI"), 11, text, dpi);
            dc.DrawText(label, new Point(x - label.Width * align, y));
        }
        if (Plot is not MetricHistory h || h.Peak?.Value is not { } peak)
        {
            Label("所选时段没有有效读数", ActualWidth / 2, ActualHeight / 2 - 7, 0.5);
            return;
        }

        CurveBuildCount++;
        var ink = (Brush)GetValue(InkProperty);
        var grid = new Pen(ColorOf("GridLine"), 1);
        var line = new Pen(ink, 1.75) { LineJoin = PenLineJoin.Round };
        var axisUnit = h.Series.Unit;
        var scale = axisUnit == TelemetryUnit.Byte ? 1073741824d : 1d;
        var observed = peak / scale;
        var top = axisUnit == TelemetryUnit.Percent && observed <= 100 ? 100 :
            Math.Max(1, Math.Ceiling(observed * 1.08));
        var low = Math.Min(0, Math.Floor(h.Minimum!.Value / scale));
        var span = Math.Max(1, (h.Until - h.From).Ticks - 1);
        double X(DateTimeOffset at) => Left + (at - h.From).Ticks * width / span;
        double Y(double n) => Top + (top - n / scale) * height / (top - low);
        var suffix = axisUnit switch
        {
            TelemetryUnit.Percent => "%", TelemetryUnit.Celsius => "°C", TelemetryUnit.Megahertz => "MHz",
            TelemetryUnit.Byte => "GiB", TelemetryUnit.Watt => "W", TelemetryUnit.Volt => "V", _ => ""
        };
        for (var i = 0; i <= 4; i++)
        {
            var y = Top + i * height / 4;
            dc.DrawLine(grid, new Point(Left, y), new Point(Left + width, y));
            Label($"{top - i * (top - low) / 4:0.#}" + (i == 0 ? suffix : ""), Left - 8, y - 8, 1);
        }
        var ticks = width > 490 ? 6 : 4;
        for (var i = 0; i <= ticks; i++)
        {
            var at = h.From.AddTicks(span * i / ticks).ToLocalTime();
            Label(at.ToString("HH:mm:ss"), Left + width * i / ticks, Top + height + 6,
                i == 0 ? 0 : i == ticks ? 1 : 0.5);
        }

        var fill = ColorOf("ChartFill");
        var points = h.Points;
        for (var i = 0; i < points.Count;)
        {
            if (points[i].Value == null)
            {
                var start = i++;
                while (i < points.Count && points[i].Value == null) i++;
                var x1 = X(points[start].At);
                // 抽稀后的下一个点可能很远，缺口宽度按实际有效帧恢复。
                var next = h.NearestFrame(points[start].At);
                while (next < h.Frames.Count && h.Frames[next].Value == null) next++;
                var x2 = next == h.Frames.Count ? Left + width : X(h.Frames[next].At);
                dc.DrawRectangle(ColorOf("WarningSurface"), null, new Rect(x1, Top, Math.Max(1, x2 - x1), height));
                continue;
            }

            var first = i++;
            while (i < points.Count && points[i].Value != null && !points[i].BreakBefore) i++;
            Point P(int j) => new(X(points[j].At), Y(points[j].Value!.Value));
            if (i == first + 1) { dc.DrawEllipse(ink, null, P(first), 2.5, 2.5); continue; }
            var shape = new StreamGeometry();
            using (var path = shape.Open())
            {
                path.BeginFigure(new Point(P(first).X, Top + height), true, false);
                path.LineTo(P(first), false, false);
                for (var j = first + 1; j < i; j++) path.LineTo(P(j), true, true);
                path.LineTo(new Point(P(i - 1).X, Top + height), false, false);
            }
            shape.Freeze();
            dc.DrawGeometry(fill, line, shape);
        }

        if (DataContext is TimelineViewModel vm)
        {
            var marker = new Pen(ColorOf("Warning"), 1.3) { DashStyle = DashStyles.Dash };
            foreach (var entry in vm.Events)
            {
                var at = entry.Incident.OccurredAtUtc;
                if (at < h.From || at >= h.Until) continue;
                var x = X(at);
                dc.DrawLine(marker, new Point(x, Top), new Point(x, Top + height));
                dc.DrawEllipse(marker.Brush, null, new Point(x, Top - 5), 3.5, 3.5);
            }
        }
        if (_selectionStart is { } origin)
            dc.DrawRectangle(fill, new Pen(ink, 1), new Rect(Math.Min(origin, _selectionEnd),
                Top, Math.Abs(origin - _selectionEnd), height));
        if (Index < 0 || Index >= h.Frames.Count) return;
        var current = h.Frames[Index];
        var cursor = X(current.At);
        dc.DrawLine(new Pen(ColorOf("PrimaryText"), 1), new Point(cursor, Top), new Point(cursor, Top + height));
        if (current.Value is { } value)
            dc.DrawEllipse(ink, new Pen(ColorOf("CardBackground"), 2), new Point(cursor, Y(value)), 4.5, 4.5);
    }
}
