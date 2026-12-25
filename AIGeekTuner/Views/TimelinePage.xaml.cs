using System.Windows;
using System.Windows.Controls;
using AIGeekTuner.ViewModels;

namespace AIGeekTuner.Views;

public partial class TimelinePage : Page
{
    internal TimelineTarget? Requested { get; set; }
    internal bool StartWithDemo { get; set; }

    public TimelinePage()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Chart.Height = Math.Clamp(ActualHeight - 490, 140, 330);
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (DataContext is not TimelineViewModel vm) return;
        if (Requested is { } target)
        {
            Requested = null;
            await vm.OpenTargetAsync(target);
        }
        else if (StartWithDemo)
        {
            StartWithDemo = false;
            await vm.Demo.ExecuteAsync();
        }
        else await vm.RefreshAsync();
        if (vm.Selected != null) SessionList.ScrollIntoView(vm.Selected);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) =>
        (DataContext as TimelineViewModel)?.Deactivate();
}
