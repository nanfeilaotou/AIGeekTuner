using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Themes;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views;

namespace AIGeekTuner.Lab;

/// <summary>仅采集隔离进程中的合成案例页面。禁止桌面截图和导出真实设备/事件。</summary>
internal static class WindowReview
{
    public static Task<object> Run(string directory)
    {
        var done = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/AIGeekTuner;component/Themes/Workbench.xaml")
                });
                var window = new MainWindow { ShowActivated = false };
                window.Show();
                app.Dispatcher.BeginInvoke(async () =>
                {
                    try
                    {
                        var result = await Inspect(window, directory);
                        window.Close();
                        app.Shutdown();
                        done.TrySetResult(result);
                    }
                    catch (Exception error) { done.TrySetException(error); app.Shutdown(); }
                });
                app.Run();
            }
            catch (Exception error) { done.TrySetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static async Task<object> Inspect(MainWindow window, string directory)
    {
        Directory.CreateDirectory(directory);
        var frame = (Frame)window.FindName("MainFrame");
        var shell = (MainWindowViewModel)window.DataContext;
        var captures = new List<string>();
        async Task Capture(string name)
        {
            await Task.Delay(100);
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            window.UpdateLayout();
            if (frame.Content is not (TimelinePage or SessionsPage))
                throw new InvalidOperationException("非示例页面禁止公开捕获。");
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            var path = Path.Combine(directory, name + ".png");
            using var stream = File.Create(path);
            png.Save(stream);
            captures.Add(name);
        }

        shell.ShowSettingsCommand.Execute(null);
        await Until(() => frame.Content is SettingsPage);
        var settings = (SettingsPage)frame.Content;
        var refresh = (ComboBox)settings.FindName("HardwareIntervalCombo");
        var record = (ComboBox)settings.FindName("RecordingIntervalCombo");
        if (record.SelectedIndex != 1 || refresh.SelectedIndex != 1)
            throw new InvalidOperationException($"刷新间隔初始选择异常 {refresh.SelectedIndex}/{record.SelectedIndex}");
        refresh.SelectedIndex = 2;
        await ((SettingsViewModel)settings.DataContext).CommitAutoSaveAsync();
        if (((SettingsViewModel)settings.DataContext).HardwareRefreshIntervalMs != 5000 || record.SelectedIndex != 1)
            throw new InvalidOperationException("刷新间隔没有独立生效。");
        shell.ShowTimelineCommand.Execute(null);
        await Until(() => frame.Content is TimelinePage { DataContext: TimelineViewModel { Busy: false } });
        var vm = (TimelineViewModel)((Page)frame.Content).DataContext;
        await vm.Demo.ExecuteAsync();
        if (!vm.IsDemo || vm.History?.Total != 361 || vm.Events.Count != 1)
            throw new InvalidOperationException($"示例加载失败 {vm.Message}");
        await Capture("timeline-light");
        await vm.Locate.ExecuteAsync(vm.Events.Single());
        if (vm.History?.Total != 61 || vm.Focused?.Value != null || vm.Focused is null)
            throw new InvalidOperationException("缺测时间定位错误。");
        ((Button)window.FindName("ThemeToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => Appearance.IsDark);
        await Capture("timeline-dark");
        window.Width = 1024;
        window.Height = 680;
        await Capture("timeline-min");
        vm.Peak.Execute(null);
        if (vm.Focused?.Value != vm.History.Peak?.Value) throw new InvalidOperationException("峰值定位错误。");
        await vm.Whole.ExecuteAsync();
        vm.ShowReport.Execute(null);
        await Until(() => frame.Content is SessionsPage { DataContext: SessionsViewModel { IsDetailMode: true } });
        var report = (SessionsViewModel)((Page)frame.Content).DataContext;
        if (report.CurrentDetailSessionId != OfflineCase.Id) throw new InvalidOperationException("会话归属错误。");
        await report.AnalyzeCommand.ExecuteAsync();
        if (!report.HasAnalysis || report.Findings.Count == 0) throw new InvalidOperationException(report.AnalysisError);
        if (Environment.GetEnvironmentVariable("AIGEEKTUNER_SERVICE_PORT") != null &&
            (!report.UseQueue || !report.AnalysisDurationText.Contains("offline-fixture")))
            throw new InvalidOperationException("未通过预期的本机服务。");
        await Capture("report-min");
        ((Button)window.FindName("ThemeToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !Appearance.IsDark);
        window.Width = 1180;
        window.Height = 760;
        await Capture("report-light");
        var citation = report.Findings.First().Evidence.First();
        if (!citation.Open.CanExecute(null)) throw new InvalidOperationException("示例证据不可用。");
        citation.Open.Execute(null);
        await Until(() => frame.Content is TimelinePage && !vm.Busy && vm.History?.Total == 61);
        if (vm.Selected?.Entry.Id != OfflineCase.Id || vm.Focused?.Value != null)
            throw new InvalidOperationException("跨页证据定位错误。");
        return new { captures, report.HasAnalysis, report.UseQueue, findings = report.Findings.Count, events = report.IncidentRows.Count };
    }

    private static async Task Until(Func<bool> predicate)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("页面加载超时。");
            await Task.Delay(50);
        }
    }
}
