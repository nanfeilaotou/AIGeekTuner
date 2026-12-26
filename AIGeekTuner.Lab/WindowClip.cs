using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIGeekTuner.Controls;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views;
using AIGeekTuner.Views.Behaviors;

namespace AIGeekTuner.Lab;

/// <summary>定时采样本进程 WPF 视觉树。没有桌面、其他窗口、音频或真实硬件画面。</summary>
internal static class WindowClip
{
    public static async Task<object> Record(MainWindow window, string directory)
    {
        if (Directory.Exists(directory)) throw new IOException("请选择新的录制输出目录。");
        if (Environment.GetEnvironmentVariable("AIGEEKTUNER_SERVICE_PORT") != null)
            throw new InvalidOperationException("录屏仅使用本机统计。");
        Directory.CreateDirectory(directory);
        var frame = (Frame)window.FindName("MainFrame");
        var shell = (MainWindowViewModel)window.DataContext;
        shell.ShowTimelineCommand.Execute(null);
        await WindowReview.Until(() => frame.Content is TimelinePage { IsLoaded: true, DataContext: TimelineViewModel { Busy: false } });
        var vm = (TimelineViewModel)((Page)frame.Content).DataContext;
        await vm.Demo.ExecuteAsync();
        await Task.Delay(280);
        var dpi = VisualTreeHelper.GetDpi(window);
        var width = 2 * (int)Math.Round(window.ActualWidth * dpi.DpiScaleX / 2);
        var height = 2 * (int)Math.Round(window.ActualHeight * dpi.DpiScaleY / 2);
        var directoryIndex = new List<(string Name, double At)>();
        var clock = Stopwatch.StartNew();
        using var done = new CancellationTokenSource();
        async Task Capture()
        {
            while (!done.IsCancellationRequested)
            {
                await Task.Delay(32);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                var allowed = frame.Content switch
                {
                    TimelinePage { DataContext: TimelineViewModel { IsDemo: true } t } =>
                        t.Comparison == null || (t.Comparison.A.Entry.Origin == "demo" && t.Comparison.B.Entry.Origin == "demo"),
                    SessionsPage { DataContext: SessionsViewModel { IsDetailMode: true, IsOfflineExample: true } } => true,
                    _ => false
                };
                if (!allowed) continue;
                if (clock.Elapsed.TotalSeconds > 55 || directoryIndex.Count > 900)
                    throw new TimeoutException("录制中止，超过时长或帧数上限。");
                var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                var now = clock.Elapsed.TotalSeconds;
                bitmap.Render(window);
                bitmap.Freeze();
                var name = $"app-{directoryIndex.Count:D4}.png";
                await Task.Run(() =>
                {
                    var image = new PngBitmapEncoder();
                    image.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew);
                    image.Save(stream);
                });
                directoryIndex.Add((name, now));
            }
        }

        var writing = Capture();
        var chapters = new List<object>();
        void Mark(string action) => chapters.Add(new { action, at = Math.Round(clock.Elapsed.TotalSeconds, 3) });
        try
        {
            HistoryChart Chart() => (HistoryChart)((Page)frame.Content).FindName("Chart");
            Point At(double second, double y = 70) => new(62 + second * (Chart().ActualWidth - 76) / Math.Max(1, vm.History!.Total - 1), y);
            async Task Move(double a, double b, double seconds)
            {
                var time = Stopwatch.StartNew();
                while (time.Elapsed.TotalSeconds < seconds)
                {
                    Chart().Preview(At(a + (b - a) * time.Elapsed.TotalSeconds / seconds));
                    await Task.Delay(22);
                }
                Chart().Preview(At(b));
            }
            Mark("whole");
            await Task.Delay(1200);
            await Move(52, 204, 1.65);
            await Task.Delay(400);
            Chart().Preview(At(213, 19));
            await Task.Delay(1100);
            Mark("locate");
            Chart().BeginGesture(At(213, 19));
            Chart().FinishGesture(At(213, 19));
            await WindowReview.Until(() => !vm.Busy && vm.History?.Valid == 55);
            await Task.Delay(1300);
            await Move(17, 30, 1);
            await Task.Delay(1050);
            Mark("preview");
            vm.AnalyzeRange.Execute(null);
            await WindowReview.Until(() => frame.Content is SessionsPage { DataContext: SessionsViewModel
                { HasRange: true, IsDetailMode: true, OpeningReport: false } });
            var report = (SessionsViewModel)((Page)frame.Content).DataContext;
            await Task.Delay(1350);
            Mark("save");
            if (report.AnalyzeButtonLabel != "生成统计报告") throw new InvalidOperationException("示例操作必须是本地统计。");
            await report.AnalyzeCommand.ExecuteAsync();
            if (report.CurrentReport?.Revision == null) throw new InvalidOperationException("未找到演示报告。");
            await Task.Delay(3000);
            Mark("citation");
            report.Findings.SelectMany(f => f.Evidence).First(e => e.Label.Contains("4101")).Open.Execute(null);
            await WindowReview.Until(() => frame.Content is TimelinePage { IsLoaded: true } && !vm.Busy && vm.History?.Valid == 55);
            await Task.Delay(1200);
            vm.Pin.Execute(null);
            await Task.Delay(400);
            Mark("drag");
            Chart().BeginGesture(At(27));
            await Move(27, 32, 1.1);
            await Task.Delay(500);
            Chart().FinishGesture(At(32));
            await WindowReview.Until(() => !vm.Busy && vm.History is { Valid: 0, Total: 6 });
            await Task.Delay(1650);
            Mark("counterexample");
            var page = (TimelinePage)frame.Content;
            var open = (Button)page.FindName("LibraryButton");
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(1250);
            ((Button)page.FindName("ExampleFull")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WindowReview.Until(() => !vm.Busy && vm.Selected?.Entry.Id == OfflineCase.NoGap);
            await vm.Locate.ExecuteAsync(vm.Events.Single());
            await Task.Delay(2100);
            Mark("compare");
            await vm.Compare.ExecuteAsync();
            if (vm.Comparison?.AnchorAvailable != true) throw new InvalidOperationException("无法对齐事件。");
            await Task.Delay(800);
            await vm.ToggleAlignment.ExecuteAsync();
            await Task.Delay(750);
            var panel = (RecordingComparisonView)((TimelinePage)frame.Content).FindName("CompareView");
            var compareChart = (HistoryChart)panel.FindName("Chart");
            Mark("missing-vs-zero");
            compareChart.Preview(new Point(62 + (compareChart.ActualWidth - 76) / 2, 55));
            if (vm.Comparison is not { ByEvent: true } aligned || compareChart.HoverIndex != 30 ||
                aligned.A.History.Frames[30].Value != null || aligned.B.History.Frames[30].Value != 0)
                throw new InvalidOperationException("对比游标未命中预期的缺测与零值。");
            await Task.Delay(2700);
        }
        finally
        {
            await done.CancelAsync();
            await writing;
        }
        var list = new StringBuilder("ffconcat version 1.0\n");
        for (var i = 0; i < directoryIndex.Count; i++)
        {
            var (name, at) = directoryIndex[i];
            var next = i + 1 < directoryIndex.Count ? directoryIndex[i + 1].At : at + .35;
            list.AppendLine("file " + name).AppendLine("duration " + (next - at).ToString("0.000000", CultureInfo.InvariantCulture));
        }
        list.AppendLine("file " + directoryIndex[^1].Name);
        await File.WriteAllTextAsync(Path.Combine(directory, "time.ffconcat"), list.ToString(), new UTF8Encoding(false));
        return new { capture = "WPF visual tree, scripted synthetic gestures", width, height,
            motion = WorkbenchMotion.Enabled, frames = directoryIndex.Count, seconds = clock.Elapsed.TotalSeconds, chapters };
    }
}
