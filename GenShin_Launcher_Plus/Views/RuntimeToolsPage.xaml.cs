using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.Service.Runtime;
using GenShin_Launcher_Plus.Service.Runtime.Gamepad;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class RuntimeToolsPage : UserControl
{
    private RuntimeToolsPageViewModel ViewModel => (RuntimeToolsPageViewModel)DataContext;

    public RuntimeToolsPage() : this("overlay")
    {
    }

    public RuntimeToolsPage(string section)
    {
        InitializeComponent();
        var services = App.Current.Services;
        DataContext = new RuntimeToolsPageViewModel(
            section,
            services.GetRequiredService<HotkeyService>(),
            services.GetRequiredService<GamepadService>(),
            services.GetRequiredService<RunningGameService>(),
            services.GetRequiredService<OverlayService>(),
            services.GetRequiredService<CloudGachaService>(),
            services.GetRequiredService<GachaArchiveService>(),
            () => App.Current.DataModel.ActiveBiz);
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
        ViewModel.UseGamepadSettingsSink((navigation, simulate) =>
        {
            App.Current.DataModel.EnableGamepadNavigation = navigation;
            App.Current.DataModel.EnableGamepadSimulateInput = simulate;
        });
    }

    private void RefreshOverlay_Click(object sender, RoutedEventArgs e) => ViewModel.RefreshRunningGames();

    private void OpenOverlay_Click(object sender, RoutedEventArgs e) => ViewModel.OpenOverlay();

    private void CloseOverlay_Click(object sender, RoutedEventArgs e) => ViewModel.CloseOverlay();

    private void SaveHotkeys_Click(object sender, RoutedEventArgs e) => ViewModel.SaveHotkeys();

    private void RefreshHotkeys_Click(object sender, RoutedEventArgs e) => ViewModel.RefreshHotkeys();

    private void ResetHotkey_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is HotkeyRow row) ViewModel.ResetHotkey(row);
    }

    private void ClearHotkey_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is HotkeyRow row) ViewModel.ClearHotkey(row);
    }

    private void RefreshGamepad_Click(object sender, RoutedEventArgs e) => ViewModel.RefreshGamepadState();

    private void ReleaseInput_Click(object sender, RoutedEventArgs e) => ViewModel.ReleaseSimulatedInput();

    private void OpenCloudGacha_Click(object sender, RoutedEventArgs e) => ViewModel.OpenCloudGachaPage();

    private void SyncCloudGacha_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.RunCloudGachaCommand.CanExecute(null)) ViewModel.RunCloudGachaCommand.Execute(null);
    }

    private void CancelCloudGacha_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CancelCloudGachaCommand.CanExecute(null)) ViewModel.CancelCloudGachaCommand.Execute(null);
    }
}
