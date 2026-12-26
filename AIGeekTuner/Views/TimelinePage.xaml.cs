using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.ViewModels;
using AIGeekTuner.Views.Behaviors;

namespace AIGeekTuner.Views;

public partial class TimelinePage : Page
{
    internal TimelineTarget? Requested { get; set; }
    internal bool StartWithDemo { get; set; }

    public TimelinePage() => InitializeComponent();

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (DataContext is not TimelineViewModel vm) return;
        var target = Requested;
        var initialFocus = Keyboard.FocusedElement;
        if (target != null)
        {
            Requested = null;
            ReturnToReport.Visibility = target.FromReport ? Visibility.Visible : Visibility.Collapsed;
            await vm.OpenTargetAsync(target);
        }
        else if (StartWithDemo)
        {
            StartWithDemo = false;
            var id = DemoLauncher.Requested;
            await vm.SwitchExample.ExecuteAsync(id == DemoLauncher.Compare ? OfflineCase.Id : id);
            if (id == DemoLauncher.Compare && IsLoaded) await vm.CompareExample.ExecuteAsync();
        }
        else await vm.RefreshAsync();
        if (!IsLoaded || vm.Busy) return;
        if (vm.Selected != null) SessionList.ScrollIntoView(vm.Selected);
        if (target == null || vm.HasMessage) return;
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (IsLoaded && vm.Selected?.Entry.Id == target.Id)
        {
            // 查询过程中用户可能已切换应用或开始操作其他控件。
            if (Window.GetWindow(this)?.IsActive == true && (Keyboard.FocusedElement == initialFocus || Keyboard.FocusedElement == null))
                Chart.Focus();
            Chart.HighlightEvidence(target.At != null);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) =>
        (DataContext as TimelineViewModel)?.Deactivate();

    private void GoBack(object sender, RoutedEventArgs args) =>
        (DataContext as TimelineViewModel)?.ReturnToReport?.Invoke();

    private void ToggleLibrary(object sender, RoutedEventArgs args)
    {
        if (Library.IsVisible) { CloseLibrary(); return; }
        Workspace.IsEnabled = false;
        Library.Visibility = Visibility.Visible;
        DateError.Visibility = Visibility.Collapsed;
        WorkbenchMotion.Reveal(Shelf);
        if (Window.GetWindow(this)?.IsActive == true) SearchBox.Focus();
        if (DataContext is TimelineViewModel vm) _ = vm.OpenLibraryAsync();
    }

    private void CloseLibrary()
    {
        Library.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
        if (Window.GetWindow(this)?.IsActive != true) return;
        if (Chart.IsVisible) Chart.Focus();
        else LibraryButton.Focus();
    }

    private void InvalidDate(object sender, DatePickerDateValidationErrorEventArgs args)
    {
        args.ThrowException = false;
        DateError.Visibility = Visibility.Visible;
    }

    private void ClearDateError(object sender, SelectionChangedEventArgs args)
    {
        if (DateError != null) DateError.Visibility = Visibility.Collapsed;
    }

    private void SwitchSample(object sender, RoutedEventArgs args)
    {
        if (DataContext is not TimelineViewModel vm) return;
        var id = ((Button)sender).Tag switch
        {
            "Full" => OfflineCase.NoGap,
            "Sensor" => OfflineCase.NoIncident,
            _ => OfflineCase.Id
        };
        CloseLibrary();
        vm.SwitchExample.Execute(id);
    }

    private void OpenSelected(object sender, MouseButtonEventArgs args)
    {
        if (SessionList.SelectedItem != null) CloseLibrary();
    }

    private void OpenComparison(object sender, RoutedEventArgs args)
    {
        CloseLibrary();
        (DataContext as TimelineViewModel)?.CompareExample.Execute(null);
    }

    private void ListKeys(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || SessionList.SelectedItem == null) return;
        args.Handled = true;
        CloseLibrary();
    }

    private void OnShortcut(object sender, KeyEventArgs args)
    {
        if (DataContext is TimelineViewModel { IsComparing: true } vm)
        {
            if (args.Key == Key.Escape) { args.Handled = true; vm.EndComparison.Execute(null); Chart.Focus(); }
            return;
        }
        if (args.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled = true;
            ToggleLibrary(this, args);
        }
        else if (args.Key == Key.Escape && Library.IsVisible)
        {
            args.Handled = true;
            CloseLibrary();
        }
    }
}
