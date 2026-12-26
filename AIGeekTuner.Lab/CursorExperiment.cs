using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Threading;
using AIGeekTuner.Controls;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views;

namespace AIGeekTuner.Lab;

/// <summary>与拖动固定点、键盘逐帧共用 FocusAt。只测 UI 线程提交绘制命令的开销。</summary>
internal static class CursorExperiment
{
    public static async Task<object> Measure(MainWindow window)
    {
        var frame = (Frame)window.FindName("MainFrame");
        var shell = (MainWindowViewModel)window.DataContext;
        window.Width = 1180;
        window.Height = 760;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        static async Task Ready(Func<bool> check)
        {
            var wait = Stopwatch.StartNew();
            do
            {
                if (wait.Elapsed.TotalSeconds > 12) throw new TimeoutException("等待时间线超时。");
                await Task.Delay(5);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            } while (!check());
        }

        var clock = Stopwatch.StartNew();
        shell.ShowTimelineCommand.Execute(null);
        await Ready(() => frame.Content is TimelinePage { DataContext: TimelineViewModel { Busy: false } });
        var page = (TimelinePage)frame.Content;
        var timeline = (TimelineViewModel)page.DataContext;
        var enterMs = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        await timeline.Demo.ExecuteAsync();
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        var demoMs = clock.Elapsed.TotalMilliseconds;
        var chart = (HistoryChart)page.FindName("Chart");
        if (timeline.History is not { Total: 361, Valid: 355, Peak.Value: 98 } || !chart.IsVisible)
            throw new InvalidOperationException("缺少完整合成曲线。");

        void Tick(int i)
        {
            int offset = i % 361;
            timeline.FocusAt(OfflineCase.Start.AddSeconds(offset));
            window.UpdateLayout();
            if (chart.Index != offset || timeline.Focused?.At != OfflineCase.Start.AddSeconds(offset) ||
                (timeline.Focused.Value.Value is null) != (offset is >= 210 and < 216))
                throw new InvalidOperationException("原始帧命中错误。");
        }

        await Task.Delay(300);
        for (var i = 0; i < 48; i++) Tick(i);
        var passes = chart.CurveBuildCount;
        var us = new double[361];
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < us.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            Tick(i);
            us[i] = Math.Round(Stopwatch.GetElapsedTime(start).TotalMicroseconds, 1);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        var rebuilt = chart.CurveBuildCount - passes;
        var sorted = us.Order().ToArray();
        var size = new { chart.ActualWidth, chart.ActualHeight };
        timeline.ShowReport.Execute(null);
        await Ready(() => frame.Content is SessionsPage { DataContext: SessionsViewModel { IsDetailMode: true } });
        var report = (SessionsViewModel)((Page)frame.Content).DataContext;
        await report.AnalyzeCommand.ExecuteAsync();
        var citation = report.Findings.First().Evidence.First();
        clock.Restart();
        citation.Open.Execute(null);
        await Ready(() => frame.Content is TimelinePage && !timeline.Busy && timeline.History?.Total == 61);
        if (timeline.Focused?.At != OfflineCase.Start.AddSeconds(213))
            throw new InvalidOperationException("报告未返回事故采样。");
        return new
        {
            enterMs, demoMs, returnMs = clock.Elapsed.TotalMilliseconds,
            size, warmup = 48, count = us.Length, allocated, curveBuilds = rebuilt,
            p50Us = sorted[180], p95Us = sorted[342], rawUs = us
        };
    }
}
