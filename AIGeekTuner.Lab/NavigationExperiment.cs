using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views;

namespace AIGeekTuner.Lab;

/// <summary>仅为可回收性检测显式 GC。切页延迟包含一次 Dispatcher 空闲等待。</summary>
internal static class NavigationExperiment
{
    public static async Task<object> Measure(MainWindow window)
    {
        var shell = (MainWindowViewModel)window.DataContext;
        var frame = (Frame)window.FindName("MainFrame");
        ICommand[] commands =
        [
            shell.ShowSettingsCommand, shell.ShowDiagnosisCommand, shell.ShowTimelineCommand,
            shell.ShowSessionsCommand, shell.ShowHistoryCommand, shell.ShowResultCommand,
            shell.ShowHardwareCommand, shell.ShowDashboardCommand
        ];
        var references = new List<(string Page, WeakReference Reference)>();
        var milliseconds = new List<double>();
        var observations = new List<object>();
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var started = Stopwatch.StartNew();

        for (var cycle = 0; cycle < 13; cycle++)
        {
            foreach (var command in commands)
            {
                var tick = Stopwatch.GetTimestamp();
                command.Execute(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (cycle > 0) milliseconds.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                TrackPage(frame, references);
                // 不操作用户的传感器。在隔离配置中关闭自动刷新，只测界面与导航。
                if (cycle == 0 && frame.Content is SettingsPage { DataContext: SettingsViewModel settings })
                {
                    settings.HardwareAutoRefresh = false;
                    await settings.CommitAutoSaveAsync();
                }
            }
            if (cycle % 4 != 0) continue;

            await Task.Delay(200);
            for (var pass = 0; pass < 2; pass++)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            process.Refresh();
            var alive = references.Where(r => r.Reference.IsAlive).GroupBy(r => r.Page)
                .ToDictionary(g => g.Key, g => g.Count());
            observations.Add(new
            {
                cycle, visited = references.Count, alive, managedBytes = GC.GetTotalMemory(false),
                workingSetBytes = process.WorkingSet64, handles = process.HandleCount
            });
        }
        milliseconds.Sort();
        return new
        {
            navigations = milliseconds.Count, elapsedSeconds = started.Elapsed.TotalSeconds,
            cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
            p50Ms = milliseconds[(int)Math.Ceiling(milliseconds.Count * .5) - 1],
            p95Ms = milliseconds[(int)Math.Ceiling(milliseconds.Count * .95) - 1],
            observations
        };
    }

    private static void TrackPage(Frame frame, List<(string, WeakReference)> references)
    {
        if (frame.Content is not Page page) throw new InvalidOperationException("未能打开页面。");
        references.Add((page.GetType().Name, new WeakReference(page)));
    }
}
