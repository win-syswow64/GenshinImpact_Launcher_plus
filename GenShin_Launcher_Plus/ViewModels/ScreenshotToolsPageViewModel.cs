using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using GenShin_Launcher_Plus.Service.Screenshot;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed class ScreenshotToolsPageViewModel : ObservableObject
{
    private readonly ScreenshotFolderService _folderService;
    private readonly ScreenshotSettingsService _settingsService;
    private readonly ScreenCaptureService _captureService;
    private readonly ScreenshotImageService _imageService;
    private ScreenshotSettings _settings;

    private ICommand? _backCommand;
    public ICommand? BackCommand { get => _backCommand; set => SetProperty(ref _backCommand, value); }

    public ObservableCollection<ScreenshotFolderEntry> Folders { get; } = new();
    public IReadOnlyList<ScreenshotOutputFormat> FormatOptions { get; } = Enum.GetValues<ScreenshotOutputFormat>();
    public IReadOnlyList<ScreenshotCaptureTarget> TargetOptions { get; } = Enum.GetValues<ScreenshotCaptureTarget>();

    private ScreenshotFolderEntry? _selectedFolder;
    public ScreenshotFolderEntry? SelectedFolder { get => _selectedFolder; set => SetProperty(ref _selectedFolder, value); }

    private string _statusText = string.Empty;
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    public ScreenshotOutputFormat SelectedFormat
    {
        get => _settings.Format;
        set { _settings.Format = value; OnPropertyChanged(); }
    }

    public int Quality
    {
        get => _settings.Quality;
        set { _settings.Quality = Math.Clamp(value, 1, 100); OnPropertyChanged(); }
    }

    public ScreenshotCaptureTarget SelectedTarget
    {
        get => _settings.Target;
        set { _settings.Target = value; OnPropertyChanged(); }
    }

    public bool RequestHdr
    {
        get => _settings.RequestHdr;
        set { _settings.RequestHdr = value; OnPropertyChanged(); }
    }

    public bool IncludeCursor
    {
        get => _settings.IncludeCursor;
        set { _settings.IncludeCursor = value; OnPropertyChanged(); }
    }

    public string OutputDirectory
    {
        get => _settings.OutputDirectory;
        set { _settings.OutputDirectory = value ?? string.Empty; OnPropertyChanged(); }
    }

    public string HdrSupportText => ScreenCaptureService.HdrCapabilityText;
    public int FolderCount => Folders.Count;

    public ScreenshotToolsPageViewModel(
        ScreenshotFolderService folderService,
        ScreenshotSettingsService settingsService,
        ScreenCaptureService captureService,
        ScreenshotImageService imageService)
    {
        _folderService = folderService;
        _settingsService = settingsService;
        _captureService = captureService;
        _imageService = imageService;
        _settings = _settingsService.Snapshot();
        RefreshFolders();
    }

    public void RefreshFolders()
    {
        Folders.Clear();
        foreach (var folder in _folderService.Folders) Folders.Add(folder);
        OnPropertyChanged(nameof(FolderCount));
    }

    public bool AddFolder(string path, bool backup, out string message)
    {
        var ok = _folderService.TryAddFolder(path, Path.GetFileName(path), backup, out _, out message);
        RefreshFolders();
        StatusText = message;
        return ok;
    }

    public bool RemoveSelectedFolder()
    {
        if (SelectedFolder == null)
        {
            StatusText = "请先选择要移除的目录。";
            return false;
        }
        var path = SelectedFolder.FolderPath;
        var result = _folderService.RemoveFolder(path);
        StatusText = result ? "目录配置已移除，目录中的图片未被删除。" : "目录配置未找到。";
        RefreshFolders();
        return result;
    }

    public bool ToggleSelectedBackup()
    {
        if (SelectedFolder == null)
        {
            StatusText = "请先选择要标记的目录。";
            return false;
        }
        bool isBackup = !SelectedFolder.IsBackup;
        var result = _folderService.SetBackup(SelectedFolder.FolderPath, isBackup);
        StatusText = result ? (isBackup ? "已标记为备份目录。" : "已取消备份目录标记。") : "目录配置未找到。";
        RefreshFolders();
        return result;
    }

    public void SaveSettings()
    {
        _settingsService.Save(_settings);
        _settings = _settingsService.Snapshot();
        StatusText = $"截图设置已保存：{SelectedFormat}，质量 {Quality}。";
        OnPropertyChanged(nameof(OutputDirectory));
    }

    public async Task CaptureAsync(CancellationToken cancellationToken = default)
    {
        SaveSettings();
        try
        {
            var result = await _captureService.CaptureAsync(cancellationToken);
            StatusText = result.Message;
        }
        catch (OperationCanceledException)
        {
            StatusText = "截图已取消。";
        }
    }

    public async Task ConvertAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        SaveSettings();
        if (paths.Count == 0)
        {
            StatusText = "没有选择要转换的图片。";
            return;
        }

        try
        {
            var options = new ScreenshotConversionOptions(
                SelectedFormat,
                Quality,
                OutputDirectory,
                MaxConcurrency: 2,
                MaxDecodeWidth: _settings.MaxDecodeWidth);
            var result = await _imageService.ConvertAsync(paths, options, cancellationToken: cancellationToken);
            StatusText = $"批量转换完成：成功 {result.Converted}，失败 {result.Failed}，取消 {result.Cancelled}。";
            if (result.Failures.Count > 0)
                StatusText += $" 首个错误：{result.Failures[0].Error}";
        }
        catch (OperationCanceledException)
        {
            StatusText = "批量转换已取消，已生成的独立文件保留，源文件未改动。";
        }
        catch (Exception ex)
        {
            StatusText = $"批量转换失败：{ex.Message}";
        }
    }
}
