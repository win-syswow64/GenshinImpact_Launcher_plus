using System;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class ReservationPage : UserControl
{
    private ReservationPageViewModel ViewModel => (ReservationPageViewModel)DataContext;

    public ReservationPage()
    {
        InitializeComponent();
        DataContext = new ReservationPageViewModel(
            App.Current.Services.GetRequiredService<ReservationService>(),
            () => App.Current.DataModel.ActiveBiz);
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
