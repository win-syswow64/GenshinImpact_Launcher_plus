using System;
using System.Windows;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class GameSettingsWindow : Window
{
    private SettingsPageViewModel ViewModel => (SettingsPageViewModel)DataContext;

    public GameSettingsWindow()
    {
        InitializeComponent();
        DataContext = App.Current.Services.CreateSettingsPageViewModel(0);
        Loaded += GameSettingsWindow_Loaded;
    }

    private async void GameSettingsWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ViewModel.RefreshBackgroundsCommand.Execute(null);
            await ViewModel.RefreshGameSizeAsync();
        }
        catch
        {
            // An optional refresh must not prevent the settings dialog from opening.
        }
    }

    private void SettingsPanel_CloseRequested(object? sender, EventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            App.Current.DataModel.SaveDataToFile();
            App.Current.ThisMainWindow?.ViewModel.RefreshGameSelector(reloadBackground: false);
        }
        catch
        {
            // Closing the dialog should remain reliable during application shutdown.
        }

        base.OnClosed(e);
    }
}
