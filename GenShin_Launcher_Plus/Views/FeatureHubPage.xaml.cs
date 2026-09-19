using System;
using System.Windows.Controls;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class FeatureHubPage : UserControl
{
    public string Area { get; }
    public FeatureHubPage(string area, Action<string> open)
    {
        InitializeComponent();
        Area = area;
        var data = App.Current.DataModel;
        DataContext = new FeatureHubViewModel(data.ActiveBiz, data.ActiveGame?.DisplayName ?? "", area, open);
    }
}
