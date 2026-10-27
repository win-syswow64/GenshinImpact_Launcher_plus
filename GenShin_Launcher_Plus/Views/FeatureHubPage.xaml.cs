using System;
using System.Windows.Controls;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class FeatureHubPage : UserControl
{
    public string Area { get; }
    public FeatureHubPage(string area, Action<string> open, Action<string>? openPreview = null)
    {
        InitializeComponent();
        Area = area;
        var data = App.Current.DataModel;
        var toolbox = App.Current.Services.GetRequiredService<Service.Shell.ToolboxSettingsService>();
        DataContext = new FeatureHubViewModel(
            data.ActiveBiz, data.ActiveGame?.DisplayName ?? "", area, open, toolbox.IsToolVisible, openPreview);
    }
}
