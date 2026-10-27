using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record ReservationServerOption(GameBiz Biz, string DisplayName)
{
    public string GameBiz => Biz.Value;
}

public sealed record ReservationGameOption(
    string Id,
    string DisplayName,
    IReadOnlyList<ReservationServerOption> Servers);

public sealed record ReservationReminderChannelOption(
    ReservationReminderChannel Value,
    string DisplayName);

public sealed class ReservationRecordRow
{
    public ReservationRecordRow(ReservationRecord record)
    {
        Record = record;
        var biz = new GameBiz(record.GameBiz);
        GameBiz = record.GameBiz;
        GameName = GameProfiles.FindById(biz.Game)?.DisplayName ?? biz.Game;
        ServerName = ReservationService.GetServerName(biz);
    }

    public ReservationRecord Record { get; }
    public string GameBiz { get; }
    public string GameName { get; }
    public string ServerName { get; }
    public string DisplayName => $"{GameName} · {ServerName}";
    public string StatusText => Enum.TryParse<ReservationAvailabilityStatus>(Record.LastStatus, out var status)
        ? ReservationService.GetStatusText(status)
        : "已关注";
    public string ReminderText => Record.ReminderChannel switch
    {
        ReservationReminderChannel.Tray => "托盘提醒",
        ReservationReminderChannel.Silent => "静默记录",
        _ => "启动器提醒",
    };
}

/// <summary>
/// Real reservation page. Official reservation is completed in the provider's
/// page; this view-model owns status refresh and the launcher's local reminder.
/// </summary>
public sealed class ReservationPageViewModel : ObservableObject
{
    private readonly ReservationService _service;
    private readonly Func<GameBiz> _activeBiz;
    private CancellationTokenSource? _operation;
    private ReservationGameOption? _selectedGame;
    private ReservationServerOption? _selectedServer;
    private ReservationReminderChannelOption _selectedReminderChannel;
    private ReservationRefreshResult? _current;
    private string _statusText = "选择游戏后刷新官方预约状态。";
    private bool _isBusy;

    public ReservationPageViewModel(ReservationService service, Func<GameBiz> activeBiz)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _activeBiz = activeBiz ?? throw new ArgumentNullException(nameof(activeBiz));

        Games = GameProfiles.All
            .Select(profile => new ReservationGameOption(
                profile.Id,
                profile.DisplayName,
                profile.GetSupportedServers()
                    .Select(biz => new ReservationServerOption(biz, ReservationService.GetServerName(biz)))
                    .ToList()))
            .ToList();
        ReminderChannels = new[]
        {
            new ReservationReminderChannelOption(ReservationReminderChannel.Launcher, "启动器内通知"),
            new ReservationReminderChannelOption(ReservationReminderChannel.Tray, "托盘通知"),
            new ReservationReminderChannelOption(ReservationReminderChannel.Silent, "静默"),
        };

        var active = _activeBiz();
        _selectedGame = Games.FirstOrDefault(x => string.Equals(x.Id, active.Game, StringComparison.OrdinalIgnoreCase)) ?? Games.FirstOrDefault();
        _selectedServer = _selectedGame?.Servers.FirstOrDefault(x => string.Equals(x.Biz.Value, active.Value, StringComparison.OrdinalIgnoreCase))
            ?? _selectedGame?.Servers.FirstOrDefault();
        _selectedReminderChannel = ReminderChannels[0];

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        OpenOfficialCommand = new RelayCommand(OpenOfficial);
        CancelReminderCommand = new RelayCommand<string>(CancelReminder);

        ReloadRecords();
        SyncReminderState();
    }

    public string Title => "游戏预约";
    public string Description => "查看官方预约状态，打开预约入口，并在游戏上线时接收启动器提醒。";
    public string ScopeText => "官方预约在 HoYoPlay 页面完成；启动器只保存游戏标识、提醒设置和最近一次状态，不保存账号凭据。";

    public IReadOnlyList<ReservationGameOption> Games { get; }
    public IReadOnlyList<ReservationReminderChannelOption> ReminderChannels { get; }
    public ObservableCollection<ReservationRecordRow> Records { get; } = new();
    public bool HasRecords => Records.Count > 0;

    private ICommand? _backCommand;
    public ICommand? BackCommand { get => _backCommand; set => SetProperty(ref _backCommand, value); }

    public ReservationGameOption? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (!SetProperty(ref _selectedGame, value) || value is null) return;
            string activeServer = _activeBiz().Server;
            SelectedServer = value.Servers.FirstOrDefault(x => string.Equals(x.Biz.Server, activeServer, StringComparison.OrdinalIgnoreCase))
                ?? value.Servers.FirstOrDefault();
        }
    }

    public ReservationServerOption? SelectedServer
    {
        get => _selectedServer;
        set
        {
            if (!SetProperty(ref _selectedServer, value)) return;
            _current = null;
            OnPropertyChanged(nameof(Current));
            OnPropertyChanged(nameof(CurrentGameLabel));
            OnPropertyChanged(nameof(CurrentStatusText));
            OnPropertyChanged(nameof(CurrentDescription));
            OnPropertyChanged(nameof(CanOpenOfficial));
            SyncReminderState();
            StatusText = value is null ? "请选择游戏区服。" : "选择后点击“刷新状态”。";
        }
    }

    public ReservationReminderChannelOption SelectedReminderChannel
    {
        get => _selectedReminderChannel;
        set
        {
            if (value is null || !SetProperty(ref _selectedReminderChannel, value)) return;
            if (SelectedServer is not null && IsReminderEnabled)
                _service.SetReminderChannel(SelectedServer.Biz.Value, value.Value);
            ReloadRecords();
        }
    }

    public ReservationRefreshResult? Current
    {
        get => _current;
        private set => SetProperty(ref _current, value);
    }

    public string CurrentGameLabel => SelectedServer is null
        ? "未选择游戏"
        : $"{SelectedGame?.DisplayName ?? SelectedServer.Biz.Game} · {SelectedServer.DisplayName}";

    public string CurrentStatusText => Current?.StatusText ?? "尚未刷新";
    public string CurrentDescription => Current?.Description ?? "点击刷新获取官方预约状态和说明。";
    public bool CanOpenOfficial => !IsBusy && Current?.CanOpenReservation == true;

    public bool IsReminderEnabled
    {
        get => SelectedServer is not null && _service.GetRecord(SelectedServer.Biz.Value)?.IsReminderEnabled == true;
        set
        {
            if (SelectedServer is null || value == IsReminderEnabled) return;
            if (value)
                _service.Follow(SelectedServer.Biz.Value, SelectedReminderChannel.Value, Current?.Status.ToString());
            else
                _service.Cancel(SelectedServer.Biz.Value);
            OnPropertyChanged();
            ReloadRecords();
            StatusText = value ? "已开启上线提醒。" : "已取消该游戏的本地提醒。";
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanOpenOfficial));
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public ICommand RefreshCommand { get; }
    public ICommand OpenOfficialCommand { get; }
    public ICommand CancelReminderCommand { get; }

    public async Task LoadAsync() => await RefreshAsync();

    public void Cancel() => _operation?.Cancel();

    public async Task RefreshAsync()
    {
        if (IsBusy || SelectedServer is null) return;
        _operation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        IsBusy = true;
        StatusText = "正在获取官方预约状态…";
        try
        {
            var result = await _service.RefreshAsync(SelectedServer.Biz, cancellation.Token).ConfigureAwait(true);
            if (cancellation.IsCancellationRequested) return;
            Current = result;
            OnPropertyChanged(nameof(CurrentGameLabel));
            OnPropertyChanged(nameof(CurrentStatusText));
            OnPropertyChanged(nameof(CurrentDescription));
            OnPropertyChanged(nameof(CanOpenOfficial));
            SyncReminderState();
            ReloadRecords();

            StatusText = result.ShouldNotify
                ? $"{result.GameName} · {result.ServerName} 已上线，请打开官方页面完成后续操作。"
                : $"已更新：{result.StatusText}。";
            if (result.ShouldNotify && result.ReminderChannel == ReservationReminderChannel.Tray)
                App.Current.ShowTrayNotification("游戏预约提醒", $"{result.GameName} · {result.ServerName} 已上线。请打开官方预约页面完成后续操作。");
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消刷新。";
        }
        catch (Exception ex)
        {
            StatusText = $"预约状态刷新失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_operation, cancellation)) _operation = null;
            cancellation.Dispose();
            IsBusy = false;
        }
    }

    private void OpenOfficial()
    {
        string? link = Current?.ReservationLink;
        if (string.IsNullOrWhiteSpace(link) || SelectedServer is null)
        {
            StatusText = "当前游戏没有可用的官方预约入口。";
            return;
        }

        try
        {
            FileHelper.OpenUrl(link);
            _service.MarkOpened(SelectedServer.Biz.Value);
            ReloadRecords();
            StatusText = "已打开官方预约页面；是否完成预约以官方页面结果为准。";
        }
        catch (Exception ex)
        {
            StatusText = $"无法打开官方预约页面：{ex.Message}";
        }
    }

    private void CancelReminder(string? gameBiz)
    {
        if (string.IsNullOrWhiteSpace(gameBiz)) return;
        _service.Cancel(gameBiz);
        if (SelectedServer?.Biz.Value.Equals(gameBiz, StringComparison.OrdinalIgnoreCase) == true)
        {
            OnPropertyChanged(nameof(IsReminderEnabled));
            SyncReminderState();
            StatusText = "已取消该游戏的本地提醒。";
        }
        ReloadRecords();
    }

    private void SyncReminderState()
    {
        if (SelectedServer is null) return;
        var record = _service.GetRecord(SelectedServer.Biz.Value);
        var channel = ReminderChannels.FirstOrDefault(x => x.Value == record?.ReminderChannel) ?? ReminderChannels[0];
        if (!ReferenceEquals(_selectedReminderChannel, channel))
        {
            _selectedReminderChannel = channel;
            OnPropertyChanged(nameof(SelectedReminderChannel));
        }
        OnPropertyChanged(nameof(IsReminderEnabled));
    }

    private void ReloadRecords()
    {
        Records.Clear();
        foreach (var record in _service.Records)
            Records.Add(new ReservationRecordRow(record));
        OnPropertyChanged(nameof(HasRecords));
    }
}
