using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service.Community;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class AuthPage : UserControl
{
    private AuthPageViewModel ViewModel => (AuthPageViewModel)DataContext;

    public AuthPage()
    {
        InitializeComponent();
        DataContext = new AuthPageViewModel(
            App.Current.Services.GetRequiredService<CommunityAuthService>(),
            App.Current.Services.GetRequiredService<GameAuthCredentialStore>(),
            App.Current.Services.GetRequiredService<GameAuthTicketService>(),
            () => App.Current.DataModel.ActiveBiz);
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
    }

    private void ScanLogin_Click(object sender, RoutedEventArgs e)
        => ViewModel.BeginScanLogin();

    private async void SaveManual_Click(object sender, RoutedEventArgs e)
    {
        string stoken = StokenBox.Password;
        string mid = MidBox.Text;
        string cookie = CookieBox.Password;
        try
        {
            await ViewModel.ImportManualAsync(stoken, mid, cookie);
        }
        finally
        {
            StokenBox.Clear();
            MidBox.Clear();
            CookieBox.Clear();
        }
    }

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        App.Current.ThisMainWindow.NavigateBack();
    }
}
