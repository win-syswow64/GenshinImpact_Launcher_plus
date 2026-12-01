using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record GraphicsGameOption(string Id, string DisplayName)
{
    public GameBiz Biz => new(Id);
}

public sealed record GraphicsPresetOption(string Id, string DisplayName);

public sealed record GraphicsResolutionOption(string Id, string DisplayName, int Width, int Height);

/// <summary>Real graphics and launch settings for one selected game server.</summary>
public sealed class GraphicsViewModel : ObservableObject
{
    private readonly Func<GameBiz> _activeBiz;
    private readonly ILauncherSession _session;
    private readonly GameSettingsService _settings;
    private readonly GraphicsProfileService _profiles;
    private readonly Func<GameBiz, CancellationToken, Task<GameDXConfig?>> _dxConfigLoader;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _dxOperation;
    private bool _loading;
    private GraphicsGameOption? _selectedGame;
    private GraphicsPresetOption _selectedPreset;
    private GraphicsResolutionOption? _selectedResolution;
    private GameSettingCapability _capabilities;
    private string _widthText = "1920";
    private string _heightText = "1080";
    private bool _fullscreen;
    private int _fps = 60;
    private bool _enableDx12;
    private bool _enableHdr;
    private int _maxLuminance = 1000;
    private int _sceneLuminance = 300;
    private int _uiLuminance = 350;
    private string _hudAccent = "#FF69B4";
    private string _customArguments = string.Empty;
    private bool _useCommandShell;
    private GameDXConfig? _dxConfig;
    private bool _isBusy;
    private string _statusText = "正在读取游戏图形设置。";
    private string _errorText = string.Empty;

    public GraphicsViewModel(
        Func<GameBiz> activeBiz,
        ILauncherSession session,
        GameSettingsService settings,
        GraphicsProfileService profiles,
        Func<GameBiz, CancellationToken, Task<GameDXConfig?>>? dxConfigLoader = null)
    {
        _activeBiz = activeBiz ?? throw new ArgumentNullException(nameof(activeBiz));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _dxConfigLoader = dxConfigLoader ?? ((biz, ct) => HoYoPlayApiService.GetDXConfigAsync(biz.Value, ct: ct));

        Presets = new[]
        {
            new GraphicsPresetOption("low", "低"),
            new GraphicsPresetOption("medium", "中"),
            new GraphicsPresetOption("high", "高"),
            new GraphicsPresetOption("very-high", "极高"),
            new GraphicsPresetOption("custom", "自定义"),
        };
        Resolutions = new[]
        {
            new GraphicsResolutionOption("1280x720", "1280 × 720", 1280, 720),
            new GraphicsResolutionOption("1600x900", "1600 × 900", 1600, 900),
            new GraphicsResolutionOption("1920x1080", "1920 × 1080", 1920, 1080),
            new GraphicsResolutionOption("2560x1440", "2560 × 1440", 2560, 1440),
            new GraphicsResolutionOption("3840x2160", "3840 × 2160", 3840, 2160),
            new GraphicsResolutionOption("custom", "自定义", 0, 0),
        };
        HudAccentOptions = new[] { "#FF69B4", "#4B7BEC", "#22C55E", "#F59E0B", "#A855F7" };
        FpsOptions = new[] { 30, 60, 120 };
        _selectedPreset = Presets[^1];

        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        SaveCommand = new AsyncRelayCommand(SaveAsync);
        SelectHudAccentCommand = new RelayCommand<string>(value => HudAccent = value);
        CancelCommand = new RelayCommand(Cancel);
        RebuildGameOptions();
    }

    public string Title => "高级图形与启动选项";
    public string Description => "为每个游戏区服保存画质、分辨率、HDR 与启动参数，设置会在下次启动游戏时生效。";
    public string ScopeText => "注册表图形设置只写入当前选中的游戏区服；启动参数和 HUD 强调色保存在启动器本地，不会上传。";

    public IReadOnlyList<GraphicsPresetOption> Presets { get; }
    public IReadOnlyList<GraphicsResolutionOption> Resolutions { get; }
    public IReadOnlyList<string> HudAccentOptions { get; }
    public IReadOnlyList<int> FpsOptions { get; }
    public ObservableCollection<GraphicsGameOption> Games { get; } = new();

    public GraphicsGameOption? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (!SetProperty(ref _selectedGame, value)) return;
            LoadSelectedGame();
            if (!_loading) _ = RefreshDxConfigSilentlyAsync();
        }
    }

    public GraphicsPresetOption SelectedPreset
    {
        get => _selectedPreset;
        set => SetProperty(ref _selectedPreset, value);
    }

    public GraphicsResolutionOption? SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (!SetProperty(ref _selectedResolution, value) || value is null || value.Id == "custom") return;
            WidthText = value.Width.ToString(CultureInfo.InvariantCulture);
            HeightText = value.Height.ToString(CultureInfo.InvariantCulture);
        }
    }

    public string WidthText { get => _widthText; set => SetProperty(ref _widthText, value); }
    public string HeightText { get => _heightText; set => SetProperty(ref _heightText, value); }
    public bool Fullscreen { get => _fullscreen; set => SetProperty(ref _fullscreen, value); }
    public int Fps { get => _fps; set => SetProperty(ref _fps, value); }

    public bool EnableDX12
    {
        get => _enableDx12;
        set
        {
            if (!SetProperty(ref _enableDx12, value)) return;
            _dxPreferenceEdited = true;
            OnPropertyChanged(nameof(DX12Visible));
            OnPropertyChanged(nameof(DX12StatusText));
        }
    }

    private bool _dxPreferenceEdited;

    public bool EnableHDR
    {
        get => _enableHdr;
        set => SetProperty(ref _enableHdr, value);
    }

    public int MaxLuminance { get => _maxLuminance; set => SetProperty(ref _maxLuminance, value); }
    public int SceneLuminance { get => _sceneLuminance; set => SetProperty(ref _sceneLuminance, value); }
    public int UiLuminance { get => _uiLuminance; set => SetProperty(ref _uiLuminance, value); }
    public string HudAccent { get => _hudAccent; set => SetProperty(ref _hudAccent, value); }
    public string CustomArguments { get => _customArguments; set => SetProperty(ref _customArguments, value); }
    public bool UseCommandShell { get => _useCommandShell; set => SetProperty(ref _useCommandShell, value); }

    public GameSettingCapability Capabilities
    {
        get => _capabilities;
        private set
        {
            if (!SetProperty(ref _capabilities, value)) return;
            OnPropertyChanged(nameof(ResolutionVisible));
            OnPropertyChanged(nameof(FpsVisible));
            OnPropertyChanged(nameof(HDRVisible));
        }
    }

    public bool ResolutionVisible => Capabilities.HasFlag(GameSettingCapability.Resolution);
    public bool FpsVisible => Capabilities.HasFlag(GameSettingCapability.Fps);
    public bool HDRVisible => Capabilities.HasFlag(GameSettingCapability.GenshinHdr);
    public bool DX12Visible => EnableDX12 || _dxConfig?.SupportsDX12 == true;
    public string DX12StatusText => _dxConfig is null
        ? (EnableDX12 ? "已保存 DX12 选项，但暂时无法获取官方能力配置。" : "暂未获取到 DX12 能力配置。")
        : DX12Visible ? "当前游戏或 GPU 支持 DX12 启动参数。" : "当前游戏或 GPU 不支持 DX12。";
    public string PresetStatusText => $"当前游戏注册表画质：{SelectedPreset.DisplayName}";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
        }
    }

    public bool IsIdle => !IsBusy;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }

    public ICommand? BackCommand { get; set; }
    public ICommand RefreshCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand SelectHudAccentCommand { get; }
    public ICommand CancelCommand { get; }

    public async Task LoadAsync()
    {
        await RunAsync(async ct =>
        {
            _loading = true;
            RebuildGameOptions();
            var active = _activeBiz();
            SelectedGame = Games.FirstOrDefault(x => x.Id == active.Value) ?? Games.FirstOrDefault();
            _loading = false;
            LoadSelectedGame();
            await RefreshDxConfigCoreAsync(ct);
            StatusText = "已读取当前游戏的图形与启动设置。";
        });
    }

    public void Cancel()
    {
        _operation?.Cancel();
        _dxOperation?.Cancel();
    }

    private async Task SaveAsync()
    {
        await RunAsync(async ct =>
        {
            var biz = SelectedGame?.Biz ?? _activeBiz();
            var errors = new List<string>();
            if (ResolutionVisible)
            {
                string? resolutionError = null;
                bool validResolution = int.TryParse(WidthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) &&
                                        int.TryParse(HeightText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int height) &&
                                        _settings.TryWriteResolution(biz, new GameResolutionSetting(width, height, Fullscreen), out resolutionError);
                if (!validResolution)
                    errors.Add(resolutionError ?? "分辨率必须是有效的数字。范围为 320×200 到 16384×8640。");
            }

            if (FpsVisible && !_settings.TryWriteFps(biz, Fps, out var fpsError))
                errors.Add(fpsError ?? "帧率设置失败。");
            if (!_settings.TryWriteGraphicsPreset(biz, SelectedPreset.Id, out var presetError))
                errors.Add(presetError ?? "画质预设保存失败。");

            if (HDRVisible)
            {
                string? hdrError = null;
                bool validHdr = MaxLuminance is >= 300 and <= 2000 &&
                                SceneLuminance is >= 100 and <= 500 &&
                                UiLuminance is >= 150 and <= 550 &&
                                _settings.TryWriteGenshinHdr(biz,
                                    new GenshinHdrSettings(EnableHDR, MaxLuminance, SceneLuminance, UiLuminance), out hdrError);
                if (!validHdr)
                    errors.Add(hdrError ?? "HDR 亮度范围无效：峰值 300-2000，场景 100-500，界面 150-550。");
            }

            string arguments = CustomArguments.Trim();
            if (arguments.IndexOf('\0') >= 0 || arguments.Contains('\r') || arguments.Contains('\n'))
                errors.Add("自定义启动参数不能包含换行或控制字符。");
            else if (UseCommandShell && !CommandLineSafety.IsSafeForCommandShell(arguments))
                errors.Add("CMD 启动参数包含 shell 控制字符，请删除重定向、管道或变量展开符号。");

            if (errors.Count > 0) throw new InvalidDataException(string.Join("\n", errors.Distinct()));

            if (_dxPreferenceEdited) _session.Data.SetEnableDX12(biz.Value, EnableDX12);
            _session.Data.SetLaunchArguments(biz.Value, arguments);
            _session.Data.SetStartGameWithCommandShell(biz.Value, UseCommandShell);
            _profiles.Write(biz, HudAccent);
            LoadSelectedGame();
            await RefreshDxConfigCoreAsync(ct);
            StatusText = "图形与启动设置已保存，下次启动游戏时生效。";
        });
    }

    private void RebuildGameOptions()
    {
        string previous = SelectedGame?.Id ?? _activeBiz().Value;
        Games.Clear();
        foreach (var profile in GameProfiles.All)
        {
            foreach (var biz in profile.GetSupportedServers())
                Games.Add(new GraphicsGameOption(biz.Value, GameDisplayName(biz)));
        }
        SelectedGame = Games.FirstOrDefault(x => x.Id == previous) ?? Games.FirstOrDefault();
    }

    private void LoadSelectedGame()
    {
        var biz = SelectedGame?.Biz ?? _activeBiz();
        var snapshot = _settings.Read(biz);
        Capabilities = snapshot.Capabilities;
        var resolution = snapshot.Resolution ?? new GameResolutionSetting(1920, 1080, false);
        WidthText = resolution.Width.ToString(CultureInfo.InvariantCulture);
        HeightText = resolution.Height.ToString(CultureInfo.InvariantCulture);
        Fullscreen = resolution.IsFullScreen;
        Fps = snapshot.Fps ?? 60;
        if (snapshot.Hdr is { } hdr)
        {
            EnableHDR = hdr.Enabled;
            MaxLuminance = hdr.MaxLuminance;
            SceneLuminance = hdr.SceneLuminance;
            UiLuminance = hdr.UiLuminance;
        }
        else EnableHDR = false;

        string preset = _settings.ReadGraphicsPreset(biz);
        SelectedPreset = Presets.FirstOrDefault(x => x.Id == preset) ?? Presets[^1];
        var profile = _profiles.Read(biz);
        HudAccent = profile.HudAccent;
        CustomArguments = _session.Data.GetLaunchArguments(biz.Value);
        UseCommandShell = _session.Data.GetStartGameWithCommandShell(biz.Value);
        _dxConfig = null;
        _dxPreferenceEdited = false;
        SetProperty(ref _enableDx12, _session.Data.GetEnableDX12(biz.Value), nameof(EnableDX12));

        SelectedResolution = Resolutions.FirstOrDefault(x => x.Width == resolution.Width && x.Height == resolution.Height)
            ?? Resolutions.First(x => x.Id == "custom");
        OnPropertyChanged(nameof(PresetStatusText));
        OnPropertyChanged(nameof(DX12Visible));
        OnPropertyChanged(nameof(DX12StatusText));
    }

    private async Task RefreshDxConfigSilentlyAsync()
    {
        try
        {
            _dxOperation?.Cancel();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            _dxOperation = cancellation;
            await RefreshDxConfigCoreAsync(cancellation.Token);
        }
        catch { }
        finally { _dxOperation = null; }
    }

    private async Task RefreshDxConfigCoreAsync(CancellationToken ct)
    {
        var biz = SelectedGame?.Biz ?? _activeBiz();
        var config = await _dxConfigLoader(biz, ct);
        if (ct.IsCancellationRequested || (SelectedGame?.Biz ?? _activeBiz()).Value != biz.Value) return;
        _dxConfig = config;
        if (!_dxPreferenceEdited)
        {
            bool? preference = _session.Data.GetDX12Preference(biz.Value);
            SetProperty(ref _enableDx12, preference ?? config?.UseDX12ByDefault == true, nameof(EnableDX12));
        }
        OnPropertyChanged(nameof(DX12Visible));
        OnPropertyChanged(nameof(DX12StatusText));
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        IsBusy = true;
        ErrorText = string.Empty;
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) { StatusText = "操作已取消。"; }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
            StatusText = "保存失败，请检查输入后重试。";
        }
        finally
        {
            _operation = null;
            IsBusy = false;
        }
    }

    private static string GameDisplayName(GameBiz biz)
    {
        string game = GameProfiles.FindById(biz.Game)?.DisplayName ?? biz.Game;
        string server = biz.Server switch
        {
            "cn" => "国服",
            "global" => "国际服",
            "bilibili" => "B服",
            "os" => "美服",
            "jp" => "日服",
            "kr" => "韩服",
            "asia" => "亚服",
            _ => biz.Server,
        };
        return string.IsNullOrWhiteSpace(server) ? game : $"{game} · {server}";
    }
}
