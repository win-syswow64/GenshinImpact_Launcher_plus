using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service.Shell;
using GenShin_Launcher_Plus.ViewModels;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.Views;

public partial class BackgroundGalleryPage : UserControl
{
    private BackgroundGalleryPageViewModel ViewModel => (BackgroundGalleryPageViewModel)DataContext;

    public BackgroundGalleryPage()
    {
        InitializeComponent();
        var app = App.Current;
        var toolbox = app.Services.GetRequiredService<ToolboxSettingsService>();
        DataContext = new BackgroundGalleryPageViewModel(
            new ServiceBackgroundSource(),
            app.ThisMainWindow,
            toolbox,
            new DataModelShellPreferences(app.DataModel, toolbox, app.ApplyShellPreferences),
            () => app.DataModel.ActiveGame,
            () => app.DataModel.ActiveGameBiz);
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
        Loaded += async (_, _) => await ViewModel.LoadAsync();
        Unloaded += (_, _) => ViewModel.Cancel();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ViewModel.LoadAsync();

    private async void Apply_Click(object sender, RoutedEventArgs e) => await ViewModel.ApplySelectedAsync();

    private void ChooseCustom_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "图片或视频|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.mp4;*.mkv;*.webm|所有文件|*.*",
            Title = "选择自定义背景",
        };
        if (dialog.ShowDialog() == true) ViewModel.ApplyCustom(dialog.FileName);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => ViewModel.ClearBackground();

    private void TogglePlay_Click(object sender, RoutedEventArgs e) => ViewModel.TogglePlay();

    private void ToggleMute_Click(object sender, RoutedEventArgs e) => ViewModel.ToggleMute();

    private void ApplyAccent_Click(object sender, RoutedEventArgs e) => ViewModel.ApplyAccent();

    private void PreviewImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
        => ViewModel.ReportPreviewFailure($"预览图片加载失败：{e.ErrorException?.Message}");

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        App.Current.ThisMainWindow.NavigateBack();
    }
}
