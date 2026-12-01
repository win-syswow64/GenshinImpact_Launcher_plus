using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class GachaPlusPage : UserControl
{
    private GachaPlusViewModel ViewModel => (GachaPlusViewModel)DataContext;

    public GachaPlusPage()
    {
        InitializeComponent();
        DataContext = new GachaPlusViewModel(
            () => App.Current.DataModel.ActiveBiz,
            App.Current.Services.GetRequiredService<GachaArchiveService>(),
            App.Current.Services.GetRequiredService<GachaMetadataService>(),
            () => App.Current.DataModel.GetExactGamePath(App.Current.DataModel.ActiveBiz.Value) ?? "", restrictToActiveGame: true);
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
        Loaded += async (_, _) =>
        {
            await ViewModel.LoadAsync();
            if (IsLoaded) await ViewModel.RefreshIconsAsync();
        };
        Unloaded += (_, _) => ViewModel.Cancel();
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is GachaPlusViewModel vm) vm.CardWidth = System.Math.Clamp((ActualWidth - 72) / 3, 250, 380);
    }

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        if (ViewModel.IsSettingsOpen || ViewModel.IsInventoryOpen || ViewModel.IsRecordsOpen || ViewModel.IsUpdateMenuOpen)
        {
            ViewModel.IsSettingsOpen = ViewModel.IsInventoryOpen = ViewModel.IsRecordsOpen = ViewModel.IsUpdateMenuOpen = false;
            return;
        }
        App.Current.ThisMainWindow.NavigateBack();
    }
}
