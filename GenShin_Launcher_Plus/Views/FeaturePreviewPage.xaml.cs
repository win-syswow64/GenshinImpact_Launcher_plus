using System.Windows.Controls;
using System.Windows.Input;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

/// <summary>
/// Renders the UI mock for a planned feature. The page is deliberately inert:
/// it holds no service references, and controls shown here are disabled until the
/// feature is implemented and the preview is replaced by a real page.
/// </summary>
public partial class FeaturePreviewPage : UserControl
{
    public string FeatureId { get; }

    public FeaturePreviewPage(string featureId, System.Action? back = null)
    {
        InitializeComponent();
        FeatureId = featureId;
        DataContext = new FeaturePreviewViewModel(featureId, back);
    }

    private void Page_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        (DataContext as FeaturePreviewViewModel)?.BackCommand.Execute(null);
        e.Handled = true;
    }
}
