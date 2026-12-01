using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service.IService;
using GenShin_Launcher_Plus.Service.Update;

namespace GenShin_Launcher_Plus.ViewModels;

/// <summary>Owns one update interaction; observable changes run on the UI context.</summary>
public sealed class UpdatePageViewModel : ObservableObject, IDisposable
{
    private readonly IUpdateService _service;
    private readonly Action _restart;
    private CancellationTokenSource? _cancellation;
    private UpdateCheckResult? _release;
    private UpdateStageResult? _staged;
    private int _operationId;

    public UpdatePageViewModel(IUpdateService service, Action? restart = null)
    {
        _service = service;
        _restart = restart ?? (() => Environment.Exit(0));
        _useGlobalSource = service.UseGlobalSource;
        UpdateCommand = new AsyncRelayCommand(StartAsync, () => !IsBusy && _release?.CanSelfUpdate == true);
        CancelCommand = new RelayCommand(() => _cancellation?.Cancel(), () => IsBusy);
        RestartCommand = new RelayCommand(Restart, () => !IsBusy && IsPrepared);
    }

    public void Initialize(UpdateCheckResult release)
    {
        _release = release;
        _staged = null;
        Status = release.CanSelfUpdate ? "准备好后即可下载更新。" : "该版本需要通过完整安装包更新。";
        Refresh();
    }

    public string Title => string.IsNullOrWhiteSpace(_release?.Title) ? "发现新版本" : _release.Title;
    public string CurrentVersion => _release?.CurrentVersion ?? "—";
    public string LatestVersion => _release?.LatestVersion ?? "—";
    public string Notes => string.IsNullOrWhiteSpace(_release?.Notes) ? "此版本未提供更新说明。" : _release.Notes;
    public string Architecture => RuntimeInformation.ProcessArchitecture.ToString();
    public string Requirement => _release?.Required == true ? "必要更新" : "版本更新";
    public bool CanDismiss => !IsBusy && (_release?.Required != true || _release.Available != true
        || (!_release.CanSelfUpdate && !HasPackageLink));
    public bool IsPrepared => _staged?.Success == true;
    public bool ShowDownload => !IsPrepared;
    public bool CanChangeSource => !IsBusy && !IsPrepared;
    public string DownloadText => HasError ? "重试下载" : "下载更新";
    public string PackageUrl => !string.IsNullOrWhiteSpace(_release?.Detail?.Setup?.Url)
        ? _release.Detail.Setup.Url : _release?.PackageUrl ?? "";
    public bool HasPackageLink => Uri.TryCreate(PackageUrl, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";
    public string InstallType => _release?.Detail?.InstallType is { Length: > 0 } type ? type : "当前安装";

    private string _status = "";
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    private string _progressText = "";
    public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }
    private double _progress;
    public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    private bool _isIndeterminate;
    public bool IsIndeterminate { get => _isIndeterminate; private set => SetProperty(ref _isIndeterminate, value); }
    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) Refresh(); } }
    private bool _hasError;
    public bool HasError { get => _hasError; private set { if (SetProperty(ref _hasError, value)) Refresh(); } }
    private bool _useGlobalSource;
    public bool UseGlobalSource
    {
        get => _useGlobalSource;
        set { if (CanChangeSource) SetProperty(ref _useGlobalSource, value); }
    }

    public IAsyncRelayCommand UpdateCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand RestartCommand { get; }

    private async Task StartAsync()
    {
        if (IsBusy || _release is null) return;
        IsBusy = true;
        HasError = false;
        Progress = 0;
        ProgressText = "";
        IsIndeterminate = true;
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;
        int operationId = ++_operationId;
        try
        {
            Status = "正在检查更新源…";
            _service.UseGlobalSource = UseGlobalSource;
            var release = await _service.CheckAsync(UseGlobalSource, token);
            token.ThrowIfCancellationRequested();
            bool changed = release.LatestVersion != _release.LatestVersion;
            if (release.LatestVersion is not null || release.Available)
            {
                _release = release;
                Refresh();
            }
            if (!release.Available || !release.CanSelfUpdate)
            {
                Status = release.Available ? "该版本无法自动更新，请下载完整安装包。" : release.Message;
                HasError = true;
                return;
            }
            if (changed) { Status = "更新源的版本已变化，请查看更新说明后下载。"; return; }
            Status = "正在下载并校验更新…";
            var progress = new Progress<(long Done, long Total)>(value =>
            {
                if (!IsBusy || token.IsCancellationRequested || _operationId != operationId) return;
                IsIndeterminate = value.Total <= 0;
                Progress = value.Total > 0 ? Math.Clamp(100.0 * value.Done / value.Total, 0, 100) : 0;
                ProgressText = value.Total > 0
                    ? $"{Size(value.Done)} / {Size(value.Total)} · {Progress:0}%"
                    : $"已下载 {Size(value.Done)}";
            });
            _staged = await _service.StageAsync(release,
                (done, total) => ((IProgress<(long, long)>)progress).Report((done, total)), token);
            Status = _staged.Success ? "更新已就绪，重启启动器即可完成安装。" : _staged.Message;
            HasError = !_staged.Success && _staged.Phase != UpdatePhase.Canceled;
            if (_staged.Success) { Progress = 100; ProgressText = "下载与校验完成"; }
        }
        catch (OperationCanceledException) { Status = "更新已取消，可以重新下载。"; }
        catch (Exception ex) { Status = $"更新失败：{ex.Message}"; HasError = true; }
        finally
        {
            IsIndeterminate = false;
            _operationId++;
            _cancellation.Dispose();
            _cancellation = null;
            IsBusy = false;
        }
    }

    private void Restart()
    {
        if (_release is null || _staged?.StagingDirectory is null || IsBusy) return;
        if (_service.Apply(_release, _staged.StagingDirectory, out string message)) _restart();
        else { Status = message; HasError = true; }
    }

    private void Refresh()
    {
        foreach (string property in new[] { nameof(Title), nameof(CurrentVersion), nameof(LatestVersion), nameof(Notes),
            nameof(Requirement), nameof(CanDismiss), nameof(IsPrepared), nameof(ShowDownload), nameof(CanChangeSource),
            nameof(DownloadText), nameof(HasPackageLink), nameof(PackageUrl), nameof(InstallType) })
            OnPropertyChanged(property);
        UpdateCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
    }

    private static string Size(long bytes) => bytes >= 1048576 ? $"{bytes / 1048576.0:0.0} MB" : $"{bytes / 1024.0:0.0} KB";
    public void Dispose() => _cancellation?.Cancel();
}
