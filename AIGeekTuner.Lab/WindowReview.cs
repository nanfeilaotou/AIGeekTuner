using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIGeekTuner.Models;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Hardware;
using AIGeekTuner.Services.Telemetry;
using AIGeekTuner.Services.Navigation;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Themes;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views;

namespace AIGeekTuner.Lab;

/// <summary>仅采集隔离进程中的合成案例页面。禁止桌面截图和导出真实设备/事件。</summary>
internal static class WindowReview
{
    public static Task<object> Run(Func<MainWindow, Task<object>> inspect)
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
                        var result = await inspect(window);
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

    internal static async Task<object> Inspect(MainWindow window, string directory)
    {
        Directory.CreateDirectory(directory);
        var frame = (Frame)window.FindName("MainFrame");
        var shell = (MainWindowViewModel)window.DataContext;
        var simulated = new SimulatedHardware();
        using var fakeHardware = new HardwareInfoViewModel(simulated, simulated, simulated);
        var captures = new List<string>();
        async Task Capture(string name)
        {
            await Task.Delay(250);
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            window.UpdateLayout();
            var rail = (StackPanel)window.FindName("NavigationItems");
            var active = rail.Children.OfType<Button>().Single(item => item.Tag as string == shell.CurrentPageName);
            if (active.Content as string != shell.CurrentPageDisplayName)
                throw new InvalidOperationException($"导航和窗口标题不一致。{active.Content} / {shell.CurrentPageDisplayName}");
            var allowed = frame.Content is TimelinePage or SessionsPage or DiagnosisPage or SettingsPage or ResultPage or DiagnosisHistoryPage
                or Dashboard { DataContext: DemoDashboard } ||
                frame.Content is HardwareInfoPage hardwarePage && ReferenceEquals(hardwarePage.DataContext, fakeHardware);
            if (!allowed)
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
        await Capture("settings-new");
        var navigation = (WrapPanel)settings.FindName("Anchors");
        var panel = (ScrollViewer)settings.FindName("SettingsScroll");
        var toggle = (Button)window.FindName("ThemeToggle");
        window.Width = 1024;
        window.Height = 680;
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => Appearance.IsDark && toggle.IsEnabled);
        await Capture("settings-dark");
        var sampling = navigation.Children.OfType<RadioButton>().Single(b => (string)b.Tag == "CaptureSection");
        sampling.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => panel.VerticalOffset > 100 && sampling.IsChecked == true);
        await Capture("settings-intervals");
        shell.ShowDiagnosisCommand.Execute(null);
        await Until(() => frame.Content is DiagnosisPage);
        var diagnosis = (DiagnosisViewModel)((Page)frame.Content).DataContext;
        diagnosis.FaultLogText = "[离线输入示例 · 合成日志]\n20:43:29  GPU sensor available\n" +
            "20:43:30  Sampling gap\n20:43:33  Display 4101 error\n20:43:36  Sampling resumed";
        diagnosis.UserDescription = "离线示例。屏幕短暂黑屏后恢复，想知道哪些记录还需要核对。";
        await diagnosis.PreviewCommand.ExecuteAsync();
        if (!diagnosis.PreviewVisible) throw new InvalidOperationException("未显示预览。");
        await Capture("log-preview-min");
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !Appearance.IsDark && toggle.IsEnabled);
        window.Width = 1180;
        window.Height = 760;
        await Capture("log-preview");
        shell.ShowResultCommand.Execute(null);
        await Until(() => frame.Content is ResultPage);
        await Capture("result-empty");
        shell.ShowHistoryCommand.Execute(null);
        await Until(() => frame.Content is DiagnosisHistoryPage);
        await Capture("history-empty");
        shell.ShowSessionsCommand.Execute(null);
        await Until(() => frame.Content is SessionsPage);
        // 新录制页面与仪表盘复用真实实时预览。只测布局，不截取本机数值。
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        shell.ShowTimelineCommand.Execute(null);
        await Until(() => frame.Content is TimelinePage { DataContext: TimelineViewModel { Busy: false } });
        var vm = (TimelineViewModel)((Page)frame.Content).DataContext;
        await Capture("timeline-empty");
        await vm.Demo.ExecuteAsync();
        if (!vm.IsDemo || vm.History?.Total != 361 || vm.Events.Count != 1)
            throw new InvalidOperationException($"示例加载失败 {vm.Message}");
        await Capture("timeline-light");
        var timelinePage = (Page)frame.Content;
        var plot = (AIGeekTuner.Controls.HistoryChart)timelinePage.FindName("Chart");
        var index = vm.PointIndex;
        plot.Preview(new Point(plot.ActualWidth - 15, 50));
        if (plot.HoverIndex != 360 || index != vm.PointIndex) throw new InvalidOperationException("悬停更改了已固定位置。");
        await Capture("hover-right");
        plot.Preview(new Point(62, 50));
        if (plot.HoverIndex != 0 || index != vm.PointIndex) throw new InvalidOperationException("首帧预览不准确。");
        await Capture("hover-left");
        Point At(int second, double y = 60) => new(62 + second * (plot.ActualWidth - 76) / 360, y);
        plot.BeginGesture(At(244));
        plot.FinishGesture(At(244));
        if (vm.PointIndex != 244 || vm.Focused?.Value != 0 || vm.History.Total != 361)
            throw new InvalidOperationException("单击固定位置错误。");
        plot.BeginGesture(At(215));
        plot.Preview(At(210));
        if (vm.Range != null || vm.History.Total != 361) throw new InvalidOperationException("拖动预览提前提交。");
        plot.FinishGesture(At(210));
        await Until(() => !vm.Busy && vm.History?.Total == 6);
        if (vm.History.Valid != 0 || vm.History.P95 != null) throw new InvalidOperationException("全空窗口读数被补零。");
        await Capture("missing-only");
        await vm.Whole.ExecuteAsync();
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        plot.BeginGesture(At(213, 19));
        plot.FinishGesture(At(213, 19));
        await Until(() => !vm.Busy && vm.History?.Total == 61);
        if (vm.History?.Total != 61 || vm.Focused?.Value != null || vm.Focused is null)
            throw new InvalidOperationException("缺测时间定位错误。");
        ((Button)window.FindName("ThemeToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => Appearance.IsDark);
        await Capture("timeline-dark");
        window.Width = 1024;
        window.Height = 680;
        await Capture("timeline-min");
        var library = (Button)timelinePage.FindName("LibraryButton");
        library.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Capture("library-min");
        var datePicker = (DatePicker)timelinePage.FindName("FromDay");
        var dateError = (TextBlock)timelinePage.FindName("DateError");
        datePicker.Text = "not-a-date";
        await Until(() => dateError.IsVisible);
        datePicker.SelectedDate = OfflineCase.Start.ToLocalTime().Date;
        await Until(() => !dateError.IsVisible && vm.FromDay == OfflineCase.Start.ToLocalTime().Date);
        datePicker.SelectedDate = null;
        await Until(() => vm.FromDay == null);
        library.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var chart = (AIGeekTuner.Controls.HistoryChart)((Page)frame.Content).FindName("Chart");
        if (AIGeekTuner.Views.Behaviors.WindowDragHitTest.IsDraggableFrom(chart, window))
            throw new InvalidOperationException("图表手势被窗口拖动截获。");
        var before = vm.PointIndex;
        var right = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(chart), 0, System.Windows.Input.Key.Right)
        {
            RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent
        };
        chart.RaiseEvent(right);
        if (!right.Handled || vm.PointIndex != before + 1)
            throw new InvalidOperationException("键盘逐帧查看失败。");
        void Press(System.Windows.Input.Key key, AIGeekTuner.Controls.HistoryChart? control = null)
        {
            control ??= chart;
            var gesture = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(control), 0, key) { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent };
            control.RaiseEvent(gesture);
            if (!gesture.Handled) throw new InvalidOperationException("图表键未处理。");
        }
        Press(System.Windows.Input.Key.Space);
        Press(System.Windows.Input.Key.Left);
        Press(System.Windows.Input.Key.Escape);
        if (vm.Busy || vm.History?.Total != 61) throw new InvalidOperationException("取消预览时意外更改已确认范围。");
        Press(System.Windows.Input.Key.Space);
        Press(System.Windows.Input.Key.Right);
        Press(System.Windows.Input.Key.Right);
        Press(System.Windows.Input.Key.Enter);
        await Until(() => !vm.Busy && vm.History?.Total == 3);
        if (vm.History.Valid != 0) throw new InvalidOperationException("键盘选区未保留缺口。");
        await vm.SelectSpanAsync(OfflineCase.Start.AddSeconds(222), OfflineCase.Start.AddSeconds(202));
        if (vm.History?.Total != 21 || vm.History.Valid != 15)
            throw new InvalidOperationException("窗口统计与原始帧不一致。");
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
        var primary = report.CurrentReport!;
        var incidentRange = vm.Range ?? throw new InvalidOperationException("缺少事件范围。");
        vm.AnalyzeRange.Execute(null);
        await Until(() => frame.Content is SessionsPage && !report.OpeningReport && report.CurrentReport?.Range == incidentRange);
        if (report.HasAnalysis || !report.CoverageText.Contains("55/61") || report.CanUseVoice)
            throw new InvalidOperationException("整段分析或语音串入选区。");
        await Capture("range-preview");
        await report.AnalyzeCommand.ExecuteAsync();
        var second = report.CurrentReport!;
        if (!report.HasAnalysis || second.Revision == null || second.Revision == primary.Revision)
            throw new InvalidOperationException("选区报告保存失败。" + report.AnalysisError);
        await Capture("range-report");
        var versions = (ComboBox)((Page)frame.Content).FindName("Versions");
        if (versions.SelectedItem is not ReportOption option || option.Revision != second.Revision)
            throw new InvalidOperationException($"版本未选中 VM={report.SelectedReport?.Revision} UI={versions.SelectedIndex} count={versions.Items.Count}");
        var presenter = (ContentPresenter)versions.Template.FindName("ContentSite", versions);
        var rendered = VisualTreeHelper.GetChildrenCount(presenter) > 0 ? VisualTreeHelper.GetChild(presenter, 0) as TextBlock : null;
        if (rendered?.Text != option.Title || !rendered.IsVisible)
            throw new InvalidOperationException("下拉框闭合时没有正确显示报告版本。");
        var content = (ScrollViewer)((Page)frame.Content).FindName("ContentScroll");
        content.ScrollToVerticalOffset(74);
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        var offset = content.VerticalOffset;
        if (offset < 50) throw new InvalidOperationException("未能创建滚动复现场景。");
        var eventLink = report.Findings.SelectMany(f => f.Evidence).First(e => e.Label.Contains("4101"));
        eventLink.Open.Execute(null);
        await Until(() => frame.Content is TimelinePage && !vm.Busy && vm.Range == incidentRange);
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        if (vm.Focused?.At != OfflineCase.Start.AddSeconds(213) || vm.History?.Valid != 55)
            throw new InvalidOperationException("选区引用定位错误。");
        await Capture("range-jump");
        vm.ReturnToReport!();
        await Until(() => frame.Content is SessionsPage { IsLoaded: true } && !report.OpeningReport
            && report.CurrentReport == second && report.HasAnalysis);
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        if (Math.Abs(content.VerticalOffset - offset) > 1)
            throw new InvalidOperationException("回到原报告后滚动位置丢失。");
        if (!report.UseQueue)
        {
            var stat = report.Findings.SelectMany(f => f.Evidence).Single(e => e.Label.Contains("P95"));
            stat.Open.Execute(null);
        }
        else report.LocateReport.Execute(null);
        await Until(() => frame.Content is TimelinePage && !vm.Busy && vm.Range == incidentRange);
        await Task.Delay(120);
        if (!report.UseQueue && (vm.CursorLabel != "统计范围起点" || vm.Focused?.At != incidentRange.FromUtc))
            throw new InvalidOperationException("统计引用错误定位到了某个异常点。");
        await vm.SelectSpanAsync(OfflineCase.Start, OfflineCase.Start.AddSeconds(30));
        vm.AnalyzeRange.Execute(null);
        await Until(() => frame.Content is SessionsPage && !report.OpeningReport && report.CoverageText.Contains("31/31"));
        await report.AnalyzeCommand.ExecuteAsync();
        if (!report.HasAnalysis || report.ReportOptions.Count != 3 || report.IncidentRows.Count != 0 ||
            report.Findings.Any(f => f.Title.Contains("4101") || f.Explanation.Contains("4101")))
            throw new InvalidOperationException("范围外事件进入报告或版本数错误。" + report.AnalysisError);
        var third = report.CurrentReport!;
        var picker = (ComboBox)((Page)frame.Content).FindName("Versions");
        foreach (var choice in new[] { primary, second, third })
        {
            picker.SelectedItem = report.ReportOptions.Single(o => o.Revision == choice.Revision);
            await Until(() => report.CurrentReport == choice && report.HasAnalysis && !report.OpeningReport);
        }
        await Capture("range-quiet");
        await report.OpenReportAsync(second);
        if (!report.HasAnalysis || report.CanUseVoice || report.IncidentRows.Count != 1)
            throw new InvalidOperationException("未正确恢复选区证据。");
        report.LocateReport.Execute(null);
        await Until(() => frame.Content is TimelinePage && !vm.Busy && vm.Range == incidentRange);
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        await vm.Locate.ExecuteAsync(vm.Events.Single());
        vm.Pin.Execute(null);
        await vm.SwitchExample.ExecuteAsync(OfflineCase.NoGap);
        await vm.Locate.ExecuteAsync(vm.Events.Single());
        if (!vm.Summary.HasZero || vm.Summary.HasGap || vm.Focused?.Value != 0)
            throw new InvalidOperationException("反例应显示真实零值，不能补造采样缺口。");
        await Capture("zero");
        await vm.Compare.ExecuteAsync();
        if (vm.Comparison?.AnchorAvailable != true) throw new InvalidOperationException("无法对齐同类事件。" + vm.Message);
        await vm.ToggleAlignment.ExecuteAsync();
        if (vm.Comparison is not { ByEvent: true, A.History.Valid: 55, B.History.Valid: 61 })
            throw new InvalidOperationException("事件对齐后的帧数错误。");
        await Capture("comparison-event");
        var comparisonPanel = (RecordingComparisonView)((Page)frame.Content).FindName("CompareView");
        var pairChart = (AIGeekTuner.Controls.HistoryChart)comparisonPanel.FindName("Chart");
        var originalIndex = vm.PointIndex;
        Press(System.Windows.Input.Key.End, pairChart);
        Press(System.Windows.Input.Key.Left, pairChart);
        pairChart.Preview(new(62 + (pairChart.ActualWidth - 76) / 2, 55));
        if (pairChart.Index != 59 || pairChart.HoverIndex != 30 || vm.PointIndex != originalIndex)
            throw new InvalidOperationException("对比游标没有命中两侧共同的事件时刻，或影响了原调查页。");
        await Capture("comparison-probe");
        var common = (ComboBox)comparisonPanel.FindName("PairMetric");
        common.SelectedItem = vm.Comparison.Metrics.Single(m => m.A.Unit == TelemetryUnit.Celsius);
        await Until(() => !vm.Busy && vm.Comparison?.Left.Series.Unit == TelemetryUnit.Celsius);
        if (vm.Comparison is not { ByEvent: true, A.History.Total: 61, B.History.Total: 61 }
            || vm.Comparison.Right.Series.Unit != TelemetryUnit.Celsius || pairChart.Index != -1 || pairChart.HoverIndex != -1)
            throw new InvalidOperationException("切换对比指标丢失了对齐范围或混用了单位。");
        await Capture("comparison-temperature");
        vm.EndComparison.Execute(null);
        vm.ClearPin.Execute(null);
        await vm.SwitchExample.ExecuteAsync(OfflineCase.NoIncident);
        if (vm.Events.Count != 0 || !vm.Summary.HasGap)
            throw new InvalidOperationException("采样缺口不能冒充驱动故障。");
        await Capture("gap-only");
        await vm.CompareExample.ExecuteAsync();
        if (vm.Comparison is not { HasCautions: true, A.History.Valid: 361, B.History.Valid: 355 })
            throw new InvalidOperationException("采集条件差异未提示。");
        await Capture("comparison");
        window.Width = 1024;
        window.Height = 680;
        ((Button)window.FindName("ThemeToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => Appearance.IsDark);
        await Capture("comparison-min");
        vm.EndComparison.Execute(null);
        var synthetic = await Task.Run(DemoDashboard.Create);
        frame.Navigate(new Dashboard { DataContext = synthetic, Tag = AppPage.Dashboard });
        await Until(() => frame.Content is Dashboard { DataContext: DemoDashboard });
        await Capture("overview-min");
        frame.Navigate(new HardwareInfoPage { DataContext = fakeHardware, Tag = AppPage.Hardware });
        await Until(() => frame.Content is HardwareInfoPage && fakeHardware.HasDebugRows);
        await Capture("hardware-min");
        var popup = new DataSourcesDetailWindow(fakeHardware.LastDebugRows, "合成采集", "合成示例")
            { Owner = window, ShowActivated = false };
        popup.Show();
        try
        {
            var search = (TextBox)popup.FindName("Filter");
            var rows = (DataGrid)popup.FindName("RowsGrid");
            search.Text = "gpu.core";
            if (rows.Items.Count != 2) throw new InvalidOperationException("原始指标搜索有误。");
            search.Text = "not-present";
            if (rows.Items.Count != 0) throw new InvalidOperationException("原始指标无结果时仍展示旧数据。");
        }
        finally { popup.Close(); }
        frame.Navigate(new Dashboard { DataContext = synthetic, Tag = AppPage.Dashboard });
        await Until(() => frame.Content is Dashboard { DataContext: DemoDashboard });
        ((Button)window.FindName("ThemeToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !Appearance.IsDark);
        window.Width = 1180;
        window.Height = 760;
        await Capture("overview");
        return new { captures, report.HasAnalysis, report.UseQueue, findings = report.Findings.Count,
            events = report.IncidentRows.Count, reports = report.ReportOptions.Count };
    }

    private sealed class SimulatedHardware : IHardwareDetectionService, IHardwareSensorService, ITelemetryHub
    {
        public Task<HardwareInfo> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HardwareInfo
            {
                CpuName = "合成示例 · 这是用于检查窄窗口下长中文硬件名称换行和焦点裁剪的处理器",
                GpuNames = ["合成显卡 · 屏幕录制与图形处理设备（超长标签用于布局检查，非真实硬件）"],
                MemoryManufacturers = ["合成设备"], OperatingSystemName = "合成示例",
                DetectedAt = OfflineCase.Start
            });
        Task<HardwareSensorSnapshot> IHardwareSensorService.ReadAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("不得读取硬件。");
        public Task<TelemetrySnapshot> ReadAsync(CancellationToken cancellationToken = default)
        {
            var db = new SessionDatabase(Path.Combine(ApplicationDataPaths.Default.RootDirectory, "Timeline"));
            var session = db.Load(OfflineCase.Id)!;
            var snapshot = session.Samples[200];
            var raw = snapshot.Readings.Select(r => new RawTelemetryReading(r.Source, r.SourceMetricId,
                "合成示例", r.Value, r.Unit, r.Device, new SourceDeviceInfo(r.Source, r.Device.Kind, r.Device.DeviceKey,
                    r.Device.DisplayName, 0, []), r.CapturedAtUtc)).ToArray();
            return Task.FromResult(new TelemetrySnapshot(snapshot.CapturedAtUtc, snapshot.Readings, session.LatestSources, raw));
        }
    }

    // 复用真实模板，禁止将正常运行时的硬件清单、设备标识或传感器数据截图。
    private sealed record DemoDashboard(object Hardware, string LastTitle, string Last, string LastDetail, string LastAction)
    {
        public string RecordLabel => "新建录制";
        public string ModelStatus => "离线演示  ·  未连接模型";
        public object? Record => null;
        public object? Replay => null;
        public object? OpenLast => null;

        public static DemoDashboard Create()
        {
            var db = new SessionDatabase(Path.Combine(ApplicationDataPaths.Default.RootDirectory, "Timeline"));
            var record = db.Load(OfflineCase.Id)!;
            var recent = RecentObservation.Read(db, true)!;
            var overview = DashboardSnapshot.Create(TelemetrySnapshot.Empty(default));
            foreach (var sample in record.Samples.Skip(182).Take(61))
                overview = DashboardSnapshot.Create(new(sample.CapturedAtUtc, sample.Readings, record.LatestSources, []), overview, 1000);
            return new(new
            {
                Overview = overview with { Status = "合成示例   ·   仅用于界面检验，非本机实时读数" },
                AutoRefreshSummary = "合成数据    ·    1 秒间隔", RefreshSensorButtonText = "立即刷新",
                HasDataSources = true, HasInventoryError = false, RefreshSensorsCommand = (object?)null,
                DataSources = record.LatestSources.Select(s => new TelemetrySourceStatusViewModel(s)).ToArray(),
                DeviceModel = "合成测试设备", SystemSummary = "Windows  ·  示例环境", UptimeDisplay = "未采集", LastBootDisplay = "",
                DashboardDetailRows = new[] { new { Label = "处理器", Value = "示例处理器" }, new { Label = "显卡", Value = "示例显卡" } }
            }, recent.Title, recent.Details, recent.Quality, "检查曲线");
        }
    }

    internal static async Task Until(Func<bool> predicate)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("页面加载超时。");
            await Task.Delay(50);
        }
    }
}
