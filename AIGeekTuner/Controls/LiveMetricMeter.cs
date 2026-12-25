using System;
using System.Windows;
using System.Windows.Media;

namespace AIGeekTuner.Controls
{
    /// <summary>实时量程、当前值和区间标记。颜色跟随应用主题，缺测时不绘制。</summary>
    public sealed class LiveMetricMeter : FrameworkElement
    {
        public static readonly DependencyProperty ScaleMinProperty =
            DependencyProperty.Register(nameof(ScaleMin), typeof(double), typeof(LiveMetricMeter),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ScaleMaxProperty =
            DependencyProperty.Register(nameof(ScaleMax), typeof(double), typeof(LiveMetricMeter),
                new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty CurrentProperty =
            DependencyProperty.Register(nameof(Current), typeof(double), typeof(LiveMetricMeter),
                new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty LowProperty =
            DependencyProperty.Register(nameof(Low), typeof(object), typeof(LiveMetricMeter),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty HighProperty =
            DependencyProperty.Register(nameof(High), typeof(object), typeof(LiveMetricMeter),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public double ScaleMin
        {
            get => (double)GetValue(ScaleMinProperty);
            set => SetValue(ScaleMinProperty, value);
        }

        public double ScaleMax
        {
            get => (double)GetValue(ScaleMaxProperty);
            set => SetValue(ScaleMaxProperty, value);
        }

        public double Current
        {
            get => (double)GetValue(CurrentProperty);
            set => SetValue(CurrentProperty, value);
        }

        /// <summary>object 承载 double?（XAML 绑定 nullable 值）。</summary>
        public object? Low
        {
            get => GetValue(LowProperty);
            set => SetValue(LowProperty, value);
        }

        public object? High
        {
            get => GetValue(HighProperty);
            set => SetValue(HighProperty, value);
        }

        private static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
            "Track", typeof(Brush), typeof(LiveMetricMeter),
            new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

        public LiveMetricMeter() => SetResourceReference(TrackProperty, "ControlBorderBrush");

        private Brush TrackBrush => (Brush)GetValue(TrackProperty);
        private Brush FillBrush => TryFindResource("ChartBrush") as Brush ?? Brushes.Teal;
        private Brush CurrentBrush => TryFindResource("PrimaryTextBrush") as Brush ?? Brushes.Black;
        private Brush LowBrush => TryFindResource("MutedTextBrush") as Brush ?? Brushes.Gray;
        private Brush HighBrush => CurrentBrush;

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);

            var width = ActualWidth;
            var height = ActualHeight;
            if (width <= 1 || height <= 1 || double.IsNaN(Current))
            {
                return;
            }

            var trackHeight = Math.Min(6, height);
            var trackY = (height - trackHeight) / 2;

            // track
            DrawRoundedBar(drawingContext, TrackBrush, 0, width, trackY, trackHeight);

            var geometry = Services.Telemetry.Presentation.LiveMetricMeterMath.Compute(
                ScaleMin, ScaleMax, Current, AsDouble(Low), AsDouble(High));

            // fill（0 → current）
            if (geometry.NormalizedFillEnd > 0.001)
            {
                DrawRoundedBar(
                    drawingContext, FillBrush, 0,
                    Math.Max(trackHeight, width * geometry.NormalizedFillEnd),
                    trackY, trackHeight);
            }

            // low marker（细、淡）
            if (geometry.NormalizedLow.HasValue)
            {
                DrawMarker(drawingContext, LowBrush, width * geometry.NormalizedLow.Value, trackY, trackHeight);
            }

            // high marker（细、稍亮）
            if (geometry.NormalizedHigh.HasValue)
            {
                DrawMarker(drawingContext, HighBrush, width * geometry.NormalizedHigh.Value, trackY, trackHeight);
            }

            // 当前值
            var cx = width * geometry.NormalizedCurrent;
            drawingContext.DrawEllipse(
                CurrentBrush, null,
                new Point(cx, trackY + trackHeight / 2), 3.2, 3.2);
        }

        private static double? AsDouble(object? value) => value switch
        {
            double d => d,
            null => null,
            _ => null,
        };

        private static void DrawRoundedBar(
            DrawingContext context, Brush brush, double x, double width, double y, double height)
        {
            var rect = new Rect(x, y, Math.Max(0, width), height);
            var radius = height / 2;
            context.DrawRoundedRectangle(brush, null, rect, radius, radius);
        }

        private static void DrawMarker(
            DrawingContext context, Brush brush, double centerX, double y, double height)
        {
            var rect = new Rect(centerX - 1.1, y - 2, 2.2, height + 4);
            context.DrawRoundedRectangle(brush, null, rect, 1, 1);
        }
    }
}
