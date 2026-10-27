using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Runtime;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class BackgroundTasksPage : UserControl
{
    private BackgroundTasksViewModel ViewModel => (BackgroundTasksViewModel)DataContext;

    public BackgroundTasksPage()
    {
        InitializeComponent();
        var services = App.Current.Services;
        DataContext = new BackgroundTasksViewModel(
            services.GetRequiredService<GameInstallCoordinator>(),
            services.GetRequiredService<GameInstallService>(),
            services.GetRequiredService<RunningGameService>(),
            services.GetRequiredService<ILauncherSession>(),
            services.GetRequiredService<OverlayService>());
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
        Loaded += (_, _) => ViewModel.Refresh();
        Unloaded += (_, _) => ViewModel.Dispose();
    }

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        App.Current.ThisMainWindow.NavigateBack();
    }
}
