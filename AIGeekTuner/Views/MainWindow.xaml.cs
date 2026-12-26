using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AIGeekTuner.Views.Behaviors;
using AIGeekTuner.Configuration;
using AIGeekTuner.Models;
using AIGeekTuner.Services.AI;
using AIGeekTuner.Services.AI.Providers;
using AIGeekTuner.Services.AI.Providers.Configuration;
using AIGeekTuner.Services.AI.Providers.Credentials;
using AIGeekTuner.Services.AI.Providers.Runtime;
using AIGeekTuner.Services.AI.Providers.Transport;
using AIGeekTuner.Services.Diagnosis;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Dialogs;
using AIGeekTuner.Services.Files;
using AIGeekTuner.Services.Hardware;
using AIGeekTuner.Services.Hardware.Inventory;
using AIGeekTuner.Services.History;
using AIGeekTuner.Services.Incidents;
using AIGeekTuner.Services.Navigation;
using AIGeekTuner.Services.Safety;
using AIGeekTuner.Services.Context;
using AIGeekTuner.Services.Knowledge;
using AIGeekTuner.Services.Settings;
using AIGeekTuner.Services.Reports;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Voice;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views;

namespace AIGeekTuner
{
    public partial class MainWindow : Window
    {
        private readonly HttpClient _httpClient;
        private readonly HttpClient _voiceHttpClient;
        private readonly FrameNavigationService _navigationService;
        private readonly IFilePickerService _filePickerService;
        private readonly IFileReaderService _fileReaderService;
        private readonly IConfirmationDialogService _confirmationDialogService;
        private readonly IReportExportService _reportExportService;
        private readonly IHardwareDetectionService _hardwareDetectionService;
        private readonly IHardwareSensorService _hardwareSensorService;
        private readonly ITelemetryHub _telemetryHub;
        private readonly ITelemetryRecordingService _recordingService;
        private readonly SessionsViewModel _sessionsViewModel;
        private readonly QueueAnalysisService? _queueService;
        private readonly TimelineViewModel _timeline;
        private readonly SessionArchive _archive;
        private readonly LiveTelemetryCoordinator _liveTelemetryCoordinator;
        private readonly IDiagnosisService _diagnosisService;
        private readonly IDiagnosisHistoryService _diagnosisHistoryService;
        private readonly ISystemContextCollector _systemContextCollector;
        private readonly IDiagnosticKnowledgeService _knowledgeService;
        private readonly IApplicationSettingsService _applicationSettingsService;
        private readonly ILocalDataDirectoryService _localDataDirectoryService;
        private readonly IOllamaConnectionService _connectionService;
        private readonly HardwareInfoViewModel _hardwareInfoViewModel;
        private readonly LatestDiagnosisState _latestDiagnosisState;
        private readonly SettingsViewModel _settingsViewModel;
        private readonly AiProviderSettingsViewModel _aiProviderSettingsViewModel;
        private readonly double _normalWidth;
        private readonly double _normalHeight;
        private WindowChromeHitTestRouter? _windowChromeHitTestRouter;

        /// <summary>运行时配置中心；设置页保存后整体换入新快照。</summary>
        internal DiagnosticConfigurationStore ConfigurationStore { get; }

        /// <summary>
        /// V2-M4.5A：静态硬件 Inventory 数据底座（不依赖 AIDA64/HWiNFO/LHM）。
        /// Dashboard 与 Hardware 详情页共享同一份 startup snapshot。
        /// </summary>
        internal IHardwareInventoryService HardwareInventory { get; }

        public MainWindow()
        {
            StartupBreadcrumbLogger.Write("MAINWINDOW_CTOR_BEGIN");
            InitializeComponent();
            // 等 WPF 完成新 DPI 布局后再按当前工作区计算原生框架补偿。
            DpiChanged += (_, _) => Dispatcher.InvokeAsync(() =>
            {
                if (IsLoaded) UpdateMaximizedFrameMargin();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
            StartupBreadcrumbLogger.Write("INITIALIZE_COMPONENT_DONE");
            _normalWidth = Width;
            _normalHeight = Height;
            UpdateCaptionGlyphs();
            SetThemeLabel();

            var applicationDataPaths = ApplicationDataPaths.Default;
            _httpClient = ProviderHttpClient.Create();
            var inventoryService = new HardwareInventoryService(
                new WmiInventorySource(),
                new DxgiAdapterSource(),
                new CoreAudioEndpointSource(),
                new GdiDisplayModeSource(),
                new WindowsNetworkAdapterSource());
            HardwareInventory = inventoryService;
            // 尽早启动唯一一次 static inventory collection；ViewModel 后续复用
            // 同一 in-flight task，不与 telemetry provider 建立依赖。
            _ = inventoryService.CollectAsync();
            var fileDialogs = new OpenFileDialogService();
            _filePickerService = fileDialogs;
            _fileReaderService = new FileReaderService();
            _confirmationDialogService = new MessageBoxConfirmationDialogService();
            _reportExportService = new MarkdownReportExportService(
                applicationDataPaths);
            _hardwareDetectionService = new WmiHardwareDetectionService();
            _hardwareSensorService = new LibreHardwareMonitorSensorService();

            // V2-M1 统一遥测层：固定优先级 HWiNFO → AIDA64 → LibreHardwareMonitor。
            _telemetryHub = TelemetryHub.CreateDefault();

            // V2-M2：Recorder 单实例服务——生命周期独立于页面（§33）。
            var sessionStore = _archive = new SessionArchive(applicationDataPaths);
            _recordingService = new TelemetryRecordingService(_telemetryHub, sessionStore);
            var liveTelemetry = new LiveTelemetryCoordinator(_telemetryHub, _recordingService);

            _hardwareInfoViewModel = new HardwareInfoViewModel(
                _hardwareDetectionService,
                _hardwareSensorService,
                _telemetryHub,
                liveTelemetry,
                HardwareInventory);
            _latestDiagnosisState = new LatestDiagnosisState();
            _diagnosisHistoryService = new LocalDiagnosisHistoryService(
                applicationDataPaths);
            _systemContextCollector = new SystemContextCollector();
            _knowledgeService = new DiagnosticKnowledgeService();
            _applicationSettingsService = new JsonApplicationSettingsService(
                applicationDataPaths);
            _localDataDirectoryService = new LocalDataDirectoryService(
                applicationDataPaths);

            // 运行时配置中心：设置页保存后 Replace 新快照，
            // 下一次诊断立即生效；进行中的诊断持有旧快照不受影响。
            ConfigurationStore = CreateConfigurationStore(_applicationSettingsService.Current);

            // V2-M3.2：硬件页实时刷新由用户设置驱动（默认开）；窗口关闭时停止。
            var startupSettings = _applicationSettingsService.Current;
            if (startupSettings.HardwareAutoRefresh)
            {
                StartupBreadcrumbLogger.Write("FIRST_TELEMETRY_BEGIN");
                liveTelemetry.Start(startupSettings.HardwareRefreshIntervalMs);
            }
            else _hardwareInfoViewModel.RefreshPaused();

            _connectionService = new OllamaConnectionService(_httpClient);

            // V2-M5.1：Provider Foundation 服务栈；Diagnosis / Session AI 通过统一 runtime
            // 使用当前激活的 Provider，设置页复用同一份 profile/credential store。
            // 凭据“是否存在”通过委托暴露给 ViewModel，明文不进入 UI 层。
            var providerCredentialStore = new WindowsDpapiCredentialStore(
                applicationDataPaths.AiCredentialsFilePath);
            var aiProviderStore = new AiProviderProfileStore(
                applicationDataPaths.AiProvidersFilePath,
                new OllamaOptions
                {
                    BaseUrl = _applicationSettingsService.Current.OllamaBaseUrl,
                    ModelName = _applicationSettingsService.Current.OllamaModelName
                });
            var aiProviderManager = new AiProviderManager(
                aiProviderStore,
                providerCredentialStore,
                new OpenAiCompatibleClient(_httpClient),
                new OllamaNativeClient(_httpClient));

            // V2-M5.1B：统一 AI Runtime Routing（Gate D/F）。
            // “当前使用”的已保存 Provider 决定 Diagnosis / SessionAnalysis 的真实传输；
            // 快照在每次 AI 请求开始时捕获一次，请求期间 Provider/模型/超时如何变化都互不影响。
            var runtimeSnapshotSource = new AiRuntimeSnapshotSource(
                aiProviderStore,
                providerCredentialStore);
            var chatTransportDispatcher = new AiChatTransportDispatcher(
                new OllamaNativeChatTransport(_httpClient),
                new OpenAiCompatibleChatTransport(_httpClient));
            var aiChatRuntime = new AiChatRuntime(
                runtimeSnapshotSource,
                chatTransportDispatcher,
                _connectionService);
            var aiProviderSettingsViewModel = new AiProviderSettingsViewModel(
                aiProviderManager,
                _confirmationDialogService,
                async providerId => await providerCredentialStore.LoadAsync(providerId) is not null);
            _aiProviderSettingsViewModel = aiProviderSettingsViewModel;

            _liveTelemetryCoordinator = liveTelemetry;
            // V2-M3：Session AI（复用现有 HttpClient 与配置快照原则）+ GPT-SoVITS。
            // 注意：须在 ConfigurationStore/_applicationSettingsService 赋值之后创建，
            // 否则可空流分析（CS8602）会认为 lambda 捕获了未初始化的只读属性。
            // V2-M5.1B：分析请求走 provider-aware transport；超时取当前全局设置快照（Gate O）。
            var analysisChatClient = new OllamaChatClient(
                _httpClient,
                () => ConfigurationStore.Snapshot().Ollama,
                chatTransportDispatcher);
            var analysisService = new OllamaSessionAnalysisService(
                analysisChatClient,
                new SessionAnalysisPromptBuilder(),
                modelNameProvider: () => ConfigurationStore.Snapshot().Ollama.ModelName,
                runtimeProvider: async () => await runtimeSnapshotSource.TryCaptureAsync(
                    ConfigurationStore.Snapshot().Ollama.TimeoutSeconds));
            var analysisStore = new SessionAnalysisStore(applicationDataPaths.SessionsDirectory, sessionStore);
            var safetyService = new SafetyGuardService();

            // V2-M4.2：Windows Incident correlation（录制结束后的独立证据采集阶段）。
            // 只读查询本机 System/Application 事件日志；失败由 SessionsViewModel 隔离，
            // 绝不影响已完成的 Telemetry Session。
            ISessionIncidentStore incidentStore = sessionStore;
            var incidentCorrelation = new SessionIncidentCorrelationService(
                new WindowsEventLogIncidentSource(new WindowsEventRecordReader()),
                incidentStore);
            var sessionExportService = new SessionExportService(
                sessionStore,
                analysisStore,
                incidentStore);
            _settingsViewModel = new SettingsViewModel(
                _applicationSettingsService,
                ConfigurationStore,
                _localDataDirectoryService,
                _telemetryHub,
                aiProviderSettingsViewModel,
                fileDialogs,
                new ApplicationSettingsPortabilityService(
                    _applicationSettingsService,
                    applicationDataPaths.SettingsFilePath),
                new AiProviderConfigurationPortabilityService(
                    aiProviderStore,
                    providerCredentialStore,
                    applicationDataPaths.AiProvidersFilePath),
                _confirmationDialogService, liveTelemetry);
            _settingsViewModel.SettingsApplied += ApplyRefreshSettings;
            _voiceHttpClient = ProviderHttpClient.Create(GptSoVitsVoiceSynthesisService.MaxResponseBytes);
            var voiceService = new GptSoVitsVoiceSynthesisService(_voiceHttpClient);
            var wavPlayback = new SoundPlayerWavPlaybackService();
            Func<VoiceConfiguration> voiceSnapshot = () =>
            {
                var voice = _applicationSettingsService.Current.Voice;
                return new VoiceConfiguration(
                    voice.Endpoint,
                    voice.ReferenceAudioPath,
                    voice.PromptText,
                    voice.PromptLang,
                    "zh",
                    voice.SpeedFactor,
                    string.IsNullOrWhiteSpace(voice.GptModelPath) ? null : voice.GptModelPath,
                    string.IsNullOrWhiteSpace(voice.SovitsModelPath) ? null : voice.SovitsModelPath);
            };

            _queueService = QueueAnalysisService.FromLaunch();
            _sessionsViewModel = new SessionsViewModel(
                _recordingService,
                sessionStore,
                _applicationSettingsService,
                analysisService,
                analysisStore,
                voiceService,
                wavPlayback,
                voiceSnapshot,
                incidentCorrelation,
                incidentStore,
                sessionExportService,
                fileDialogs,
                safetyService, _queueService);

            // V2-M5.1B.2：诊断请求经 AiChatRuntime 走当前 Provider；
            // PromptBuilder / Parser / grounding repair / SafetyGuard 各司其职。
            _diagnosisService = new DiagnosisService(
                aiChatRuntime,
                new DiagnosisPromptBuilder(() => ConfigurationStore.Snapshot().Input),
                safetyService);

            _navigationService = new FrameNavigationService(MainFrame, CreatePage);
            _timeline = new TimelineViewModel(sessionStore, _confirmationDialogService,
                id => _navigationService.NavigateTo(AppPage.Sessions, id))
            {
                ShowSelection = request => _navigationService.NavigateTo(AppPage.Sessions, request),
                ReturnToReport = _navigationService.GoBack
            };
            _sessionsViewModel.ShowEvidence = target => _navigationService.NavigateTo(AppPage.Timeline, target);
            _sessionsViewModel.CurrentProvider = () => string.IsNullOrWhiteSpace(_aiProviderSettingsViewModel.ActiveOrigin)
                ? _aiProviderSettingsViewModel.ActiveProviderDisplay : _aiProviderSettingsViewModel.ActiveOrigin;
            var mainWindowViewModel = new MainWindowViewModel(_navigationService, _hardwareInfoViewModel);
            DataContext = mainWindowViewModel;
            _navigationService.CurrentPageChanged += _ =>
            {
                if (!IsLoaded) return;
                PositionIndicator();
                WorkbenchMotion.Reveal(MainFrame);
            };
            // Route startup through the same command path as sidebar navigation so
            // CurrentPageName/CurrentPageDisplayName are initialized for the caption.
            if (ApplicationDataPaths.IsDemoLaunch)
                _navigationService.NavigateTo(AppPage.Timeline, true);
            else
                mainWindowViewModel.ShowDashboardCommand.Execute(null);
            StartupBreadcrumbLogger.Write("DASHBOARD_NAVIGATED");
            StartupBreadcrumbLogger.Write("MAINWINDOW_CTOR_END");
        }

        private void SetThemeLabel() =>
            ThemeToggle.Content = Themes.Appearance.IsDark ? "切换到浅色主题" : "切换到深色主题";

        private async void ThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            ThemeToggle.IsEnabled = false;
            try { await Themes.Appearance.ToggleAsync(); }
            finally { SetThemeLabel(); ThemeToggle.IsEnabled = true; }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) =>
            WindowChromeController.Minimize(this);

        private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
            WindowChromeController.ToggleMaximize(this);

        private void CloseButton_Click(object sender, RoutedEventArgs e) =>
            WindowChromeController.Close(this);

        private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.Handled
                || e.ChangedButton != MouseButton.Left
                || e.OriginalSource is not DependencyObject source
                || !WindowDragHitTest.IsDraggableFrom(source, this))
            {
                return;
            }

            if (WindowChromeHitTestRouter.BeginNativeWindowMove(this))
            {
                e.Handled = true;
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            StartupBreadcrumbLogger.Write("SOURCE_INITIALIZED");
            // DWM is optional: unsupported Windows versions and remote sessions
            // safely remain square without affecting startup.
            WindowCornerController.TryApplyRoundedCorners(this);
            base.OnSourceInitialized(e);
            // M5.2D.3：最小化能力由 WPF（ResizeMode=CanResize）从 HWND 创建起
            // 自持；禁止在 HWND 创建后手工补 style bits——那是与
            // WindowChromeWorker system-menu 状态失配的根源。
            _windowChromeHitTestRouter = new WindowChromeHitTestRouter(this, NavigationItems);
            StartupBreadcrumbLogger.Write(
                _windowChromeHitTestRouter.IsAttached
                    ? "WINDOW_NATIVE_ROUTER_READY"
                    : "WINDOW_NATIVE_ROUTER_FAILED");
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            PositionIndicator();
            StartupBreadcrumbLogger.Write("LOADED");
        }

        private void PositionIndicator()
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var button = NavigationItems.Children.OfType<Button>()
                .FirstOrDefault(item => item.Tag as string == vm.CurrentPageName);
            if (button == null || button.ActualHeight == 0) return;
            var center = button.TranslatePoint(new Point(0, button.ActualHeight / 2), NavigationItems);
            WorkbenchMotion.Move((System.Windows.Media.TranslateTransform)RailMarker.RenderTransform,
                center.Y - RailMarker.Height / 2, RailMarker.Opacity == 0);
            RailMarker.Opacity = 1;
        }

        private void Window_ContentRendered(object? sender, EventArgs e)
        {
            StartupBreadcrumbLogger.Write("CONTENT_RENDERED");
            StartupBreadcrumbLogger.Write("READY");
        }


        private void Window_StateChanged(object? sender, EventArgs e)
        {
            if (WindowState == WindowState.Normal
                && _normalWidth > 0
                && _normalHeight > 0)
            {
                Width = _normalWidth;
                Height = _normalHeight;
            }

            // M5.2D：SingleBorderWindow 最大化时窗口 rect 被系统外扩一个隐藏
            // frame；按实测 frame 宽度把根布局推回工作区，Normal 恢复零边距。
            UpdateMaximizedFrameMargin();
            UpdateCaptionGlyphs();
        }

        private void UpdateMaximizedFrameMargin()
        {
            if (Content is not Grid root)
            {
                return;
            }

            if (WindowState == WindowState.Maximized
                && WindowMaximizeWorkArea.TryGetMaximizedFrameMargin(
                    new System.Windows.Interop.WindowInteropHelper(this).Handle,
                    out var margin))
            {
                root.Margin = margin;
            }
            else
            {
                root.Margin = default(System.Windows.Thickness);
            }
        }

        private void UpdateCaptionGlyphs()
        {
            if (MaximizeGlyph is null || RestoreGlyph is null)
            {
                return;
            }

            var maximized = WindowChromeController.IsMaximized(WindowState);
            MaximizeGlyph.Visibility = maximized
                ? Visibility.Collapsed
                : Visibility.Visible;
            RestoreGlyph.Visibility = maximized
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private static DiagnosticConfigurationStore CreateConfigurationStore(
            ApplicationSettings settings)
        {
            return new DiagnosticConfigurationStore(
                new DiagnosticConfiguration(
                    new OllamaOptions
                    {
                        BaseUrl = settings.OllamaBaseUrl,
                        ModelName = settings.OllamaModelName,
                        TimeoutSeconds = settings.OllamaTimeoutSeconds,
                        UseJsonFormat = settings.UseJsonFormat
                    },
                    new DiagnosisInputOptions
                    {
                        MaxFaultLogCharacters = settings.MaxFaultLogCharacters
                    }));
        }

        private async void ApplyRefreshSettings(ApplicationSettings settings)
        {
            if (_liveTelemetryCoordinator.IsRunning == settings.HardwareAutoRefresh &&
                (!settings.HardwareAutoRefresh || _liveTelemetryCoordinator.IntervalMs == settings.HardwareRefreshIntervalMs))
                return;
            try
            {
                await _liveTelemetryCoordinator.StopAsync();
                if (!IsLoaded || !ReferenceEquals(_applicationSettingsService.Current, settings)) return;
                if (settings.HardwareAutoRefresh)
                    _liveTelemetryCoordinator.Start(settings.HardwareRefreshIntervalMs);
                else
                    _hardwareInfoViewModel.RefreshPaused();
            }
            catch (Exception error)
            {
                ExceptionLogWriter.Write(error, "Telemetry/refresh settings");
            }
        }

        private bool _closing;
        private bool _readyToClose;

        protected override async void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel || _readyToClose) return;
            if (_closing) { e.Cancel = true; return; }

            var settings = _settingsViewModel.CommitAutoSaveAsync();
            if (!_recordingService.IsRecording && !_sessionsViewModel.IsFinalizing && settings.IsCompletedSuccessfully)
                return;

            e.Cancel = true;
            _closing = true;
            IsEnabled = false;
            _sessionsViewModel.OnPageExited();
            _settingsViewModel.SettingsApplied -= ApplyRefreshSettings;
            // 等本轮 Closing 返回后再关闭，避免嵌套 Close 和同步阻塞 Dispatcher。
            await System.Windows.Threading.Dispatcher.Yield();
            try
            {
                var finishing = Task.WhenAll(settings, _liveTelemetryCoordinator.StopAsync(),
                    _sessionsViewModel.FinishForShutdownAsync());
                await finishing.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception error)
            {
                ExceptionLogWriter.Write(error, "Recorder shutdown finalize");
            }
            _readyToClose = true;
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            _windowChromeHitTestRouter?.Dispose();
            _windowChromeHitTestRouter = null;
            _settingsViewModel.SettingsApplied -= ApplyRefreshSettings;
            _hardwareInfoViewModel.Dispose();
            _liveTelemetryCoordinator.Dispose();
            _sessionsViewModel.OnPageExited();
            _queueService?.Dispose();
            _voiceHttpClient.Dispose();
            _httpClient.Dispose();
            base.OnClosed(e);
        }

        private Page CreatePage(AppPage page, object? parameter)
        {
            return page switch
            {
                AppPage.Dashboard => new Dashboard
                {
                    DataContext = new DashboardViewModel(_hardwareInfoViewModel, _archive, _sessionsViewModel,
                        _navigationService, _aiProviderSettingsViewModel.ActiveProviderDisplay)
                },
                AppPage.Hardware => new HardwareInfoPage
                {
                    DataContext = _hardwareInfoViewModel
                },
                AppPage.Diagnosis => new DiagnosisPage
                {
                    DataContext = new DiagnosisViewModel(
                        _navigationService,
                        _filePickerService,
                        _fileReaderService,
                        _hardwareDetectionService,
                        _diagnosisService,
                        _diagnosisHistoryService,
                        _systemContextCollector,
                        _knowledgeService,
                        _applicationSettingsService,
                        ConfigurationStore,
                        _latestDiagnosisState,
                        _aiProviderSettingsViewModel)
                },
                AppPage.Result => new ResultPage
                {
                    DataContext = new ResultViewModel(
                        _navigationService,
                        _reportExportService,
                        parameter as DiagnosisOutcome ?? _latestDiagnosisState.Outcome)
                },
                AppPage.History => new DiagnosisHistoryPage
                {
                    DataContext = new DiagnosisHistoryViewModel(
                        _navigationService,
                        _diagnosisHistoryService,
                        _confirmationDialogService,
                        _reportExportService,
                        _latestDiagnosisState)
                },
                AppPage.Timeline => new TimelinePage
                {
                    DataContext = _timeline, StartWithDemo = parameter is true, Requested = parameter as TimelineTarget
                },
                AppPage.Sessions => new SessionsPage
                {
                    DataContext = _sessionsViewModel, RequestedId = parameter as string,
                    RequestedReport = parameter as ReportRequest
                },
                AppPage.Settings => new SettingsPage
                {
                    DataContext = _settingsViewModel
                },
                _ => throw new ArgumentOutOfRangeException(nameof(page), page, null)
            };
        }
    }
}
