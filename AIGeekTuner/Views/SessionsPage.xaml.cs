using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Services.Storage.Timeline;

namespace AIGeekTuner.Views
{
    public partial class SessionsPage : Page
    {
        private readonly DispatcherTimer _uiTimer;

        internal string? RequestedId { get; set; }
        internal ReportRequest? RequestedReport { get; set; }
        private ReportRequest? _returnTo;
        private double _returnOffset;

        private void RevealStage(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is true && IsLoaded) Behaviors.WorkbenchMotion.Reveal((UIElement)sender, 3);
        }

        public SessionsPage()
        {
            InitializeComponent();

            // UI 定时器只做“读取最新状态”这一件事（§45），采样在服务内部完成。
            _uiTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _uiTimer.Tick += (_, _) =>
            {
                if (DataContext is SessionsViewModel viewModel && viewModel.IsRecording)
                {
                    viewModel.RefreshLive();
                }
            };
            Loaded += async (_, _) =>
            {
                _uiTimer.Start();
                AttachConfirmation(DataContext as SessionsViewModel);
                // V2-M4.5E Gate H：每次回到 Sessions 页应用入口规则
                //（录制中 → Record 视图；未录制 → 保留最近模式）。ViewModel 单例，
                // 页面实例可被重建，入口规则必须挂在页面上而不是构造器里。
                if (DataContext is SessionsViewModel enteredViewModel)
                {
                    enteredViewModel.OnPageEntered();
                    if (_returnTo is { } previous)
                    {
                        _returnTo = null;
                        await enteredViewModel.OpenReportAsync(previous);
                        await Dispatcher.Yield(DispatcherPriority.Loaded);
                        if (IsLoaded && enteredViewModel.CurrentReport == previous)
                            ContentScroll.ScrollToVerticalOffset(_returnOffset);
                    }
                    else if (RequestedReport is { } request)
                    {
                        RequestedReport = null;
                        await enteredViewModel.OpenReportAsync(request);
                        if (IsLoaded) ContentScroll.ScrollToTop();
                    }
                    else if (RequestedId is { } id)
                    {
                        RequestedId = null;
                        await enteredViewModel.OpenArchivedAsync(id);
                        if (IsLoaded) ContentScroll.ScrollToTop();
                    }
                }
            };
            Unloaded += (_, _) =>
            {
                _uiTimer.Stop();
                if (DataContext is SessionsViewModel viewModel)
                {
                    _returnTo = viewModel.IsDetailMode && !viewModel.OpeningReport ? viewModel.CurrentReport : null;
                    _returnOffset = ContentScroll.VerticalOffset;
                    DetachConfirmation(viewModel);
                    viewModel.OnPageExited();
                }
            };
            DataContextChanged += (_, args) =>
            {
                if (args.OldValue is SessionsViewModel previous) DetachConfirmation(previous);
                if (IsLoaded) AttachConfirmation(args.NewValue as SessionsViewModel);
            };
        }

        private void AttachConfirmation(SessionsViewModel? viewModel)
        {
            if (viewModel is null)
            {
                return;
            }

            viewModel.ConfirmDelete = ConfirmDelete;
        }

        private void DetachConfirmation(SessionsViewModel vm)
        {
            if (vm.ConfirmDelete == ConfirmDelete) vm.ConfirmDelete = null;
        }

        private bool ConfirmDelete(string id) =>
            MessageBox.Show(
                Window.GetWindow(this),
                "确定删除该录制会话？此操作不可恢复。",
                "AI-GeekTuner",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning) == MessageBoxResult.OK;
    }
}
