using System.Windows.Controls;
using AIGeekTuner.Views.Behaviors;

namespace AIGeekTuner.Views;

public partial class RecordingComparisonView : UserControl
{
    public RecordingComparisonView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            Chart.Index = -1;
            WorkbenchMotion.Reveal(this);
            Chart.Focus();
        };
    }
}
