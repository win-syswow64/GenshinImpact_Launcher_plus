using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class GraphicsPage : UserControl
{
    private GraphicsViewModel ViewModel => (GraphicsViewModel)DataContext;

    public GraphicsPage()
    {
        InitializeComponent();
        DataContext = new GraphicsViewModel(
            () => App.Current.DataModel.ActiveBiz,
            App.Current.Services.GetRequiredService<ILauncherSession>(),
            App.Current.Services.GetRequiredService<GameSettingsService>(),
            App.Current.Services.GetRequiredService<GraphicsProfileService>());
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
        Loaded += async (_, _) => await ViewModel.LoadAsync();
        Unloaded += (_, _) => ViewModel.Cancel();
    }

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        App.Current.ThisMainWindow.NavigateBack();
    }
}
