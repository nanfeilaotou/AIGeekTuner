using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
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
        if (Environment.GetEnvironmentVariable("AIGEEKTUNER_LAB_FIXED_PLOT") == "1")
        {
            chart.Width = 678;
            chart.Height = 230;
            window.UpdateLayout();
        }
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(timeline.History.Frames)));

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
        var trace = new List<(string Step, double Ms)>();
        void Observe(string step) => trace.Add((step, clock.Elapsed.TotalMilliseconds));
        frame.Navigated += (_, _) => Observe("navigated");
        timeline.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TimelineViewModel.Busy))
                Observe(timeline.Busy ? "read" : "ready");
            if (e.PropertyName == nameof(TimelineViewModel.History) && timeline.History != null)
                Observe("plot");
        };
        clock.Restart();
        citation.Open.Execute(null);
        Observe("command");
        await Ready(() => frame.Content is TimelinePage && !timeline.Busy && timeline.History?.Total == 61);
        var returnMs = clock.Elapsed.TotalMilliseconds;
        Observe("idle");
        if (timeline.Focused?.At != OfflineCase.Start.AddSeconds(213))
            throw new InvalidOperationException("报告未返回事故采样。");
        var warm = new List<double>();
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(250);
            timeline.ShowReport.Execute(null);
            await Ready(() => frame.Content is SessionsPage);
            await Task.Delay(250);
            await Ready(() => report.HasAnalysis && report.Findings.Count > 0);
            var link = report.Findings.First().Evidence.First();
            clock.Restart();
            link.Open.Execute(null);
            Observe("command");
            await Ready(() => frame.Content is TimelinePage && !timeline.Busy && timeline.History?.Total == 61);
            warm.Add(clock.Elapsed.TotalMilliseconds);
            Observe("idle");
        }
        return new
        {
            enterMs, demoMs, returnMs, warm, trace = trace.Select(t => new { t.Step, t.Ms }),
            size, fingerprint, warmup = 48, count = us.Length, allocated, curveBuilds = rebuilt,
            p50Us = sorted[180], p95Us = sorted[342], rawUs = us
        };
    }
}
