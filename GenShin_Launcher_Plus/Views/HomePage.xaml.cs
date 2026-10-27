using System.Windows.Controls;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views
{
    public partial class HomePage : UserControl
    {
        public HomePage()
        {
            InitializeComponent();
            DataContext = App.Current.Services.CreateHomePageViewModel();
            Unloaded += (_, _) => AccountInfoPopup.IsOpen = false;
        }

        private void AccountSelector_DropDownOpened(object sender, System.EventArgs e)
            => App.Current.ThisMainWindow?.ViewModel.RefreshAccountOptions();

        private void AccountInfo_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            var app = App.Current;
            var main = app.ThisMainWindow.ViewModel;
            var account = main.SelectedAccountIndex >= 0 ? main.AccountOptions[main.SelectedAccountIndex] : null;
            var registry = app.Services.GetRequiredService<Service.IService.IRegistryService>();
            AccountInfoPanel.DataContext = new AccountInfoViewModel(app.DataModel.ActiveGameBiz, account,
                Service.Shell.UserDataLocation.Resolve(), () => app.DataModel.ActiveGameBiz,
                name => registry.GetFromRegistry(name, app.DataModel.ActiveBiz.IsGlobalServer() ? "Global" : "CN", false),
                main.RefreshAccountOptions);
            AccountInfoPopup.IsOpen = true;
        }
    }
}
