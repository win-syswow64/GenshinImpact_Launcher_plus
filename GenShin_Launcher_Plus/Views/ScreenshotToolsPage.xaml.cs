using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Service.Screenshot;
using GenShin_Launcher_Plus.ViewModels;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.Views;

public partial class ScreenshotToolsPage : UserControl
{
    private ScreenshotToolsPageViewModel ViewModel => (ScreenshotToolsPageViewModel)DataContext;
    private CancellationTokenSource? _conversionCancellation;

    public ScreenshotToolsPage()
    {
        InitializeComponent();
        DataContext = new ScreenshotToolsPageViewModel(
            App.Current.Services.GetRequiredService<ScreenshotFolderService>(),
            App.Current.Services.GetRequiredService<ScreenshotSettingsService>(),
            App.Current.Services.GetRequiredService<ScreenCaptureService>(),
            App.Current.Services.GetRequiredService<ScreenshotImageService>());
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择截图图库目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            ViewModel.AddFolder(dialog.SelectedPath, backup: false, out _);
    }

    private void RemoveFolder_Click(object sender, RoutedEventArgs e) => ViewModel.RemoveSelectedFolder();

    private void ToggleBackup_Click(object sender, RoutedEventArgs e) => ViewModel.ToggleSelectedBackup();

    private void ChooseOutput_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择截图输出目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            ViewModel.OutputDirectory = dialog.SelectedPath;
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e) => ViewModel.SaveSettings();

    private async void Capture_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.CaptureAsync();
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff|所有文件|*.*",
            Title = "选择要转换的图片（原图不会被覆盖）",
        };
        if (dialog.ShowDialog() != true) return;
        _conversionCancellation?.Dispose();
        _conversionCancellation = new CancellationTokenSource();
        try { await ViewModel.ConvertAsync(dialog.FileNames, _conversionCancellation.Token); }
        finally
        {
            _conversionCancellation.Dispose();
            _conversionCancellation = null;
        }
    }

    private void CancelConvert_Click(object sender, RoutedEventArgs e) => _conversionCancellation?.Cancel();
}
