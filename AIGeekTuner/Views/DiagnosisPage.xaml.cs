using System.Windows;
using System.Windows.Controls;

namespace AIGeekTuner.Views
{
    public partial class DiagnosisPage : Page
    {
        public DiagnosisPage()
        {
            InitializeComponent();
        }

        private void OnPreviewChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is true && IsLoaded) Behaviors.WorkbenchMotion.Reveal((UIElement)sender, 3);
        }
    }
}
