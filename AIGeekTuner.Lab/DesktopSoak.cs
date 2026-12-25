using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views;

namespace AIGeekTuner.Lab;

/// <summary>真实窗口与录制器一起运行。只输出聚合统计，不导出设备名、读数或系统事件正文。</summary>
internal static class DesktopSoak
{
    public static async Task<object> Run(MainWindow window, int seconds)
    {
        if (seconds is < 15 or > 1800) throw new ArgumentOutOfRangeException(nameof(seconds));
        var shell = (MainWindowViewModel)window.DataContext;
        var frame = (Frame)window.FindName("MainFrame");
        if (frame.Content is not Dashboard) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var anchor = new SessionDatabase(System.IO.Path.Combine(ApplicationDataPaths.Default.RootDirectory, "Timeline"));
        shell.ShowSessionsCommand.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var vm = (SessionsViewModel)((Page)frame.Content).DataContext;
        vm.StartRecordingCommand.Execute(null);
        if (!vm.IsRecording) throw new InvalidOperationException("未启动。");

        using var process = Process.GetCurrentProcess();
        var samples = new List<object>();
        var lateness = new List<double>();
        var cpu = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        var last = watch.Elapsed;
        var next = 0;
        var changed = 0;
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            await Task.Delay(250);
            var elapsed = watch.Elapsed;
            lateness.Add(Math.Max(0, (elapsed - last).TotalMilliseconds - 250));
            last = elapsed;
            if (elapsed.TotalSeconds < next) continue;
            next += 60;
            process.Refresh();
            var work = process.WorkingSet64;
            var usage = await Task.Run(anchor.Usage);
            if (work > 900L * 1024 * 1024) throw new InvalidOperationException("测试进程工作集超过限制。");
            samples.Add(new { seconds = (int)elapsed.TotalSeconds, work, handles = process.HandleCount,
                usage.UsedBytes, cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds });
            Console.Error.WriteLine($"elapsed={elapsed.TotalSeconds:F0} working_set={work} bytes={usage.UsedBytes}");

            switch (changed++ % 5)
            {
                case 0: shell.ShowHardwareCommand.Execute(null); break;
                case 1: shell.ShowDashboardCommand.Execute(null); break;
                case 2: window.WindowState = WindowState.Minimized; break;
                case 3: window.WindowState = WindowState.Normal; shell.ShowTimelineCommand.Execute(null); break;
                case 4: shell.ShowSessionsCommand.Execute(null); break;
            }
        }

        window.WindowState = WindowState.Normal;
        shell.ShowSessionsCommand.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var stop = Stopwatch.StartNew();
        await vm.StopAndAnalyzeCommand.ExecuteAsync();
        stop.Stop();
        var entry = await Task.Run(() => anchor.Page().Single());
        var saved = await Task.Run(() => anchor.Load(entry.Id)) ?? throw new InvalidOperationException();
        if (!vm.IsDetailMode || entry.Status != RecordingStatus.Completed ||
            saved.Samples.Count != entry.SampleCount || saved.Summary?.SampleCount != entry.SampleCount)
            throw new InvalidOperationException("录制摘要、样本和界面状态不一致。");
        var evidence = await Task.Run(() => anchor.LoadIncidents(entry.Id));
        lateness.Sort();
        return new
        {
            seconds, intervalMs = entry.IntervalMs, entry.SampleCount,
            emptyFrames = saved.Samples.Count(s => s.Readings.Count == 0),
            firstFrameEmpty = saved.Samples.FirstOrDefault()?.Readings.Count == 0,
            busyTransitions = saved.Events.Count(e => e.From == "Busy" || e.To == "Busy"),
            firstFrameMs = saved.Samples.FirstOrDefault()?.ReadDurationMs,
            stopMs = stop.Elapsed.TotalMilliseconds, incidentQuery = evidence?.QueryStatus.ToString(),
            heartbeat = new { intervalMs = 250, count = lateness.Count, maxDelayMs = lateness[^1],
                p95DelayMs = lateness[(int)Math.Ceiling(lateness.Count * 0.95) - 1] },
            samples
        };
    }
}
