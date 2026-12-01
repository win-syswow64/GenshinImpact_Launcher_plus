using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class TimePlusPage : UserControl
{
    private TimePlusViewModel ViewModel => (TimePlusViewModel)DataContext;

    public TimePlusPage() : this(null) { }

    public TimePlusPage(string? initialGame)
    {
        InitializeComponent();
        DataContext = new TimePlusViewModel(
            () => App.Current.DataModel.ActiveBiz,
            App.Current.Services.GetRequiredService<PlayTimeService>());
        if (initialGame != null)
            ViewModel.SelectGame(initialGame);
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
