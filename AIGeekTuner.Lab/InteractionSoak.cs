using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AIGeekTuner.Controls;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views;
using static AIGeekTuner.Services.Telemetry.Recording.TelemetrySessionAnalyzer;

namespace AIGeekTuner.Lab;

/// <summary>实机只读录制与独立合成案例共存。按时间交替静置和交互，不读事件日志，不请求模型。</summary>
internal static class InteractionSoak
{
    public static async Task<object> Run(MainWindow window, int pairs, int seconds)
    {
        if (pairs is < 1 or > 15 || seconds is < 8 or > 60) throw new ArgumentOutOfRangeException();
        if (Environment.GetEnvironmentVariable("AIGEEKTUNER_SERVICE_PORT") != null)
            throw new InvalidOperationException("仅允许独立桌面。");
        var db = new SessionDatabase(Path.Combine(ApplicationDataPaths.Default.RootDirectory, "Timeline"));
        var shell = (MainWindowViewModel)window.DataContext;
        var frame = (Frame)window.FindName("MainFrame");
        shell.ShowTimelineCommand.Execute(null);
        await WindowReview.Until(() => frame.Content is TimelinePage { IsLoaded: true, DataContext: TimelineViewModel { Busy: false } });
        var timeline = (TimelineViewModel)((Page)frame.Content).DataContext;
        await timeline.Demo.ExecuteAsync();
        await WindowReview.Until(() => !timeline.Busy && timeline.IsDemo);
        shell.ShowSessionsCommand.Execute(null);
        await WindowReview.Until(() => frame.Content is SessionsPage { IsLoaded: true });
        var sessions = (SessionsViewModel)((Page)frame.Content).DataContext;
        using var process = Process.GetCurrentProcess();
        var timer = Stopwatch.StartNew();
        sessions.StartRecordingCommand.Execute(null);
        if (!sessions.IsRecording) throw new InvalidOperationException("录制未开始。");

        List<(DateTimeOffset Start, bool Active)> periods = [];
        List<object> work = [];
        int gestures = 0;
        try
        {
            shell.ShowTimelineCommand.Execute(null);
            await WindowReview.Until(() => frame.Content is TimelinePage { IsLoaded: true } && !timeline.Busy && timeline.IsDemo);
            for (var i = 0; i < pairs * 2; i++)
            {
                bool active = i % 4 is 1 or 2; // ABBA，减小预热和时间顺序偏差。
                var cpu = process.TotalProcessorTime;
                var begin = timer.Elapsed;
                var moves = 0;
                periods.Add((DateTimeOffset.UtcNow, active));
                if (active)
                {
                    await timeline.Locate.ExecuteAsync(timeline.Events.Single());
                    timeline.AnalyzeRange.Execute(null);
                    await WindowReview.Until(() => frame.Content is SessionsPage { IsLoaded: true }
                        && !sessions.OpeningReport && sessions is { IsDetailMode: true, HasRange: true, IsOfflineExample: true });
                    await sessions.SaveObservations.ExecuteAsync();
                    if (sessions.CurrentReport?.Revision == null || !sessions.IsRecording)
                        throw new InvalidOperationException("录制或选区报告丢失。");
                    sessions.Findings.SelectMany(f => f.Evidence).First(e => e.Label.Contains("4101")).Open.Execute(null);
                    await WindowReview.Until(() => frame.Content is TimelinePage { IsLoaded: true } &&
                        !timeline.Busy && timeline.History?.Valid == 55);
                }
                var chart = (HistoryChart)((Page)frame.Content).FindName("Chart");
                while ((timer.Elapsed - begin).TotalSeconds < seconds)
                {
                    if (active)
                    {
                        var phase = Math.Abs(moves % 120 - 60) / 60d;
                        chart.Preview(new Point(62 + (chart.ActualWidth - 76) * phase, 80));
                        if (chart.HoverIndex < 0 || timeline.Range?.AnchorId != "incident:0001")
                            throw new InvalidOperationException("悬停污染选区或命中失败。");
                        moves++;
                    }
                    await Task.Delay(100);
                }
                gestures += moves;
                process.Refresh();
                if (process.WorkingSet64 > 750 * 1024 * 1024) throw new InvalidOperationException("工作集超过保护阈值。");
                work.Add(new { active, moves, seconds = (timer.Elapsed - begin).TotalSeconds,
                    cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds, work = process.WorkingSet64,
                    handles = process.HandleCount });
                Console.Error.WriteLine($"block={i + 1}, seconds={timer.Elapsed.TotalSeconds:F1}, previews={moves}");
            }
        }
        finally { await sessions.FinishForShutdownAsync(); }

        var entry = db.Page().Single(s => s.Origin == "live");
        var live = db.Load(entry.Id)!;
        var stored = db.Reports(OfflineCase.Id);
        if (entry.Status != RecordingStatus.Completed || live.Samples.Count != entry.SampleCount ||
            live.Summary?.SampleCount != live.Samples.Count || stored.Count != pairs || db.LoadIncidents(entry.Id) != null ||
            db.HasAnalysis(entry.Id) || db.Usage().InProgressCount != 0)
            throw new InvalidDataException("录制与合成分析未正确隔离。");

        object Describe(bool active)
        {
            var selected = live.Samples.Select((s, i) => (s, i)).Where(pair =>
                periods.LastOrDefault(p => p.Start <= pair.s.CapturedAtUtc).Active == active).ToArray();
            var deltas = selected.Where(p => p.i != 0)
                .Select(p => (p.s.CapturedAtUtc - live.Samples[p.i - 1].CapturedAtUtc).TotalMilliseconds).Order().ToArray();
            return new { samples = selected.Length, empty = selected.Count(p => p.s.Readings.Count == 0),
                over1p5 = deltas.Count(t => t > 1.5 * entry.IntervalMs),
                p50Ms = PercentileNearestRank(deltas, .50), p95Ms = PercentileNearestRank(deltas, .95), maxMs = deltas.Max() };
        }

        return new { seconds = timer.Elapsed.TotalSeconds, pairs, entry.IntervalMs, gestures, reports = stored.Count,
            saved = live.Samples.Count, idle = Describe(false), interactive = Describe(true), work };
    }
}
