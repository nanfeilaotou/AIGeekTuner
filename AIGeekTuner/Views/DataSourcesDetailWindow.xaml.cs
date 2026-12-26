using System.Windows;
using System.Windows.Controls;
using AIGeekTuner.ViewModels;

namespace AIGeekTuner.Views
{
    /// <summary>
    /// 当前窗口绑定打开时的快照，筛选不会发起新的采集。
    /// </summary>
    public partial class DataSourcesDetailWindow : Window
    {
        private readonly IReadOnlyList<TelemetryDebugRow> _rows;

        public DataSourcesDetailWindow(
            IReadOnlyList<TelemetryDebugRow> rows,
            string versions,
            string capturedAt)
        {
            _rows = rows;
            InitializeComponent();
            Title = $"数据源详情 · {capturedAt}";
            VersionsText.Text = string.IsNullOrWhiteSpace(versions)
                ? "来源版本：不可用"
                : "来源版本：" + versions;
            ShowRows();
        }

        private void OnFilter(object sender, TextChangedEventArgs e) => ShowRows();
        private void ShowRows()
        {
            if (RowsGrid == null) return;
            var text = Filter.Text.Trim();
            bool Hit(string? value) => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
            var result = text.Length == 0 ? _rows :
                _rows.Where(r => Hit(r.Source) || Hit(r.NativeLabel) || Hit(r.CanonicalMetric)
                    || Hit(r.NativeId) || Hit(r.CanonicalDevice) || Hit(r.NativeDeviceId)).ToArray();
            RowsGrid.ItemsSource = result;
            Total.Text = $"{result.Count} / {_rows.Count} 项";
        }

        private void OnShortcut(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); }
            if (e.Key == System.Windows.Input.Key.F &&
                System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
            {
                Filter.Focus();
                Filter.SelectAll();
                e.Handled = true;
            }
        }
    }
}
