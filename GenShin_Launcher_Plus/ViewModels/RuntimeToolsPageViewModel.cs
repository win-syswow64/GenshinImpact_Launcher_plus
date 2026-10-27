using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.Service.Runtime;
using GenShin_Launcher_Plus.Service.Runtime.Gamepad;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed class HotkeyRow : ObservableObject
{
    public HotkeyRow(string configKey, string description, string gestureText, string statusText)
    {
        ConfigKey = configKey;
        Description = description;
        _gestureText = gestureText;
        _statusText = statusText;
    }

    public string ConfigKey { get; }
    public string Description { get; }

    private string _gestureText;
    public string GestureText { get => _gestureText; set => SetProperty(ref _gestureText, value); }

    private string _statusText;
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
}

public sealed class RunningGameRow
{
    public RunningGameRow(RunningGameInfo game) => Game = game;
    public RunningGameInfo Game { get; }
    public string DisplayName => Game.DisplayName;
    public string DetailText => Game.DetailText;
    public string GameBiz => Game.GameBiz.Value;
}

/// <summary>
/// View-model for the B6 runtime tools page (overlay, global shortcuts,
/// controller and cloud-edition gacha). Every action reports a concrete status
/// so an unavailable overlay or rejected link is never presented as success.
/// </summary>
public sealed class RuntimeToolsPageViewModel : ObservableObject
{
    private readonly HotkeyService _hotkeys;
    private readonly GamepadService _gamepad;
    private readonly RunningGameService _runningGames;
    private readonly OverlayService _overlay;
    private readonly CloudGachaService _cloudGacha;
    private readonly GachaArchiveService _archive;
    private readonly Func<GameBiz> _activeBiz;
    private CancellationTokenSource? _cloudGachaOperation;

    public RuntimeToolsPageViewModel(
        string section,
        HotkeyService hotkeys,
        GamepadService gamepad,
        RunningGameService runningGames,
        OverlayService overlay,
        CloudGachaService cloudGacha,
        GachaArchiveService archive,
        Func<GameBiz> activeBiz)
    {
        Section = string.IsNullOrWhiteSpace(section) ? "overlay" : section.Trim().ToLowerInvariant();
        _hotkeys = hotkeys;
        _gamepad = gamepad;
        _runningGames = runningGames;
        _overlay = overlay;
        _cloudGacha = cloudGacha;
        _archive = archive;
        _activeBiz = activeBiz;

        RunCloudGachaCommand = new AsyncRelayCommand(SyncCloudGachaAsync);
        CancelCloudGachaCommand = new RelayCommand(() =>
        {
            _cloudGachaOperation?.Cancel();
            _cloudGacha.Cancel();
            CloudGachaStatusText = "已取消并清除本次会话中的授权信息。";
            RefreshCloudGachaState();
        });

        RefreshHotkeys();
        RefreshRunningGames();
        RefreshGamepadState();
        RefreshCloudGachaState();
    }

    public string Section { get; }

    public string Title => Section switch
    {
        "hotkeys" => "全局快捷键",
        "controller" => "手柄导航",
        "cloud-gacha" => "云游戏抽卡",
        _ => "游戏浮层",
    };

    public string Description => Section switch
    {
        "hotkeys" => "为截图、浮层和常用操作设置系统级快捷键；被其他程序占用时会明确提示，退出启动器时自动释放。",
        "controller" => "手柄导航启动器界面；开启模拟输入后仅在目标游戏处于前台时发送输入，离开目标窗口立即释放。",
        "cloud-gacha" => "在云游戏页面登录后读取记录链接，导入当前区服的抽卡记录；授权信息只保留在本次会话。",
        _ => "在游戏运行期间叠加一个不抢占焦点的浮层，可立即截图或回到启动器。",
    };

    public string SectionKey => Section;

    public Visibility OverlayVisible => Section == "overlay" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HotkeyVisible => Section == "hotkeys" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ControllerVisible => Section == "controller" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CloudGachaVisible => Section == "cloud-gacha" ? Visibility.Visible : Visibility.Collapsed;

    private ICommand? _backCommand;
    public ICommand? BackCommand { get => _backCommand; set => SetProperty(ref _backCommand, value); }

    // === Overlay ===

    public ObservableCollection<RunningGameRow> RunningGames { get; } = new();
    public bool HasRunningGames => RunningGames.Count > 0;

    private string _overlayStatusText = "浮层未显示。";
    public string OverlayStatusText { get => _overlayStatusText; set => SetProperty(ref _overlayStatusText, value); }

    public void RefreshRunningGames()
    {
        _runningGames.PollOnce();
        RunningGames.Clear();
        foreach (var game in _runningGames.Registry.All) RunningGames.Add(new RunningGameRow(game));
        OnPropertyChanged(nameof(HasRunningGames));
        var decision = _overlay.Evaluate();
        OverlayStatusText = decision.CanOpen ? "浮层可用。" : decision.Message;
    }

    public bool OpenOverlay()
    {
        bool opened = _overlay.TryOpen();
        OverlayStatusText = _overlay.StatusText;
        return opened;
    }

    public void CloseOverlay()
    {
        _overlay.Close();
        OverlayStatusText = _overlay.StatusText;
    }

    // === Hotkeys ===

    public ObservableCollection<HotkeyRow> Hotkeys { get; } = new();

    public void RefreshHotkeys()
    {
        Hotkeys.Clear();
        foreach (var binding in _hotkeys.Bindings)
            Hotkeys.Add(new HotkeyRow(binding.ConfigKey, binding.Description, binding.Gesture.Text, binding.StatusText));
    }

    /// <summary>Applies every edited shortcut; conflicts are reported, not swallowed.</summary>
    public bool SaveHotkeys()
    {
        bool allApplied = true;
        var messages = new System.Collections.Generic.List<string>();
        foreach (var row in Hotkeys)
        {
            if (!_hotkeys.TryApply(row.ConfigKey, row.GestureText, out string message))
            {
                allApplied = false;
                messages.Add(message);
            }
        }
        var byKey = _hotkeys.Bindings.ToDictionary(x => x.ConfigKey, StringComparer.Ordinal);
        foreach (var row in Hotkeys)
        {
            if (!byKey.TryGetValue(row.ConfigKey, out var binding)) continue;
            row.GestureText = binding.Gesture.Text;
            row.StatusText = binding.StatusText;
        }
        HotkeyStatusText = messages.Count > 0
            ? string.Join(" ", messages)
            : "快捷键已保存并生效。";
        return allApplied;
    }

    private string _hotkeyStatusText = "";
    public string HotkeyStatusText { get => _hotkeyStatusText; set => SetProperty(ref _hotkeyStatusText, value); }

    public void ResetHotkey(HotkeyRow row)
    {
        var binding = _hotkeys.FindByConfigKey(row.ConfigKey);
        if (binding is null) return;
        row.GestureText = binding.DefaultGesture.Text;
        HotkeyStatusText = $"{row.Description} 将恢复为默认值 {binding.DefaultGesture.Text}，请点击保存。";
    }

    public void ClearHotkey(HotkeyRow row)
    {
        row.GestureText = "0";
        HotkeyStatusText = $"{row.Description} 将在保存后停用。";
    }

    // === Controller ===

    public bool EnableNavigation
    {
        get => _gamepad.EnableNavigation;
        set
        {
            _gamepad.EnableNavigation = value;
            SaveGamepadSettings();
            OnPropertyChanged();
        }
    }

    public bool EnableSimulateInput
    {
        get => _gamepad.EnableSimulateInput;
        set
        {
            _gamepad.EnableSimulateInput = value;
            if (!value) _gamepad.StopSimulation("模拟输入已关闭。");
            SaveGamepadSettings();
            OnPropertyChanged();
            RefreshGamepadState();
        }
    }

    private Action<bool, bool>? _gamepadSettingsSink;
    public void UseGamepadSettingsSink(Action<bool, bool> sink) => _gamepadSettingsSink = sink;
    private void SaveGamepadSettings() => _gamepadSettingsSink?.Invoke(EnableNavigation, EnableSimulateInput);

    public bool IsGamepadConnected => _gamepad.IsConnected;
    public bool IsSimulateInputActive => _gamepad.IsSimulateInputActive;

    private string _gamepadStatusText = "";
    public string GamepadStatusText { get => _gamepadStatusText; set => SetProperty(ref _gamepadStatusText, value); }

    public string SimulateInputHint =>
        "模拟输入：左摇杆移动鼠标，右摇杆滚轮，A/B 为鼠标左右键，X/Y 为 Enter/Esc，方向键为键盘方向键，" +
        "左扳机定位鼠标指针；同时按左右摇杆或 Start+Back 可关闭。肩键切换窗口未移植，以免向非目标窗口发送输入。";

    public void RefreshGamepadState()
    {
        OnPropertyChanged(nameof(IsGamepadConnected));
        OnPropertyChanged(nameof(IsSimulateInputActive));
        GamepadStatusText = _gamepad.StatusText;
    }

    public int ReleaseSimulatedInput()
    {
        int released = _gamepad.ReleaseInput();
        _gamepad.RefreshStatus($"已释放 {released} 项模拟输入。");
        RefreshGamepadState();
        return released;
    }

    // === Cloud gacha ===

    public bool IsCloudGachaSupported => _cloudGacha.IsSupported(_activeBiz());

    public string CloudGachaSupportText
    {
        get
        {
            string? url = CloudGachaPageCatalog.GetPageUrl(_activeBiz());
            return url is null
                ? "当前区服没有官方云游戏抽卡页面。"
                : $"将在浏览器中打开官方云游戏页面：{url}";
        }
    }

    private string _cloudGachaUrl = "";
    public string CloudGachaUrl { get => _cloudGachaUrl; set => SetProperty(ref _cloudGachaUrl, value); }

    private string _expectedUid = "";
    public string ExpectedUid { get => _expectedUid; set => SetProperty(ref _expectedUid, value); }

    private string _cloudGachaStatusText = "尚未读取记录链接。";
    public string CloudGachaStatusText { get => _cloudGachaStatusText; set => SetProperty(ref _cloudGachaStatusText, value); }

    public ICommand RunCloudGachaCommand { get; }
    public ICommand CancelCloudGachaCommand { get; }

    public void RefreshCloudGachaState()
    {
        OnPropertyChanged(nameof(IsCloudGachaSupported));
        OnPropertyChanged(nameof(CloudGachaSupportText));
    }

    public bool OpenCloudGachaPage()
    {
        var session = _cloudGacha.Start(_activeBiz());
        if (session is null)
        {
            CloudGachaStatusText = "当前区服没有官方云游戏抽卡页面。";
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo(session.PageUrl) { UseShellExecute = true });
            CloudGachaStatusText = $"已打开 {session.PageUrl}，请登录后在页面中读取记录链接并粘贴到下方。";
            return true;
        }
        catch (Exception ex)
        {
            CloudGachaStatusText = $"无法打开云游戏页面：{ex.Message}";
            return false;
        }
    }

    public bool AcceptCloudGachaLink()
    {
        bool accepted = _cloudGacha.AcceptCallback(_activeBiz(), CloudGachaUrl, out string message);
        CloudGachaStatusText = accepted ? message : $"链接无效：{message}";
        return accepted;
    }

    private async Task SyncCloudGachaAsync()
    {
        if (_cloudGachaOperation is not null) return;
        var biz = _activeBiz();
        if (!AcceptCloudGachaLink()) return;

        var cancellation = new CancellationTokenSource();
        _cloudGachaOperation = cancellation;
        CloudGachaStatusText = "正在同步云游戏抽卡记录…";
        try
        {
            var progress = new Progress<string>(x => CloudGachaStatusText = x);
            string? expectedUid = string.IsNullOrWhiteSpace(ExpectedUid) ? null : ExpectedUid.Trim();
            var result = await _cloudGacha.SyncAsync(biz, _archive, expectedUid, progress, cancellation.Token);
            CloudGachaUrl = "";
            CloudGachaStatusText = result.Message + "（授权信息已清除）";
        }
        catch (OperationCanceledException)
        {
            CloudGachaStatusText = "同步已取消，授权信息已清除。";
        }
        catch (Exception ex)
        {
            CloudGachaStatusText = $"同步失败：{ex.Message}（授权信息已清除）";
        }
        finally
        {
            cancellation.Dispose();
            _cloudGachaOperation = null;
        }
    }
}
