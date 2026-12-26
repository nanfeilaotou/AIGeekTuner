using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AIGeekTuner.ViewModels;

namespace AIGeekTuner.Views
{
    public partial class SettingsPage : Page
    {
        private bool _syncingProviderKeyBox;
        private AiProviderSettingsViewModel? _providersViewModel;

        public SettingsPage()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                BindProviderKeyBox();
                if (DataContext is SettingsViewModel vm && vm.RefreshDataSourcesCommand.CanExecute(null))
                    vm.RefreshDataSourcesCommand.Execute(null);
            };
            DataContextChanged += (_, _) =>
            {
                if (IsLoaded) BindProviderKeyBox();
            };
            Unloaded += (_, _) =>
            {
                if (_providersViewModel != null)
                {
                    _providersViewModel.ApiKeyInputReset -= ClearProviderApiKeyBox;
                    _providersViewModel.SetApiKeyInput(null);
                    _providersViewModel = null;
                }
                ClearProviderApiKeyBox();
                if (DataContext is SettingsViewModel vm) _ = vm.CommitAutoSaveAsync();
            };
        }

        private void GoToSection(object sender, RoutedEventArgs args)
        {
            if (sender is not RadioButton { Tag: string id } || FindName(id) is not FrameworkElement section) return;
            var target = section.TranslatePoint(new Point(), Sections).Y;
            ((RadioButton)sender).IsChecked = true;
            SettingsScroll.ScrollToVerticalOffset(Math.Max(0, target - 1));
            // 导航锚点按几何位置跟踪。这里只淡入，不能移动测量目标。
            Behaviors.WorkbenchMotion.Reveal(section, 0);
        }

        private void SectionScrolled(object sender, ScrollChangedEventArgs args)
        {
            if (args.OriginalSource != SettingsScroll || !IsLoaded) return;
            var buttons = Anchors.Children.OfType<RadioButton>().ToArray();
            var last = SettingsScroll.ScrollableHeight > 0 &&
                SettingsScroll.VerticalOffset >= SettingsScroll.ScrollableHeight - 1;
            var visible = last ? buttons.Last() : buttons.LastOrDefault(item =>
                item.Tag is string name && FindName(name) is FrameworkElement section &&
                section.TranslatePoint(new Point(), Sections).Y <= SettingsScroll.VerticalOffset + 3);
            if (visible != null) visible.IsChecked = true;
        }

        // V2-M5.1A：Provider API Key 输入框的生命周期。
        // 明文只在 PasswordBox 与 VM 瞬时字段之间单向流动；
        // VM 要求清空（切换/保存/清除后）时通过事件回清控件，绝不回显已存密钥。
        private void BindProviderKeyBox()
        {
            if (_providersViewModel is not null)
            {
                _providersViewModel.ApiKeyInputReset -= ClearProviderApiKeyBox;
            }

            _providersViewModel = (DataContext as SettingsViewModel)?.Providers;
            if (_providersViewModel is not null)
            {
                _providersViewModel.ApiKeyInputReset += ClearProviderApiKeyBox;
            }
        }

        private void ClearProviderApiKeyBox()
        {
            _syncingProviderKeyBox = true;
            try
            {
                ProviderApiKeyBox.Clear();
            }
            finally
            {
                _syncingProviderKeyBox = false;
            }
        }

        private void ProviderApiKey_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_syncingProviderKeyBox)
            {
                return;
            }

            (DataContext as SettingsViewModel)?.Providers?.SetApiKeyInput(ProviderApiKeyBox.Password);
        }

        private void ProviderBeginKeyUpdate_Click(object sender, RoutedEventArgs e)
        {
            ClearProviderApiKeyBox();
            ProviderApiKeyBox.Focus();
        }

        // V2-M5.1A.1：“＋ 添加 Provider”紧凑菜单入口（预设选项见菜单项，命令在 ViewModel）。
        private void AddProviderButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                button.ContextMenu.PlacementTarget = button;
                button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                button.ContextMenu.IsOpen = true;
            }
        }

        // M5.2G：文本/数字草稿在失焦时立即尝试提交（合法 → 自动保存；
        // 非法 → 保持草稿与错误状态，不覆盖最后有效值）。
        private void SettingsInput_LostKeyboardFocus(
            object sender, KeyboardFocusChangedEventArgs e)
        {
            if (e.OldFocus is TextBox)
            {
                _ = (DataContext as SettingsViewModel)?.CommitAutoSaveAsync();
            }
        }

        private void SettingsInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && e.OriginalSource is TextBox)
            {
                _ = (DataContext as SettingsViewModel)?.CommitAutoSaveAsync();
            }
        }
    }
}
