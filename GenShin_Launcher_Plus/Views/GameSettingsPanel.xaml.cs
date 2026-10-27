using System;
using System.Windows;
using System.Windows.Controls;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class GameSettingsPanel : UserControl
{
    public static readonly DependencyProperty IsPopupProperty = DependencyProperty.Register(
        nameof(IsPopup), typeof(bool), typeof(GameSettingsPanel), new PropertyMetadata(false));

    public bool IsPopup
    {
        get => (bool)GetValue(IsPopupProperty);
        set => SetValue(IsPopupProperty, value);
    }

    public event EventHandler? CloseRequested;

    public GameSettingsPanel()
    {
        InitializeComponent();
    }

    private void NavigationTab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && int.TryParse(tag, out int index) &&
            DataContext is SettingsPageViewModel viewModel)
            viewModel.DialogTabIndex = index;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsPopup)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (DataContext is SettingsPageViewModel viewModel &&
            viewModel.ThisPageRemoveCommand.CanExecute(null))
        {
            viewModel.ThisPageRemoveCommand.Execute(null);
        }
    }
}
