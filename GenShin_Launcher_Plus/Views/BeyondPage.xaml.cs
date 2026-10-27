using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class BeyondPage : UserControl
{
    private BeyondViewModel ViewModel => (BeyondViewModel)DataContext;

    public BeyondPage()
    {
        InitializeComponent();
        DataContext = new BeyondViewModel(
            () => App.Current.DataModel.ActiveBiz,
            App.Current.Services.GetRequiredService<GachaArchiveService>(),
            App.Current.Services.GetRequiredService<GenshinBeyondGachaService>());
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
        Loaded += async (_, _) => await ViewModel.LoadAsync();
        Unloaded += (_, _) =>
        {
            ViewModel.Cancel();
            ViewModel.IsSettingsOpen = ViewModel.IsInventoryOpen = ViewModel.IsUpdateMenuOpen = false;
        };
    }

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        if (ViewModel.IsSettingsOpen || ViewModel.IsInventoryOpen || ViewModel.IsUpdateMenuOpen)
        {
            ViewModel.IsSettingsOpen = ViewModel.IsInventoryOpen = ViewModel.IsUpdateMenuOpen = false;
            return;
        }
        App.Current.ThisMainWindow.NavigateBack();
    }
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is BeyondViewModel vm) vm.CardWidth = System.Math.Clamp((ActualWidth - 62) / 2, 250, 440);
    }
}
