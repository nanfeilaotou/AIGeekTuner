using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AIGeekTuner.Views.Behaviors;

/// <summary>只对操作反馈做过渡。不订阅全局事件，不驱动布局或原始数值。</summary>
internal static class WorkbenchMotion
{
    internal static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast
        && Environment.GetEnvironmentVariable("AIGEEKTUNER_REDUCE_MOTION") != "1";

    internal static void Reveal(UIElement element, double offset = 5)
    {
        if (!Enabled) return;
        var transform = new TranslateTransform();
        element.SetCurrentValue(UIElement.RenderTransformProperty, transform);
        transform.BeginAnimation(TranslateTransform.YProperty, Transition(offset, 0));
        element.BeginAnimation(UIElement.OpacityProperty, Transition(.55, 1));
    }

    internal static void Move(TranslateTransform marker, double next, bool first)
    {
        var current = marker.Y;
        marker.Y = next;
        marker.BeginAnimation(TranslateTransform.YProperty, first || !Enabled ? null : Transition(current, next));
    }

    private static DoubleAnimation Transition(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(155))
    {
        FillBehavior = FillBehavior.Stop,
        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
    };
}
