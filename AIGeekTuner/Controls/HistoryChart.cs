using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views.Behaviors;

namespace AIGeekTuner.Controls;

/// <summary>只在时间窗、尺寸或主题变化时画曲线。游标和拖选共用独立视觉层。</summary>
public sealed class HistoryChart : FrameworkElement
{
    private const double Left = 62, Right = 14, Top = 28, Bottom = 27;
    public static readonly DependencyProperty PlotProperty = DependencyProperty.Register(
        nameof(Plot), typeof(object), typeof(HistoryChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            (d, _) => ((HistoryChart)d).ResetPointer()));
    public static readonly DependencyProperty IndexProperty = DependencyProperty.Register(
        nameof(Index), typeof(int), typeof(HistoryChart),
        new FrameworkPropertyMetadata(-1, (d, _) => ((HistoryChart)d).DrawCursor()));
    public static readonly DependencyProperty ComparisonProperty = DependencyProperty.Register(
        nameof(Comparison), typeof(object), typeof(HistoryChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            (d, _) =>
            {
                var chart = (HistoryChart)d;
                chart.ResetPointer();
                chart.SetCurrentValue(IndexProperty, -1);
            }));
    private static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        "Ink", typeof(Brush), typeof(HistoryChart),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly DrawingVisual _cursor = new();
    private readonly DrawingVisual _pulse = new();
    private static readonly Typeface Face = new("Segoe UI, Microsoft YaHei UI");
    private readonly List<(double X, TimelineEvent Item)> _markers = [];
    private double? _dragFrom;
    private int? _keyboardAnchor;
    private double _dragTo;
    private int _hover = -1;
    private TimelineEvent? _event;
    private double _low, _high, _scale = 1;

    public object? Plot { get => GetValue(PlotProperty); set => SetValue(PlotProperty, value); }
    public object? Comparison { get => GetValue(ComparisonProperty); set => SetValue(ComparisonProperty, value); }
    private RecordingComparison? Pair => Comparison as RecordingComparison;
    public int Index { get => (int)GetValue(IndexProperty); set => SetValue(IndexProperty, value); }
    internal int CurveBuildCount { get; private set; }
    internal int HoverIndex => _hover;
    private double WidthOfPlot => ActualWidth - Left - Right;
    private double HeightOfPlot => ActualHeight - Top - Bottom;
    private bool Dragging => _dragFrom is { } first && Math.Abs(first - _dragTo) >= 4;
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _cursor, 1 => _pulse, _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public HistoryChart()
    {
        Focusable = true;
        Cursor = Cursors.Cross;
        ClipToBounds = true;
        AddVisualChild(_cursor);
        AddVisualChild(_pulse);
        SetResourceReference(InkProperty, "ChartBrush");
        Unloaded += (_, _) => ResetPointer();
    }

    private void ResetPointer()
    {
        _keyboardAnchor = null;
        _dragFrom = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        _hover = -1;
        _event = null;
        _markers.Clear();
        _pulse.Opacity = 0;
        using var cursor = _cursor.RenderOpen();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Plot is not MetricHistory || WidthOfPlot <= 0) return;
        Focus();
        if (Pair != null)
        {
            Preview(e.GetPosition(this));
            SetCurrentValue(IndexProperty, _hover);
            e.Handled = true;
            return;
        }
        if (!CaptureMouse()) return;
        BeginGesture(e.GetPosition(this));
        e.Handled = true;
    }

    internal void BeginGesture(Point position)
    {
        if (Plot is not MetricHistory || WidthOfPlot <= 0 || Pair != null) return;
        _keyboardAnchor = null;
        _dragFrom = _dragTo = Math.Clamp(position.X, Left, ActualWidth - Right);
        Preview(position);
    }

    protected override void OnMouseMove(MouseEventArgs e) => Preview(e.GetPosition(this));

    internal void Preview(Point position)
    {
        if (Plot is not MetricHistory h || WidthOfPlot <= 0 || _keyboardAnchor != null) return;
        var x = Math.Clamp(position.X, Left, ActualWidth - Right);
        var marker = position.Y <= Top + 6
            ? _markers.MinBy(m => Math.Abs(m.X - x)) : default;
        var nextEvent = Math.Abs(marker.X - x) <= 9 ? marker.Item : null;
        var target = TimeAt(x, h);
        var index = Pair?.NearestCursor(target - h.From) ?? h.NearestFrame(target);
        if (_dragFrom == null && _hover == index && nextEvent == _event) return;
        _dragTo = x;
        _event = nextEvent;
        _hover = index;
        Cursor = nextEvent != null && !Dragging ? Cursors.Hand : Cursors.Cross;
        DrawCursor();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (!IsMouseCaptured) ClearHover();
    }

    private void ClearHover()
    {
        _hover = -1;
        _event = null;
        Cursor = Cursors.Cross;
        DrawCursor();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        try { FinishGesture(e.GetPosition(this)); }
        finally { ReleaseMouseCapture(); }
        e.Handled = true;
    }

    internal void FinishGesture(Point position)
    {
        if (_dragFrom is not { } start) return;
        Preview(position);
        var end = _dragTo;
        var select = Dragging;
        var incident = _event;
        _dragFrom = null;
        ClearHover();
        if (DataContext is not TimelineViewModel vm || Plot is not MetricHistory history) return;
        if (select)
        {
            var first = history.NearestFrame(TimeAt(start, history));
            var last = history.NearestFrame(TimeAt(end, history));
            if (first >= 0 && last >= 0) _ = vm.SelectSpanAsync(history.Frames[first].At, history.Frames[last].At);
        }
        else if (incident != null) vm.Locate.Execute(incident);
        else vm.FocusAt(TimeAt(end, history));
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _dragFrom = null;
        ClearHover();
        base.OnLostMouseCapture(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Plot is not MetricHistory history) return;
        ClearHover();
        if (e.Key == Key.Escape)
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            else if (_keyboardAnchor != null) { _keyboardAnchor = null; DrawCursor(); }
            else if (Pair != null) SetCurrentValue(IndexProperty, -1);
            else if (DataContext is TimelineViewModel viewModel) viewModel.Whole.Execute(null);
            e.Handled = true;
            return;
        }
        if (IsMouseCaptured) return;
        if (Pair == null && e.Key is Key.Space or Key.Enter && DataContext is TimelineViewModel current &&
            Index >= 0 && Index < history.Frames.Count)
        {
            e.Handled = true;
            if (e.IsRepeat) return;
            if (_keyboardAnchor is { } first)
            {
                _keyboardAnchor = null;
                _ = current.SelectSpanAsync(history.Frames[first].At, history.Frames[Index].At);
            }
            else _keyboardAnchor = Index;
            DrawCursor();
            return;
        }
        var index = e.Key switch
        {
            Key.Left => Index - 1, Key.Right => Index + 1, Key.Home => 0,
            Key.End => (Pair?.CursorCount ?? history.Frames.Count) - 1, _ => (int?)null
        };
        if (index == null) { base.OnKeyDown(e); return; }
        if (Pair is { } pair)
        {
            if (pair.CursorCount != 0) SetCurrentValue(IndexProperty, Math.Clamp(index.Value, 0, pair.CursorCount - 1));
        }
        else if (DataContext is TimelineViewModel vm) vm.FocusPoint(index.Value);
        e.Handled = true;
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        if (!IsKeyboardFocused) _keyboardAnchor = null;
        DrawCursor();
    }

    private DateTimeOffset TimeAt(double x, MetricHistory h)
    {
        var ratio = Math.Clamp((x - Left) / Math.Max(1, WidthOfPlot), 0, 1);
        return h.From.AddTicks((long)Math.Round(((h.Until - h.From).Ticks - 1) * ratio));
    }

    private double X(MetricHistory h, DateTimeOffset at) =>
        Left + (at - h.From).Ticks * WidthOfPlot / Math.Max(1, (h.Until - h.From).Ticks - 1);
    private double Y(double n) => Top + (_high - n / _scale) * HeightOfPlot / Math.Max(1, _high - _low);
    private Brush ColorOf(string key) => (Brush)FindResource(key + "Brush");
    private FormattedText Text(string value, Brush ink, double size = 11) =>
        new(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, ink,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        _markers.Clear();
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (WidthOfPlot < 100 || HeightOfPlot < 28 || Plot is not MetricHistory h) return;
        CurveBuildCount++;
        var ink = (Brush)GetValue(InkProperty);
        _scale = h.Series.Unit == TelemetryUnit.Byte ? 1073741824d : 1d;
        var overlay = Pair?.B.History;
        var peak = Math.Max(h.Peak?.Value ?? 0, overlay?.Peak?.Value ?? 0) / _scale;
        _high = h.Series.Unit == TelemetryUnit.Percent && peak <= 100 ? 100 : Math.Max(1, Math.Ceiling(peak * 1.06));
        _low = Math.Min(0, Math.Floor(Math.Min(h.Minimum ?? 0, overlay?.Minimum ?? 0) / _scale));

        DrawAxes(dc, h);
        if (overlay != null)
        {
            DrawGaps(dc, h, ink, Top - 7);
            DrawGaps(dc, overlay, ColorOf("ChartReference"), Top - 13);
            if (Pair is { ByEvent: true } pair)
            {
                var x = X(h, h.From - pair.RelativeStart);
                dc.DrawLine(new Pen(ColorOf("Marker"), 1.5) { DashStyle = DashStyles.Dash },
                    new(x, Top), new(x, Top + HeightOfPlot));
            }
        }
        else DrawGaps(dc, h);
        if (h.Valid > 0 || overlay?.Valid > 0)
        {
            DrawSignal(dc, h, ink, fill: overlay == null);
            if (overlay != null) DrawSignal(dc, overlay, ColorOf("ChartReference"), fill: false);
        }
        else
        {
            var text = Text(h.Total == 0 ? "范围内没有采样时刻" : "全部缺测，读数未知", ColorOf("SecondaryText"), 13);
            dc.DrawText(text, new(Left + (WidthOfPlot - text.Width) / 2, ActualHeight / 2 - 9));
        }
        if (overlay == null && DataContext is TimelineViewModel vm)
        {
            var marker = new Pen(ColorOf("Marker"), 1.4) { DashStyle = DashStyles.Dash };
            foreach (var item in vm.VisibleEvents)
            {
                var at = item.Incident.OccurredAtUtc;
                if (at < h.From || at >= h.Until) continue;
                var x = X(h, at);
                _markers.Add((x, item));
                dc.DrawLine(marker, new(x, Top - 3), new(x, Top + HeightOfPlot));
                dc.DrawEllipse(marker.Brush, new Pen(ColorOf("CardBackground"), 1.5), new(x, Top - 9), 5, 5);
            }
        }
        DrawCursor();
    }

    private void DrawAxes(DrawingContext dc, MetricHistory h)
    {
        var grid = new Pen(ColorOf("GridLine"), 1);
        var muted = ColorOf("MutedText");
        void Label(string value, double x, double y, double align = 0)
        {
            var label = Text(value, muted);
            dc.DrawText(label, new Point(Math.Max(0, x - label.Width * align), y));
        }
        var suffix = h.Series.Unit switch
        {
            TelemetryUnit.Percent => "%", TelemetryUnit.Celsius => "°C", TelemetryUnit.Megahertz => "MHz",
            TelemetryUnit.Byte => "GiB", TelemetryUnit.Watt => "W", TelemetryUnit.Volt => "V", _ => ""
        };
        for (var i = 0; i <= 4; i++)
        {
            var y = Top + i * HeightOfPlot / 4;
            dc.DrawLine(grid, new(Left, y), new(Left + WidthOfPlot, y));
            if (h.Valid != 0 || Pair?.B.History.Valid > 0)
                Label($"{_high - i * (_high - _low) / 4:0.##}" + (i == 0 ? suffix : ""), Left - 9, y - 8, 1);
        }
        var ticks = WidthOfPlot >= 550 ? 6 : 4;
        if (h.Until - h.From <= TimeSpan.FromTicks(1)) ticks = 0;
        for (var i = 0; i <= ticks; i++)
        {
            var x = Left + WidthOfPlot * i / Math.Max(1, ticks);
            var at = h.From.AddTicks(((h.Until - h.From).Ticks - 1) * i / Math.Max(1, ticks)).ToLocalTime();
            var label = Pair is { } pair ? $"{(at - h.From + pair.RelativeStart).TotalSeconds:0.##} s" :
                at.ToString((h.Until - h.From).TotalSeconds < 12 ? "HH:mm:ss.fff" : "HH:mm:ss");
            Label(label, x, Top + HeightOfPlot + 7, i == 0 ? 0 : i == ticks ? 1 : .5);
        }
    }

    private void DrawGaps(DrawingContext dc, MetricHistory h, Brush? lane = null, double y = 0)
    {
        // 原始缺失区间与切源边界独立于折线预算。多个点落在同一像素也不插值。
        var gap = ColorOf("Gap");
        var change = new Pen(ColorOf("ChartReference"), 1.2) { DashStyle = DashStyles.Dot };
        var frames = h.Frames;
        TelemetrySourceKind? source = null;
        for (var i = 0; i < frames.Count;)
        {
            var current = frames[i];
            var x = X(h, current.At);
            if (!current.Value.HasValue)
            {
                do i++; while (i < frames.Count && !frames[i].Value.HasValue);
                var end = i == frames.Count ? Left + WidthOfPlot : X(h, frames[i].At);
                dc.DrawRectangle(lane ?? gap, null,
                    new Rect(x, lane == null ? Top : y, Math.Max(2, end - x), lane == null ? HeightOfPlot : 3));
                continue;
            }
            if (source != null && current.Source != source)
            {
                dc.DrawLine(change, new(x, Top), new(x, Top + HeightOfPlot));
                dc.DrawRectangle(change.Brush, null, new Rect(x - 3, Top - 12, 6, 6));
            }
            source = current.Source;
            i++;
        }
    }

    private void DrawSignal(DrawingContext dc, MetricHistory h, Brush ink, bool fill)
    {
        var line = new Pen(ink, 2) { LineJoin = PenLineJoin.Round };
        if (Pair?.B.History == h) line.DashStyle = new DashStyle([4, 1.5], 0);
        var gradient = new LinearGradientBrush(((SolidColorBrush)ColorOf("PlotTop")).Color,
            Colors.Transparent, new Point(0, 0), new Point(0, 1)) { Opacity = .17 };
        gradient.Freeze();
        var points = h.Points;
        for (var i = 0; i < points.Count;)
        {
            if (!points[i].Value.HasValue) { i++; continue; }
            var first = i++;
            while (i < points.Count && points[i].Value.HasValue && !points[i].BreakBefore) i++;
            Point P(int j) => new(X(h, points[j].At), Y(points[j].Value!.Value));
            if (i == first + 1) { dc.DrawEllipse(ink, null, P(first), 2.5, 2.5); continue; }
            var shape = new StreamGeometry();
            using (var path = shape.Open())
            {
                path.BeginFigure(new(P(first).X, Top + HeightOfPlot), true, false);
                path.LineTo(P(first), false, false);
                for (var j = first + 1; j < i; j++) path.LineTo(P(j), true, true);
                path.LineTo(new(P(i - 1).X, Top + HeightOfPlot), false, false);
            }
            shape.Freeze();
            dc.DrawGeometry(fill ? gradient : null, line, shape);
        }
    }

    private void DrawCursor()
    {
        using var dc = _cursor.RenderOpen();
        if (!IsLoaded || Plot is not MetricHistory h || WidthOfPlot < 100 || HeightOfPlot < 28) return;
        var ink = (Brush)GetValue(InkProperty);
        if (IsKeyboardFocused)
            dc.DrawRoundedRectangle(null, new Pen(ColorOf("Focus"), 1.3), new Rect(1, 1, ActualWidth - 2, ActualHeight - 2), 6, 6);
        if (_keyboardAnchor is { } key && key < h.Frames.Count && Index >= 0 && Index < h.Frames.Count)
        {
            var a = X(h, h.Frames[key].At);
            var b = X(h, h.Frames[Index].At);
            dc.DrawRectangle(ColorOf("ChartFill"), new Pen(ink, 1),
                new Rect(Math.Min(a, b), Top, Math.Max(1, Math.Abs(a - b)), HeightOfPlot));
        }
        else if (Dragging && _dragFrom is { } start)
        {
            dc.DrawRectangle(ColorOf("ChartFill"), new Pen(ink, 1),
                new Rect(Math.Min(start, _dragTo), Top, Math.Abs(start - _dragTo), HeightOfPlot));
        }

        var previewing = _hover >= 0;
        int index = previewing ? _hover : Index;
        if (Pair is { } comparison)
        {
            if (index >= 0 && index < comparison.CursorCount)
                DrawComparisonCursor(dc, comparison, index, ink);
            return;
        }
        if (index < 0 || index >= h.Frames.Count) return;
        if (previewing && Index >= 0 && Index < h.Frames.Count && index != Index)
        {
            var pinned = X(h, h.Frames[Index].At);
            dc.DrawLine(new Pen(ColorOf("ControlBorder"), 1), new(pinned, Top), new(pinned, Top + HeightOfPlot));
        }
        var point = h.Frames[index];
        var x = X(h, point.At);
        var edge = new Pen(ColorOf("SecondaryText"), 1) { DashStyle = DashStyles.Dash };
        dc.DrawLine(edge, new(x, Top), new(x, Top + HeightOfPlot));
        if (point.Value is { } value)
        {
            if (previewing) dc.DrawLine(edge, new(Left, Y(value)), new(Left + WidthOfPlot, Y(value)));
            dc.DrawEllipse(ink, new Pen(ColorOf("CardBackground"), 2), new(x, Y(value)), 5, 5);
        }
        if (!previewing && _keyboardAnchor == null) return;
        var label = point.Value.HasValue
            ? TelemetrySessionAnalyzer.FormatValue(point.Value.Value, h.Series.Unit) + "   " +
              (point.Source.HasValue ? TelemetrySourceStatusViewModel.SourceDisplayName(point.Source.Value) : "来源未知")
            : index < h.BeforeFirstObservation ? "尚无记录   ·   来源未知" : "缺测   ·   来源未知";
        var first = $"{point.At.ToLocalTime():HH:mm:ss.fff}     预览";
        if (_event != null && !Dragging)
        {
            first = $"{_event.Time}     点击定位";
            label = _event.Title;
        }
        if (Dragging || _keyboardAnchor != null)
        {
            first = _keyboardAnchor != null ? "空格确认   ·   Esc 取消" : "松开确认选区";
            var anchor = h.Frames[_keyboardAnchor ?? h.NearestFrame(TimeAt(_dragFrom!.Value, h))].At;
            var (a, b) = anchor < point.At ? (anchor, point.At) : (point.At, anchor);
            label = $"{a.ToLocalTime():HH:mm:ss.fff} – {b.ToLocalTime():HH:mm:ss.fff}";
        }
        DrawCard(dc, first, label, x, point.Value.HasValue && Y(point.Value.Value) < ActualHeight / 2);
    }

    private void DrawComparisonCursor(DrawingContext dc, RecordingComparison pair, int index, Brush ink)
    {
        var (offset, left, right) = pair.CursorAt(index);
        var h = pair.A.History;
        var x = X(h, h.From + offset);
        dc.DrawLine(new Pen(ColorOf("SecondaryText"), 1) { DashStyle = DashStyles.Dash },
            new(x, Top), new(x, Top + HeightOfPlot));
        bool below = false;
        string Line(string name, MetricHistory history, int i, Brush color)
        {
            if (i < 0) return $"{name}   无邻近采样";
            var point = history.Frames[i];
            var time = point.At - history.From;
            var nearest = time == offset ? "" : "   邻帧";
            var value = i < history.BeforeFirstObservation ? "尚无记录" : "缺测";
            if (point.Value is { } number)
            {
                value = TelemetrySessionAnalyzer.FormatValue(number, history.Series.Unit);
                var y = Y(number);
                below |= y < ActualHeight / 2;
                dc.DrawEllipse(color, new Pen(ColorOf("CardBackground"), 2), new(X(history, point.At), y), 5, 5);
            }
            return $"{name}   {(time + pair.RelativeStart).TotalSeconds:0.###} s    {value}{nearest}";
        }
        var a = Line("A", h, left, ink);
        var b = Line("B", pair.B.History, right, ColorOf("ChartReference"));
        DrawCard(dc, a, b, x, below);
    }

    private void DrawCard(DrawingContext dc, string first, string label, double x, bool below)
    {
        var color = ColorOf("OnInspect");
        var line1 = Text(first, color, 12);
        var line2 = Text(label, color, 13);
        line2.SetFontWeight(FontWeights.SemiBold);
        var width = Math.Min(ActualWidth - 8, Math.Min(320, Math.Max(line1.Width, line2.Width) + 28));
        var left = Math.Clamp(x + width + 20 < ActualWidth ? x + 12 : x - width - 12, 4, ActualWidth - width - 4);
        var top = below
            ? Math.Max(4, Top + HeightOfPlot - 64) : Top + 4;
        top = Math.Clamp(top, 4, Math.Max(4, ActualHeight - 62));
        dc.DrawRoundedRectangle(ColorOf("Inspect"), null, new Rect(left, top, width, 58), 8, 8);
        foreach (var line in new[] { line1, line2 })
        {
            line.Trimming = TextTrimming.CharacterEllipsis;
            line.MaxTextWidth = width - 20;
            line.MaxLineCount = 1;
        }
        dc.DrawText(line1, new(left + 12, top + 8));
        dc.DrawText(line2, new(left + 12, top + 29));
    }

    internal void HighlightEvidence(bool atCursor)
    {
        if (!WorkbenchMotion.Enabled || Plot is not MetricHistory h || HeightOfPlot < 20 || WidthOfPlot < 100) return;
        var area = new Rect(Left, Top, WidthOfPlot, HeightOfPlot);
        if (atCursor && Index >= 0 && Index < h.Frames.Count)
        {
            var x = X(h, h.Frames[Index].At);
            area.Intersect(new Rect(x - 24, Top, 48, HeightOfPlot));
        }
        using var dc = _pulse.RenderOpen();
        _pulse.Opacity = 1;
        var tint = ColorOf("Chart").Clone();
        tint.Opacity = 0;
        tint.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(.28, 0, TimeSpan.FromMilliseconds(210))
            { FillBehavior = FillBehavior.Stop });
        dc.DrawRectangle(tint, null, area);
    }
}
