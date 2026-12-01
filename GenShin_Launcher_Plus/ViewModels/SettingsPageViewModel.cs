using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;
using System.Collections.ObjectModel;
using System.Linq;
using GenShin_Launcher_Plus.Services;
using GenShin_Launcher_Plus.Service.IService;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.ViewModels
{
    public class SettingsPageViewModel : ObservableObject
    {
        private IUserDataService? _userDataService;
        private IRegistryService? _registryService;
        private readonly ISettingService _settingService;
        private readonly IUpdateService _updateService;
        private readonly Func<GameInstallService> _gameInstallServiceFactory;
        private readonly GameSettingsService _gameSettingsService = new();
        private CancellationTokenSource? _backgroundSelectionCts;
        private GameDXConfig? _dxConfig;

        public SettingsPageViewModel(
            int mode,
            ISettingService settingService,
            IUserDataService userDataService,
            IRegistryService registryService,
            IUpdateService updateService,
            Func<GameInstallService> gameInstallServiceFactory)
        {
            _settingService = settingService;
            _userDataService = userDataService;
            _registryService = registryService;
            _updateService = updateService;
            _gameInstallServiceFactory = gameInstallServiceFactory;
            _settingService.Initialize(this);
            _isGameMode = mode == 0;
            _flipViewSelectedIndex = mode == 0 ? 0 : 2;
            _navScreenshots = App.Current.DataModel.NavScreenshots;
            _navQQGroup = App.Current.DataModel.NavQQGroup;
            _navAbout = App.Current.DataModel.NavAbout;

            DeleteUserCommand = new RelayCommand(DeleteUser);
            SaveCurrentAccountCommand = new RelayCommand(SaveCurrentAccount);
            ApplySelectedAccountCommand = new RelayCommand(ApplySelectedAccount);
            SaveSettingsCommand = new RelayCommand(SaveSettings);
            SaveLangCommand = new RelayCommand(SaveAndRestart);
            ThisPageRemoveCommand = new RelayCommand(ThisPageRemove);
            ChooseGamePathCommand = new RelayCommand(ChooseGamePath);
            SwitchAccountCommand = new RelayCommand(() => FlipViewSelectedIndex = 1);
            SwitchGameSettingsCommand = new RelayCommand(() => FlipViewSelectedIndex = 0);
            SwitchThemeSettingsCommand = new RelayCommand(() => FlipViewSelectedIndex = 2);
            SwitchLanguageSettingsCommand = new RelayCommand(() => FlipViewSelectedIndex = 3);
            SwitchFunctionSettingsCommand = new RelayCommand(() => FlipViewSelectedIndex = 4);
            SwitchProgramSettingsTabCommand = new RelayCommand(() => FlipViewSelectedIndex = 5);
            CheckUpdateCommand = new RelayCommand(CheckUpdate);
            SaveBackgroundCommand = new RelayCommand(SaveBackground);
            SaveDisplaySizeCommand = new RelayCommand(SaveDisplaySize);
            RemoveDisplaySizeCommand = new RelayCommand(RemoveDisplaySize);
            SetMainBackgroundCommand = new RelayCommand(SetMainBackground);
            OpenApplicationFolderCommand = new RelayCommand(() => FileHelper.OpenUrl(Environment.CurrentDirectory));
            RecoverDefaultSizeCommand = new RelayCommand(RecoverDefaultSize);
            IsDailyBackgroundCommand = new RelayCommand(IsDailyBackground);
            SetAccentColorCommand = new RelayCommand<string>(SetAccentColor);
            SaveGameSettingsCommand = new RelayCommand(SaveGameSettings);
            SaveStartupSettingsCommand = new RelayCommand(SaveStartupSettings);
            RefreshGameSettingsCommand = new RelayCommand(RefreshGameSettings);
            ChooseThirdPartyToolCommand = new RelayCommand(ChooseThirdPartyTool);
            RefreshDX12Command = new AsyncRelayCommand(RefreshDXConfigAsync);

            SelectDialogBasicCommand = new RelayCommand(() => DialogTabIndex = 0);
            SelectDialogStartupCommand = new RelayCommand(() => DialogTabIndex = 1);
            SelectDialogBackgroundCommand = new RelayCommand(() => DialogTabIndex = 2);
            SelectDialogPackagesCommand = new RelayCommand(() => DialogTabIndex = 3);
            VerifyGameCommand = new AsyncRelayCommand(VerifyGameAsync);
            RepairGameCommand = new AsyncRelayCommand(RepairGameAsync);
            UninstallGameCommand = new AsyncRelayCommand(UninstallGameAsync);
            OpenInstallFolderCommand = new RelayCommand(OpenInstallFolder);
            ClearInstallPathCommand = new RelayCommand(ClearInstallPath);

            InstallAudioPackCommand = new RelayCommand<string>(InstallAudioPack);
            ToggleAudioPackCommand = new RelayCommand<AudioPackInfo>(ToggleAudioPack);
            _accentColorIndex = FindAccentColorIndex(App.Current.DataModel.AccentColor);
            _userLists = ReadAccountListForActiveBiz();
            _selectedAccount = _userLists.FirstOrDefault(x => x.IsCurrent) ?? _userLists.FirstOrDefault();
            if (_selectedAccount != null)
                _switchUser = _selectedAccount.UserName;
            RefreshAudioPacks();
            CustomBackgroundPath = App.Current.DataModel.GetCustomBackground(App.Current.DataModel.ActiveGame?.Id ?? "");
            RefreshGameSettings();
            _ = RefreshDXConfigAsync();
            _gamePortLists = SettingService.CreateGamePortList();
            _displaySizeLists = SettingService.CreateDisplaySizeList();
            UpdateResolutionPresetSelection();
            _gameWindowModeList = SettingService.CreateGameWindowModeList();

            GamePath = App.Current.DataModel.GetExactGamePath(App.Current.DataModel.ActiveGameBiz);
            _ = RefreshGameSizeAsync();
            TryAutoRecognizeGamePath();
        }

        private readonly bool _isGameMode;
        public bool IsGameMode => _isGameMode;
        public bool IsProgramMode => !_isGameMode;

        private bool _isPageEnabled = true;
        public bool IsPageEnabled { get => _isPageEnabled; set => SetProperty(ref _isPageEnabled, value); }

        public Visibility GameSettingsVisible => _isGameMode ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ProgramSettingsVisible => _isGameMode ? Visibility.Collapsed : Visibility.Visible;

        // Nav feature toggles
        private bool _navScreenshots;
        public bool NavScreenshots
        {
            get => _navScreenshots;
            set { _navScreenshots = value; App.Current.DataModel.NavScreenshots = value; OnPropertyChanged(); }
        }
        private bool _navQQGroup;
        public bool NavQQGroup
        {
            get => _navQQGroup;
            set { _navQQGroup = value; App.Current.DataModel.NavQQGroup = value; OnPropertyChanged(); }
        }
        private bool _navAbout;
        public bool NavAbout
        {
            get => _navAbout;
            set { _navAbout = value; App.Current.DataModel.NavAbout = value; OnPropertyChanged(); }
        }
        public Visibility NavScreenshotsVisible => _isGameMode ? Visibility.Collapsed : Visibility.Visible;

        // Language selection
        public List<LanguageListModel> LangList => App.Current.LangList;
        public int LangIndex
        {
            get
            {
                var code = LanguageService.Instance.CurrentLangCode;
                var list = App.Current.LangList;
                if (list == null) return 0;
                for (int i = 0; i < list.Count; i++)
                    if (list[i].LangFileName == code) return i;
                return 0;
            }
        }
        private string? _switchLang;
        public string? SwitchLang { get => _switchLang; set => SetProperty(ref _switchLang, value); }
        public ICommand SaveLangCommand { get; }

        private void SaveAndRestart()
        {
            if (!string.IsNullOrEmpty(SwitchLang))
                LanguageService.Instance.SwitchLanguage(SwitchLang);
            App.Current.DataModel.SaveDataToFile();
            App.Current.Language.RaiseAllChanged();
            ThisPageRemove();
        }

        public ISettingService SettingService => _settingService;
        public IUserDataService UserDataService => _userDataService!;
        public IRegistryService RegistryService => _registryService!;
        public LanguageModel languages => App.Current.Language;

        private string _settingTitleColor = "#FF272727";
        public string SettingTitleColor { get => _settingTitleColor; set => SetProperty(ref _settingTitleColor, value); }

        private void FlashSaveIndicator()
        {
            Task.Run(() =>
            {
                SettingTitleColor = "#FF0F7B0F";
                Thread.Sleep(1500);
                SettingTitleColor = "#FF272727";
            });
        }

        public string SettingsTitle => languages.SettingsTitle;

        // Current server display (read-only, managed by GameBiz selector)
        public int IsMihoyo
        {
            get
            {
                var biz = App.Current.DataModel.ActiveBiz;
                return biz.IsBilibili() ? 1 : biz.IsGlobalServer() ? 2 : 0;
            }
        }

        public string CurrentServerDisplay
        {
            get
            {
                var biz = App.Current.DataModel.ActiveBiz;
                if (biz.IsChinaServer()) return languages.GameClientTypePStr;
                if (biz.IsGlobalServer()) return languages.GameClientTypeMStr;
                if (biz.IsBilibili()) return languages.GameClientTypeBStr;
                return languages.GameClientTypeNullStr;
            }
        }

        private string _width = string.Empty;
        public string Width
        {
            get => _width;
            set
            {
                SetProperty(ref _width, value);
                if (int.TryParse(value, out int width) && width is >= 320 and <= 16384)
                    App.Current.DataModel.Width = width.ToString();
                UpdateResolutionPresetSelection();
                UpdateStartupResolutionFeedback();
            }
        }

        private string _height = string.Empty;
        public string Height
        {
            get => _height;
            set
            {
                SetProperty(ref _height, value);
                if (int.TryParse(value, out int height) && height is >= 200 and <= 8640)
                    App.Current.DataModel.Height = height.ToString();
                UpdateResolutionPresetSelection();
                UpdateStartupResolutionFeedback();
            }
        }

        private int _displaySizeIndex = -1;
        public int DisplaySizeIndex
        {
            get => _displaySizeIndex;
            set
            {
                if (!SetProperty(ref _displaySizeIndex, value) || value < 0 || _displaySizeLists == null || value >= _displaySizeLists.Count) return;
                var preset = _displaySizeLists[value];
                if (preset.IsNull) return;
                Width = preset.Width;
                Height = preset.Height;
            }
        }

        private string _gamePath = string.Empty;
        public string GamePath
        {
            get => _gamePath;
            set
            {
                App.Current.DataModel.GamePath = value;
                if (SetProperty(ref _gamePath, value))
                {
                    OnPropertyChanged(nameof(GamePathVisible));
                    OnPropertyChanged(nameof(CanManageInstalledGame));
                    OnPropertyChanged(nameof(GameSizeText));
                }
            }
        }

        // === Secondary game-settings dialog ===
        private int _dialogTabIndex;
        public int DialogTabIndex
        {
            get => _dialogTabIndex;
            set => SetProperty(ref _dialogTabIndex, Math.Clamp(value, 0, 3));
        }

        public string CurrentGameDisplayName =>
            App.Current.DataModel.ActiveGame?.DisplayName ?? "HoYoPlay";

        public string CurrentGameIconPath =>
            App.Current.DataModel.ActiveGame?.IconPath ?? "/Images/genshin_icon.png";

        public bool GamePathVisible => !string.IsNullOrWhiteSpace(GamePath);

        public bool CanManageInstalledGame =>
            !string.IsNullOrWhiteSpace(GamePath) && Directory.Exists(GamePath);

        private string _gameSizeText = "—";
        public string GameSizeText
        {
            get => _gameSizeText;
            private set => SetProperty(ref _gameSizeText, value);
        }

        public bool ShowGameNews
        {
            get => App.Current.DataModel.GetShowGameAnnouncement(App.Current.DataModel.ActiveGameBiz);
            set
            {
                if (value == ShowGameNews) return;
                App.Current.DataModel.SetShowGameAnnouncement(App.Current.DataModel.ActiveGameBiz, value);
                OnPropertyChanged();
                App.Current.ThisMainWindow?.ViewModel.RefreshGameSelector(reloadBackground: false);
            }
        }

        public bool DisableGameNoticeRedHot
        {
            get => App.Current.DataModel.GetDisableGameNoticeRedHot(App.Current.DataModel.ActiveGameBiz);
            set
            {
                if (value == DisableGameNoticeRedHot) return;
                App.Current.DataModel.SetDisableGameNoticeRedHot(App.Current.DataModel.ActiveGameBiz, value);
                OnPropertyChanged();
            }
        }

        public sealed record DownloadModeOption(string Value, string DisplayName);

        public IReadOnlyList<DownloadModeOption> DownloadModeOptions { get; } = new List<DownloadModeOption>
        {
            new("Auto", "自动（跟随官方）"),
            new("Chunk", "分片下载"),
            new("Patch", "差分优先"),
            new("CompressedPackage", "压缩包"),
            new("SingleFile", "单文件"),
        };

        public string SelectedDownloadMode
        {
            get => App.Current.DataModel.GetDownloadMode(App.Current.DataModel.ActiveGameBiz);
            set
            {
                App.Current.DataModel.SetDownloadMode(App.Current.DataModel.ActiveGameBiz, value);
                OnPropertyChanged();
            }
        }

        public int DownloadRateLimitKB
        {
            get => (int)Math.Min(int.MaxValue, App.Current.DataModel.DownloadRateLimitBytesPerSecond / 1024);
            set
            {
                App.Current.DataModel.DownloadRateLimitBytesPerSecond = Math.Max(0, (long)value * 1024);
                OnPropertyChanged();
            }
        }

        public bool EnableHardLinkReuse
        {
            get => App.Current.DataModel.EnableHardLinkReuse;
            set { App.Current.DataModel.EnableHardLinkReuse = value; OnPropertyChanged(); }
        }

        public bool EnableResourceBlacklist
        {
            get => App.Current.DataModel.EnableResourceBlacklist;
            set { App.Current.DataModel.EnableResourceBlacklist = value; OnPropertyChanged(); }
        }

        // === B2 game-specific settings and launch options ===
        private string _gameSettingWidth = "";
        public string GameSettingWidth { get => _gameSettingWidth; set => SetProperty(ref _gameSettingWidth, value); }
        private string _gameSettingHeight = "";
        public string GameSettingHeight { get => _gameSettingHeight; set => SetProperty(ref _gameSettingHeight, value); }
        private bool _gameSettingFullscreen;
        public bool GameSettingFullscreen { get => _gameSettingFullscreen; set => SetProperty(ref _gameSettingFullscreen, value); }
        private int _gameSettingFps = 60;
        public int GameSettingFps { get => _gameSettingFps; set => SetProperty(ref _gameSettingFps, value); }
        private int _gameSettingVoiceLanguage;
        public int GameSettingVoiceLanguage { get => _gameSettingVoiceLanguage; set => SetProperty(ref _gameSettingVoiceLanguage, value); }
        public IReadOnlyList<int> GameSettingFpsOptions { get; } = new[] { 30, 60, 120 };
        public IReadOnlyList<string> GameVoiceLanguageOptions { get; } = new[] { "中文", "English", "日本語", "한국어" };
        private GameSettingCapability _gameSettingCapabilities;
        public GameSettingCapability GameSettingCapabilities
        {
            get => _gameSettingCapabilities;
            private set
            {
                if (SetProperty(ref _gameSettingCapabilities, value))
                {
                    OnPropertyChanged(nameof(GameResolutionVisible));
                    OnPropertyChanged(nameof(GameFpsVisible));
                    OnPropertyChanged(nameof(GameVoiceVisible));
                    OnPropertyChanged(nameof(GenshinHdrVisible));
                }
            }
        }
        public bool GameResolutionVisible => GameSettingCapabilities.HasFlag(GameSettingCapability.Resolution);
        public bool GameFpsVisible => GameSettingCapabilities.HasFlag(GameSettingCapability.Fps);
        public bool GameVoiceVisible => GameSettingCapabilities.HasFlag(GameSettingCapability.VoiceLanguage);
        public bool GenshinHdrVisible => GameSettingCapabilities.HasFlag(GameSettingCapability.GenshinHdr);

        private string _thirdPartyToolPath = "";
        public string ThirdPartyToolPath
        {
            get => _thirdPartyToolPath;
            set
            {
                App.Current.DataModel.SetThirdPartyToolPath(App.Current.DataModel.ActiveGameBiz, value);
                SetProperty(ref _thirdPartyToolPath, value);
            }
        }
        private bool _useThirdPartyTool;
        public bool UseThirdPartyTool
        {
            get => _useThirdPartyTool;
            set
            {
                App.Current.DataModel.SetUseThirdPartyTool(App.Current.DataModel.ActiveGameBiz, value);
                SetProperty(ref _useThirdPartyTool, value);
                OnPropertyChanged(nameof(ThirdPartyToolEnabled));
            }
        }
        public bool ThirdPartyToolEnabled => UseThirdPartyTool;
        private bool _startGameWithCommandShell;
        public bool StartGameWithCommandShell
        {
            get => _startGameWithCommandShell;
            set
            {
                App.Current.DataModel.SetStartGameWithCommandShell(App.Current.DataModel.ActiveGameBiz, value);
                SetProperty(ref _startGameWithCommandShell, value);
            }
        }
        private string _launchArguments = "";
        public string LaunchArguments
        {
            get => _launchArguments;
            set
            {
                App.Current.DataModel.SetLaunchArguments(App.Current.DataModel.ActiveGameBiz, value);
                SetProperty(ref _launchArguments, value);
            }
        }
        private bool _enableDX12;
        public bool EnableDX12
        {
            get => _enableDX12;
            set
            {
                App.Current.DataModel.SetEnableDX12(App.Current.DataModel.ActiveGameBiz, value);
                SetProperty(ref _enableDX12, value);
            }
        }
        public bool DX12Visible => _enableDX12 || _dxConfig?.SupportsDX12 == true;
        public string DX12StatusText => _dxConfig == null
            ? (_enableDX12 ? "DX12 已启用，但能力配置离线；本次启动不追加未知参数" : "DX12 能力未获取")
            : DX12Visible ? "该游戏支持 DX12 启动参数" : "当前游戏或 GPU 不支持 DX12";
        private bool _enableGenshinHDR;
        public bool EnableGenshinHDR
        {
            get => _enableGenshinHDR;
            set
            {
                App.Current.DataModel.SetEnableGenshinHDR(App.Current.DataModel.ActiveGameBiz, value);
                SetProperty(ref _enableGenshinHDR, value);
            }
        }
        private string _hdrMaxLuminance = "1000";
        public string HdrMaxLuminance { get => _hdrMaxLuminance; set => SetProperty(ref _hdrMaxLuminance, value); }
        private string _hdrSceneLuminance = "300";
        public string HdrSceneLuminance { get => _hdrSceneLuminance; set => SetProperty(ref _hdrSceneLuminance, value); }
        private string _hdrUiLuminance = "350";
        public string HdrUiLuminance { get => _hdrUiLuminance; set => SetProperty(ref _hdrUiLuminance, value); }
        public ICommand SaveGameSettingsCommand { get; }
        public ICommand SaveStartupSettingsCommand { get; }
        private string _startupSettingsStatus = "";
        public string StartupSettingsStatus { get => _startupSettingsStatus; private set => SetProperty(ref _startupSettingsStatus, value); }
        private bool HasValidStartupResolution => int.TryParse(Width, out int width) && width is >= 320 and <= 16384 &&
            int.TryParse(Height, out int height) && height is >= 200 and <= 8640;

        private void UpdateStartupResolutionFeedback()
            => StartupSettingsStatus = HasValidStartupResolution ? "" : "请输入有效分辨率：宽度 320–16384，高度 200–8640。";

        private void UpdateResolutionPresetSelection()
        {
            int index = _displaySizeLists?.FindIndex(x => !x.IsNull && x.Width == Width && x.Height == Height) ?? -1;
            if (_displaySizeIndex == index) return;
            _displaySizeIndex = index;
            OnPropertyChanged(nameof(DisplaySizeIndex));
        }

        private void SaveStartupSettings()
        {
            if (!HasValidStartupResolution) { UpdateStartupResolutionFeedback(); return; }
            if (UseThirdPartyTool && !File.Exists(ThirdPartyToolPath))
            {
                StartupSettingsStatus = "请选择有效的第三方启动工具，或关闭第三方工具选项。";
                return;
            }
            App.Current.DataModel.SaveDataToFile();
            StartupSettingsStatus = "启动设置已保存，下次启动游戏时生效。";
        }
        public ICommand RefreshGameSettingsCommand { get; }
        public ICommand ChooseThirdPartyToolCommand { get; }
        public ICommand RefreshDX12Command { get; }

        private string? _switchUser;
        public string? SwitchUser
        {
            get => _switchUser;
            set
            {
                var normalized = value ?? string.Empty;
                App.Current.DataModel.SwitchUser = normalized;
                SetProperty(ref _switchUser, string.IsNullOrEmpty(normalized) ? null : normalized);
                SelectedAccount = string.IsNullOrEmpty(normalized)
                    ? null
                    : UserLists?.FirstOrDefault(x => x.UserName == normalized) ?? SelectedAccount;
            }
        }

        private UserListModel? _selectedAccount;
        public UserListModel? SelectedAccount
        {
            get => _selectedAccount;
            set
            {
                if (SetProperty(ref _selectedAccount, value) && value != null)
                {
                    _switchUser = value.UserName;
                    OnPropertyChanged(nameof(SwitchUser));
                    AccountName = value.DisplayName;
                }
            }
        }

        private string _accountName = string.Empty;
        public string AccountName { get => _accountName; set => SetProperty(ref _accountName, value); }

        private bool _isPopup;
        public bool IsPopup
        {
            get => _isPopup;
            set { App.Current.DataModel.IsPopup = value; SetProperty(ref _isPopup, value); }
        }

        private ushort _fullSize;
        public ushort FullSize
        {
            get => _fullSize;
            set { App.Current.DataModel.FullSize = value; SetProperty(ref _fullSize, value); }
        }

        private bool _useXunkongWallpaper;
        public bool UseXunkongWallpaper
        {
            get => _useXunkongWallpaper;
            set { App.Current.DataModel.UseXunkongWallpaper = value; SetProperty(ref _useXunkongWallpaper, value); }
        }

        private bool _isRunThenClose;
        public bool IsRunThenClose
        {
            get => _isRunThenClose;
            set { App.Current.DataModel.IsRunThenClose = value; SetProperty(ref _isRunThenClose, value); }
        }

        private string _customBackgroundPath = string.Empty;
        public string CustomBackgroundPath
        {
            get => _customBackgroundPath;
            set => SetProperty(ref _customBackgroundPath, value);
        }

        // === Background Browser ===
        public class BackgroundItem
        {
            public string Id { get; set; }
            public string ThumbnailUrl { get; set; }
            public string DisplayUrl { get; set; }
            public bool IsVideo { get; set; }
            public string Label { get; set; }
            public Visibility VideoIndicatorVisible => IsVideo ? Visibility.Visible : Visibility.Collapsed;
        }

        private ObservableCollection<BackgroundItem> _backgroundItems = new();
        public ObservableCollection<BackgroundItem> BackgroundItems
        {
            get => _backgroundItems;
            set => SetProperty(ref _backgroundItems, value);
        }

        private int _selectedBackgroundIndex = -1;
        public int SelectedBackgroundIndex
        {
            get => _selectedBackgroundIndex;
            set
            {
                if (SetProperty(ref _selectedBackgroundIndex, value) && value >= 0)
                {
                    _ = ApplyBackgroundAsync(value);
                }
            }
        }

        private bool _isLoadingBackgrounds;
        public bool IsLoadingBackgrounds
        {
            get => _isLoadingBackgrounds;
            set => SetProperty(ref _isLoadingBackgrounds, value);
        }

        public ICommand RefreshBackgroundsCommand => new AsyncRelayCommand(LoadBackgroundsAsync);
        public ICommand ChooseCustomBackgroundCommand => new RelayCommand(ChooseCustomBackground);

        private async Task LoadBackgroundsAsync()
        {
            var profile = App.Current.DataModel.ActiveGame;
            if (profile == null) return;
            IsLoadingBackgrounds = true;
            BackgroundService.ClearApiCache(); // force fresh fetch on manual refresh
            try
            {
                var bgs = await BackgroundService.FetchBackgroundsAsync(profile);
                var items = new ObservableCollection<BackgroundItem>();
                for (int i = 0; i < bgs.Count; i++)
                {
                    var bg = bgs[i];
                    string thumb = bg.Background?.Url ?? bg.Icon?.Url ?? "";
                    string label = bg.IsVideo ? "Video" : $"Image {i + 1}";
                    items.Add(new BackgroundItem
                    {
                        Id = bg.Id,
                        ThumbnailUrl = thumb,
                        DisplayUrl = thumb,
                        IsVideo = bg.IsVideo,
                        Label = label,
                    });
                }
                BackgroundItems = items;

                // Highlight the currently selected one
                string selectedId = App.Current.DataModel.GetSelectedBackgroundId(profile.Id);
                if (!string.IsNullOrEmpty(selectedId))
                {
                    for (int i = 0; i < items.Count; i++)
                        if (items[i].Id == selectedId) { SelectedBackgroundIndex = i; break; }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to load backgrounds: " + ex.Message, "Background");
            }
            IsLoadingBackgrounds = false;
        }

        private async Task ApplyBackgroundAsync(int index)
        {
            if (index < 0 || index >= BackgroundItems.Count) return;
            var profile = App.Current.DataModel.ActiveGame;
            if (profile == null) return;
            var item = BackgroundItems[index];
            _backgroundSelectionCts?.Cancel();
            var selection = new CancellationTokenSource();
            _backgroundSelectionCts = selection;
            var token = selection.Token;

            try
            {
                // Clear any custom background
                App.Current.DataModel.SetCustomBackground(profile.Id, "");
                App.Current.DataModel.SetSelectedBackgroundId(profile.Id, item.Id);

                var selected = (await BackgroundService.FetchBackgroundsAsync(profile, App.Current.DataModel.ActiveGameBiz, token))
                    .FirstOrDefault(b => b.Id == item.Id);
                string url = item.IsVideo
                    ? selected?.Video?.Url
                    : item.DisplayUrl;

                if (!string.IsNullOrEmpty(url))
                {
                    string? cached = await BackgroundService.CacheBackgroundFileAsync(url, profile.Id, token);
                    if (!string.IsNullOrEmpty(cached))
                    {
                        if (item.IsVideo)
                        {
                            string? themePath = null;
                            if (!string.IsNullOrEmpty(selected?.Theme?.Url))
                                themePath = await BackgroundService.CacheBackgroundFileAsync(selected.Theme.Url, profile.Id, token);

                            string? fallbackPath = null;
                            if (!string.IsNullOrEmpty(selected?.Background?.Url))
                                fallbackPath = await BackgroundService.CacheBackgroundFileAsync(selected.Background.Url, profile.Id, token);

                            string playbackPath = await BackgroundService.PreparePlayableVideoAsync(cached, profile.Id, selected?.Video?.Url, token);
                            token.ThrowIfCancellationRequested();
                            if (App.Current.DataModel.ActiveGame?.Id != profile.Id ||
                                App.Current.DataModel.GetSelectedBackgroundId(profile.Id) != item.Id)
                                return;
                            App.Current.ThisMainWindow.SetBackgroundVideo(playbackPath, themePath, fallbackPath);
                            BackgroundService.CleanupUnusedBackgroundCache(profile.Id, new[] { cached, themePath, fallbackPath, playbackPath });
                        }
                        else
                        {
                            token.ThrowIfCancellationRequested();
                            if (App.Current.DataModel.ActiveGame?.Id != profile.Id ||
                                App.Current.DataModel.GetSelectedBackgroundId(profile.Id) != item.Id)
                                return;
                            App.Current.ThisMainWindow.SetBackgroundImage(cached);
                            BackgroundService.CleanupUnusedBackgroundCache(profile.Id, new[] { cached });
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Logger.Warn("Failed to apply background: " + ex.Message, "Background");
            }
            finally
            {
                if (ReferenceEquals(_backgroundSelectionCts, selection))
                    _backgroundSelectionCts = null;
                selection.Dispose();
            }
        }

        private void ChooseCustomBackground()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Image & Video Files (*.png;*.jpg;*.webp;*.mp4;*.mkv;*.webm)|*.png;*.jpg;*.webp;*.mp4;*.mkv;*.webm",
                Title = languages.ChooseBgDialogTitle
            };
            if (dialog.ShowDialog() == true)
            {
                var profile = App.Current.DataModel.ActiveGame;
                if (profile == null) return;

                // Clear API background selection
                App.Current.DataModel.SetSelectedBackgroundId(profile.Id, "");
                App.Current.DataModel.SetCustomBackground(profile.Id, dialog.FileName);
                CustomBackgroundPath = dialog.FileName;
                _backgroundSelectionCts?.Cancel();

                if (BackgroundService.IsVideoFile(dialog.FileName))
                {
                    string selectedPath = dialog.FileName;
                    var selection = new CancellationTokenSource();
                    _backgroundSelectionCts = selection;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            string playbackPath = await BackgroundService.PreparePlayableVideoAsync(
                                selectedPath, profile.Id, selectedPath, selection.Token);
                            selection.Token.ThrowIfCancellationRequested();
                            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                            {
                                if (!selection.IsCancellationRequested &&
                                    App.Current.DataModel.ActiveGame?.Id == profile.Id &&
                                    App.Current.DataModel.GetCustomBackground(profile.Id) == selectedPath)
                                    App.Current.ThisMainWindow.SetBackgroundVideo(playbackPath);
                            });
                        }
                        catch (OperationCanceledException) when (selection.IsCancellationRequested) { }
                        catch (Exception ex)
                        {
                            Logger.Warn("Failed to prepare custom background video: " + ex.Message, "Background");
                        }
                        finally
                        {
                            if (ReferenceEquals(_backgroundSelectionCts, selection))
                                _backgroundSelectionCts = null;
                            selection.Dispose();
                        }
                    });
                }
                else
                {
                    _backgroundSelectionCts = null;
                    App.Current.ThisMainWindow.SetBackgroundImage(dialog.FileName);
                }
            }
        }

        private bool _isCloseUpdate;
        public bool IsCloseUpdate
        {
            get => _isCloseUpdate;
            set { App.Current.DataModel.IsCloseUpdate = value; SetProperty(ref _isCloseUpdate, value); }
        }

        private int _flipViewSelectedIndex;
        public int FlipViewSelectedIndex { get => _flipViewSelectedIndex; set => SetProperty(ref _flipViewSelectedIndex, value); }

        private List<UserListModel> _userLists;
        public List<UserListModel> UserLists { get => _userLists; set => SetProperty(ref _userLists, value); }

        private List<GamePortListModel> _gamePortLists;
        public List<GamePortListModel> GamePortLists => _gamePortLists;

        private List<DisplaySizeListModel>? _displaySizeLists;
        public List<DisplaySizeListModel>? DisplaySizeLists
        {
            get => _displaySizeLists ?? new List<DisplaySizeListModel>
            {
                new() { SizeName = languages.NoSavedPresets, IsNull = true }
            };
            set { SetProperty(ref _displaySizeLists, value); UpdateResolutionPresetSelection(); }
        }

        private List<GameWindowModeListModel> _gameWindowModeList;
        public List<GameWindowModeListModel> GameWindowModeList => _gameWindowModeList;

        public string SwitchSize { set => SettingService.SetDisplaySelectedValue(value, this); }

        // --- Commands ---
        public ICommand DeleteUserCommand { get; }
        public ICommand SaveCurrentAccountCommand { get; }
        public ICommand ApplySelectedAccountCommand { get; }
        public ICommand SaveSettingsCommand { get; }
        public ICommand ThisPageRemoveCommand { get; }
        public ICommand ChooseGamePathCommand { get; }
        public ICommand SwitchAccountCommand { get; }
        public ICommand SwitchGameSettingsCommand { get; }
        public ICommand SwitchProgramSettingCommand { get; }
        public ICommand SwitchFunctionSettingsCommand { get; }
        public ICommand SwitchThemeSettingsCommand { get; }
        public ICommand SwitchLanguageSettingsCommand { get; }
        public ICommand SwitchProgramSettingsTabCommand { get; }
        public ICommand CheckUpdateCommand { get; }
        public ICommand SaveBackgroundCommand { get; }
        public ICommand SaveDisplaySizeCommand { get; }
        public ICommand RemoveDisplaySizeCommand { get; }
        public ICommand SetMainBackgroundCommand { get; }
        public ICommand OpenApplicationFolderCommand { get; }
        public ICommand RecoverDefaultSizeCommand { get; }
        public ICommand IsDailyBackgroundCommand { get; }
        public ICommand SelectDialogBasicCommand { get; }
        public ICommand SelectDialogStartupCommand { get; }
        public ICommand SelectDialogBackgroundCommand { get; }
        public ICommand SelectDialogPackagesCommand { get; }
        public ICommand VerifyGameCommand { get; }
        public ICommand RepairGameCommand { get; }
        public ICommand UninstallGameCommand { get; }
        public ICommand OpenInstallFolderCommand { get; }
        public ICommand ClearInstallPathCommand { get; }

        private void ChooseGamePath()
        {
            var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = languages.GameDirMsg,
                ShowNewFolderButton = false
            };
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                GamePath = dialog.SelectedPath;
                RefreshAudioPacks();
                _ = RefreshGameSizeAsync();
            }
        }

        public async Task RefreshGameSizeAsync()
        {
            var path = GamePath;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                GameSizeText = "—";
                return;
            }

            GameSizeText = "计算中…";
            try
            {
                var bytes = await Task.Run(() => GetDirectorySize(path));
                if (string.Equals(path, GamePath, StringComparison.OrdinalIgnoreCase))
                    GameSizeText = $"{bytes / (1024d * 1024d * 1024d):0.00}GB";
            }
            catch (Exception ex)
            {
                Logger.Debug($"Unable to calculate game size: {ex.Message}", "GameSettings");
                GameSizeText = "—";
            }
        }

        private static long GetDirectorySize(string root)
        {
            long total = 0;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory))
                    {
                        try { total += new FileInfo(file).Length; } catch { }
                    }
                    foreach (var child in Directory.EnumerateDirectories(directory))
                        pending.Push(child);
                }
                catch { }
            }
            return total;
        }

        private void OpenInstallFolder()
        {
            if (CanManageInstalledGame)
                FileHelper.OpenUrl(GamePath);
        }

        private void ClearInstallPath()
        {
            if (string.IsNullOrWhiteSpace(GamePath)) return;
            if (!DialogHelper.ShowYesNo("仅移除启动器中的安装目录记录，不会删除游戏文件。是否继续？", languages.TipsStr ?? "提示"))
                return;

            App.Current.DataModel.SetGamePath(App.Current.DataModel.ActiveGameBiz, string.Empty);
            GamePath = string.Empty;
            GameSizeText = "—";
            App.Current.ThisMainWindow.ViewModel.RefreshGameSelector(reloadBackground: false);
        }

        private async Task VerifyGameAsync()
        {
            var gameBiz = App.Current.DataModel.ActiveGameBiz;
            var installPath = App.Current.DataModel.GetExactGamePath(gameBiz);
            if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
            {
                DialogHelper.ShowWarning(languages.PathErrorMessageStr, languages.Error);
                return;
            }

            try
            {
                var service = _gameInstallServiceFactory();
                var issues = await service.VerifyGameResourcesAsync(gameBiz, installPath);
                if (service.State != GameInstallState.Finished) return;
                if (issues.Count == 0)
                    DialogHelper.ShowInfo("资源校验完成，未发现异常文件。", languages.TipsStr);
                else if (DialogHelper.ShowYesNo($"资源校验完成，发现 {issues.Count} 个异常文件。是否立即修复？", languages.TipsStr))
                    await RepairGameAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Game verification failed: {ex.Message}", "GameSettings");
                DialogHelper.ShowWarning($"资源校验失败：{ex.Message}", languages.Error ?? "错误");
            }
        }

        private async Task RepairGameAsync()
        {
            var gameBiz = App.Current.DataModel.ActiveGameBiz;
            var installPath = App.Current.DataModel.GetExactGamePath(gameBiz);
            if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
            {
                DialogHelper.ShowWarning(languages.PathErrorMessageStr, languages.Error);
                return;
            }

            try
            {
                var service = _gameInstallServiceFactory();
                await service.RepairGameAsync(gameBiz, installPath);
                if (service.State == GameInstallState.Finished)
                {
                    DialogHelper.ShowInfo("资源修复完成。", languages.TipsStr);
                    await RefreshGameSizeAsync();
                    await App.Current.ThisMainWindow.ViewModel.RefreshGameStateAsync();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Game repair failed: {ex.Message}", "GameSettings");
                DialogHelper.ShowWarning($"资源修复失败：{ex.Message}", languages.Error ?? "错误");
            }
        }

        private async Task UninstallGameAsync()
        {
            var gameBiz = App.Current.DataModel.ActiveGameBiz;
            var installPath = App.Current.DataModel.GetExactGamePath(gameBiz);
            if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) return;
            if (!DialogHelper.ShowYesNo(
                    "将卸载该服务器的游戏文件；截图会先备份到启动器 Config\\UninstallBackups。是否继续？",
                    languages.TipsStr ?? "提示"))
                return;

            try
            {
                var service = App.Current.Services.GetRequiredService<GameUninstallService>();
                var result = await service.UninstallAsync(gameBiz, installPath,
                    new GameUninstallOptions(BackupScreenshots: true));
                GamePath = string.Empty;
                GameSizeText = "—";
                var suffix = string.IsNullOrWhiteSpace(result.ScreenshotBackupPath)
                    ? ""
                    : $"\n截图备份：{result.ScreenshotBackupPath}";
                DialogHelper.ShowInfo($"卸载完成。{suffix}", languages.TipsStr ?? "提示");
                App.Current.ThisMainWindow.ViewModel.RefreshGameSelector(reloadBackground: false);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Uninstall failed: {ex.Message}", "GameSettings");
                DialogHelper.ShowWarning($"卸载失败：{ex.Message}", languages.Error ?? "错误");
            }
        }

        private void TryAutoRecognizeGamePath()
        {
            if (!_isGameMode) return;

            var biz = App.Current.DataModel.ActiveBiz;
            var game = App.Current.DataModel.ActiveGame;
            if (game == null) return;
            if (IsGamePathValid(GamePath, game, biz)) return;

            var result = GameSearchService.FindGame(game, biz.Server);
            if (result == null) return;

            var gameBiz = $"{game.Id}_{result.Server}";
            App.Current.DataModel.ActiveGameBiz = gameBiz;
            GamePath = result.Path;
            App.Current.DataModel.SetGamePath(gameBiz, result.Path);
            App.Current.DataModel.SaveDataToFile();
            App.Current.ThisMainWindow.ViewModel.RefreshGameSelector();
            RefreshAudioPacks();
            Logger.Info($"Auto recognized game path: {result.Path} for {gameBiz}", "Settings");
        }

        private static bool IsGamePathValid(string? gamePath, GameProfile game, GameBiz biz)
        {
            if (string.IsNullOrWhiteSpace(gamePath)) return false;
            var exe = GameStateService.GetConfiguredExecutableName(gamePath) ?? game.GetExeName(biz);
            return File.Exists(Path.Combine(gamePath, exe));
        }

        // === Audio Language Pack Management ===
        private List<AudioPackInfo> _audioPacks = new();
        public List<AudioPackInfo> AudioPacks { get => _audioPacks; set { SetProperty(ref _audioPacks, value); OnPropertyChanged(nameof(AudioPackDisplayText)); } }

        public string AudioPackDisplayText
        {
            get
            {
                if (AudioPacks.Count == 0) return "未检测到游戏目录";
                var installed = AudioPacks.Where(p => p.IsInstalled).Select(p => p.DisplayName);
                return installed.Any() ? string.Join(", ", installed) : "无已安装音频包";
            }
        }

        private string _audioPackStatusText = "";
        public string AudioPackStatusText { get => _audioPackStatusText; set => SetProperty(ref _audioPackStatusText, value); }

        private bool _isAudioDownloading;
        public bool IsAudioDownloading { get => _isAudioDownloading; set { SetProperty(ref _isAudioDownloading, value); OnPropertyChanged(nameof(AudioPackPanelEnabled)); } }
        public bool AudioPackPanelEnabled => !IsAudioDownloading;

        public ICommand InstallAudioPackCommand { get; }
        public ICommand ToggleAudioPackCommand { get; }

        private GameInstallService? _audioInstallService;
        public GameInstallService AudioInstallService => _audioInstallService ??= _gameInstallServiceFactory();

        private int _audioScanVersion;

        public async void RefreshAudioPacks()
        {
            int scan = ++_audioScanVersion;
            var data = App.Current.DataModel;
            var biz = data.ActiveBiz;
            var path = data.GetExactGamePath(biz.Value);
            var profile = data.ActiveGame;
            AudioPacks = new List<AudioPackInfo>();
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                var packs = await Task.Run(async () =>
                {
                    if (!Directory.Exists(path)) return new List<AudioPackInfo>();
                    var config = await HoYoPlayApiService.GetGameConfigAsync(biz.Value).ConfigureAwait(false);
                    return GameInstallService.GetAudioPackStatus(path, profile, biz, config);
                });
                if (scan != _audioScanVersion || data.ActiveGameBiz != biz.Value) return;
                var selected = data.GetSelectedAudioLanguages(biz.Value);
                bool hasSelection = data.HasSelectedAudioLanguages(biz.Value);
                foreach (var pack in packs)
                    pack.IsSelected = hasSelection ? selected.Contains(pack.Field, StringComparer.OrdinalIgnoreCase) : pack.IsInstalled;
                AudioPacks = packs;
            }
            catch (Exception ex) { Logger.Debug($"语音包检测失败：{ex.Message}", "Settings"); }
        }

        private void ToggleAudioPack(AudioPackInfo? pack)
        {
            if (pack == null) return;
            pack.IsSelected = !pack.IsSelected;
            App.Current.DataModel.SetSelectedAudioLanguages(
                App.Current.DataModel.ActiveGameBiz,
                AudioPacks.Where(x => x.IsSelected).Select(x => x.Field));
            OnPropertyChanged(nameof(AudioPacks));
            _ = App.Current.ThisMainWindow?.ViewModel.RefreshGameStateAsync();
        }

        private async void InstallAudioPack(string? audioField)
        {
            if (string.IsNullOrEmpty(audioField)) return;
            var gameBiz = App.Current.DataModel.ActiveGameBiz;
            var installPath = App.Current.DataModel.GetExactGamePath(gameBiz);
            if (string.IsNullOrEmpty(installPath)) { DialogHelper.ShowWarning("请先设置游戏目录", languages.TipsStr); return; }

            App.Current.DataModel.SetSelectedAudioLanguages(
                gameBiz,
                AudioPacks.Where(x => x.IsSelected || string.Equals(x.Field, audioField, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Field));
            _ = App.Current.ThisMainWindow?.ViewModel.RefreshGameStateAsync();
            IsAudioDownloading = true;
            AudioPackStatusText = $"正在下载 {audioField} 音频包...";
            try
            {
                _audioInstallService = _gameInstallServiceFactory();
                OnPropertyChanged(nameof(AudioInstallService));
                await _audioInstallService.DownloadAudioPackAsync(gameBiz, installPath, audioField);
                if (_audioInstallService.State == GameInstallState.Finished)
                {
                    AudioPackStatusText = $"{audioField} 音频包安装完成";
                    RefreshAudioPacks();
                }
                else if (_audioInstallService.State == GameInstallState.Error)
                {
                    AudioPackStatusText = $"安装失败: {_audioInstallService.ErrorText}";
                }
            }
            catch (Exception ex)
            {
                AudioPackStatusText = $"安装失败: {ex.Message}";
                Logger.Error($"Audio pack install failed: {ex}", "Settings");
            }
            finally
            {
                IsAudioDownloading = false;
            }
        }

        private void SaveDisplaySize()
        {
            if (HasValidStartupResolution)
            {
                SettingService.SaveDisplaySizeToList(this, Width, Height);
                StartupSettingsStatus = "分辨率预设已保存。";
            }
            else UpdateStartupResolutionFeedback();
        }

        private void RemoveDisplaySize()
        {
            if (DisplaySizeLists != null && DisplaySizeIndex >= 0)
            {
                SettingService.RemoveDisplaySizeToList(this);
                DialogHelper.ShowInfo(languages.RemoveResolutionSuccess, languages.TipsStr);
            }
            else DialogHelper.ShowWarning(languages.NoPresetSelected, languages.Error);
        }

        private void RecoverDefaultSize()
        {
            double w = SystemParameters.PrimaryScreenWidth * 0.5;
            double h = SystemParameters.PrimaryScreenHeight * 0.5;
            App.Current.ThisMainWindow.Width = w;
            App.Current.ThisMainWindow.Height = h;
            App.Current.DataModel.MainWidth = w;
            App.Current.DataModel.MainHeight = h;
            App.Current.DataModel.SaveDataToFile();
        }

        private async void CheckUpdate()
        {
            await _updateService.ShowUpdateAsync(App.Current.ThisMainWindow, manual: true);
        }

        private async void SaveBackground()
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "JPG Files (*.jpg)|*.jpg",
                Title = languages.SaveImageDialogTitle,
                DefaultExt = "jpg"
            };
            if (dialog.ShowDialog() != true) return;
            try
            {
                string directUrl = App.Current.BackgroundModel?.BackgroundUrl ?? string.Empty;
                if (!string.IsNullOrEmpty(directUrl))
                {
                    using var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler
                    {
                        AutomaticDecompression = System.Net.DecompressionMethods.All
                    });
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                    var bytes = await client.GetByteArrayAsync(directUrl);
                    File.WriteAllBytes(dialog.FileName, bytes);
                    DialogHelper.ShowInfo(string.Format(languages.SaveImageSuccess, dialog.FileName), languages.TipsStr);
                    return;
                }
                if (File.Exists("Config/Wallpaper.jpg"))
                {
                    File.Copy("Config/Wallpaper.jpg", dialog.FileName, true);
                    DialogHelper.ShowInfo(string.Format(languages.SaveImageSuccess, dialog.FileName), languages.TipsStr);
                }
            }
            catch
            {
                if (File.Exists("Config/Wallpaper.jpg"))
                {
                    File.Copy("Config/Wallpaper.jpg", dialog.FileName, true);
                    DialogHelper.ShowInfo(string.Format(languages.SaveImageSuccess, dialog.FileName), languages.TipsStr);
                }
            }
        }

        private void SetMainBackground()
        {
            ChooseCustomBackground();
        }

        private void IsDailyBackground()
        {
            if (App.Current.IsLoadingBackground)
            {
                DialogHelper.ShowInfo(languages.WaitBgLoading, languages.TipsStr);
                if (UseXunkongWallpaper) UseXunkongWallpaper = !UseXunkongWallpaper;
                return;
            }
            var viewModel = App.Current.ThisMainWindow.ViewModel;
            _ = viewModel.MainService.MainBackgroundLoadAsync(viewModel);
        }

        private void DeleteUser()
        {
            var userName = SelectedAccount?.UserName ?? SwitchUser;
            if (!string.IsNullOrEmpty(userName))
            {
                var displayName = SelectedAccount?.DisplayName ?? Service.UserDataService.GetAccountDisplayName(userName);
                var result = DialogHelper.ShowYesNo($"{languages.WarningDAW}[{displayName}] ? !", languages.Warning);
                if (result)
                {
                    File.Delete(Path.Combine(Service.Shell.UserDataLocation.Resolve(), userName));
                    RefreshAccountList();
                    App.Current.ThisMainWindow?.ViewModel.RefreshAccountOptions();
                }
            }
            else DialogHelper.ShowWarning(languages.ErrorSA, languages.Error);
        }

        private void SaveCurrentAccount()
        {
            try
            {
                var displayName = SanitizeAccountFileName(AccountName);
                if (string.IsNullOrWhiteSpace(displayName))
                    displayName = $"{App.Current.DataModel.ActiveBiz}_{DateTime.Now:yyyyMMdd_HHmmss}";

                var userDataRoot = Service.Shell.UserDataLocation.Resolve();
                Directory.CreateDirectory(userDataRoot);
                var fileName = Service.UserDataService.BuildAccountFileName(App.Current.DataModel.ActiveGameBiz, displayName);
                var filePath = Path.Combine(userDataRoot, fileName);
                if (File.Exists(filePath) && !DialogHelper.ShowYesNo($"{languages.WarningDAW}[{displayName}] ? !", languages.Warning))
                    return;

                var port = GetRegistryPortName(App.Current.DataModel.ActiveBiz);
                var data = RegistryService.GetFromRegistry(displayName, port, true);
                if (string.IsNullOrWhiteSpace(data))
                {
                    DialogHelper.ShowWarning(languages.SaveAccountErr, languages.Error);
                    return;
                }

                File.WriteAllText(filePath, data);
                App.Current.DataModel.SwitchUser = fileName;
                RefreshAccountList(fileName);
                App.Current.ThisMainWindow?.ViewModel.RefreshAccountOptions();
                App.Current.NoticeOverAllBase.SwitchUser = $"{languages.UserNameLab} : {displayName}";
                App.Current.NoticeOverAllBase.IsSwitchUser = Visibility.Visible;
                FlashSaveIndicator();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Save account failed: {ex.Message}", "Settings");
                DialogHelper.ShowWarning(languages.SaveAccountErr, languages.Error);
            }
        }

        private void ApplySelectedAccount()
        {
            var account = SelectedAccount ?? UserLists.FirstOrDefault(x => x.UserName == SwitchUser);
            var userName = account?.UserName ?? SwitchUser;
            if (string.IsNullOrWhiteSpace(userName))
            {
                DialogHelper.ShowWarning(languages.ErrorSA, languages.Error);
                return;
            }

            try
            {
                var activeBiz = App.Current.DataModel.ActiveGameBiz;
                if (GameLaunchService.IsGameRunning(new GameBiz(activeBiz), App.Current.DataModel.GetExactGamePath(activeBiz)))
                {
                    DialogHelper.ShowWarning("游戏运行时不能切换账号。", languages.Warning);
                    return;
                }
                if (account == null || !string.Equals(account.GameBiz, activeBiz, StringComparison.OrdinalIgnoreCase))
                {
                    DialogHelper.ShowWarning($"账号属于 {account?.GameBiz ?? "未知"}，当前为 {activeBiz}，不能跨游戏或跨服务器还原。", languages.Warning);
                    return;
                }
                RegistryService.SetToRegistry(userName);
                App.Current.DataModel.SwitchUser = userName;
                SwitchUser = userName;
                App.Current.NoticeOverAllBase.SwitchUser = $"{languages.UserNameLab} : {account.DisplayName}";
                App.Current.NoticeOverAllBase.IsSwitchUser = Visibility.Visible;
                RefreshAccountList(userName);
                App.Current.ThisMainWindow?.ViewModel.RefreshAccountOptions();
                FlashSaveIndicator();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Apply account failed: {ex.Message}", "Settings");
                DialogHelper.ShowWarning(languages.ErrorSA, languages.Error);
            }
        }

        private void RefreshAccountList(string? selectedUser = null)
        {
            UserLists = ReadAccountListForActiveBiz();
            App.Current.NoticeOverAllBase.UserLists = UserLists;
            var target = selectedUser ?? SelectedAccount?.UserName ?? SwitchUser;
            SelectedAccount = UserLists.FirstOrDefault(x => x.UserName == target) ?? UserLists.FirstOrDefault();
            SwitchUser = SelectedAccount?.UserName;
            if (SelectedAccount == null)
                App.Current.NoticeOverAllBase.IsSwitchUser = Visibility.Collapsed;
        }

        private List<UserListModel> ReadAccountListForActiveBiz()
        {
            var activeBiz = App.Current.DataModel.ActiveGameBiz;
            return UserDataService.ReadUserList()
                .Where(x => string.Equals(x.GameBiz, activeBiz, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public void RefreshForActiveGame()
        {
            _settingService.Initialize(this);
            GamePath = App.Current.DataModel.GetExactGamePath(App.Current.DataModel.ActiveGameBiz);
            CustomBackgroundPath = App.Current.DataModel.GetCustomBackground(App.Current.DataModel.ActiveGame?.Id ?? "");
            SwitchUser = App.Current.DataModel.SwitchUser;
            OnPropertyChanged(nameof(CurrentGameDisplayName));
            OnPropertyChanged(nameof(CurrentGameIconPath));
            OnPropertyChanged(nameof(ShowGameNews));
            OnPropertyChanged(nameof(DisableGameNoticeRedHot));
            OnPropertyChanged(nameof(IsMihoyo));
            OnPropertyChanged(nameof(CurrentServerDisplay));
            OnPropertyChanged(nameof(SelectedDownloadMode));
            OnPropertyChanged(nameof(DownloadRateLimitKB));
            OnPropertyChanged(nameof(EnableHardLinkReuse));
            OnPropertyChanged(nameof(EnableResourceBlacklist));
            RefreshAccountList(App.Current.DataModel.SwitchUser);
            RefreshAudioPacks();
            RefreshGameSettings();
            _ = RefreshGameSizeAsync();
            _ = RefreshDXConfigAsync();
        }

        public void RefreshGameSettings()
        {
            var biz = App.Current.DataModel.ActiveBiz;
            var snapshot = _gameSettingsService.Read(biz);
            GameSettingCapabilities = snapshot.Capabilities;
            if (snapshot.Resolution is { } resolution)
            {
                GameSettingWidth = resolution.Width.ToString();
                GameSettingHeight = resolution.Height.ToString();
                GameSettingFullscreen = resolution.IsFullScreen;
            }
            if (snapshot.Fps is { } fps) GameSettingFps = fps;
            if (snapshot.VoiceLanguage is { } voice) GameSettingVoiceLanguage = Math.Clamp(voice, 0, 3);
            if (snapshot.Hdr is { } hdr)
            {
                EnableGenshinHDR = hdr.Enabled;
                HdrMaxLuminance = hdr.MaxLuminance.ToString();
                HdrSceneLuminance = hdr.SceneLuminance.ToString();
                HdrUiLuminance = hdr.UiLuminance.ToString();
            }
            else
            {
                EnableGenshinHDR = App.Current.DataModel.GetEnableGenshinHDR(biz.Value);
            }
            ThirdPartyToolPath = App.Current.DataModel.GetThirdPartyToolPath(biz.Value);
            UseThirdPartyTool = App.Current.DataModel.GetUseThirdPartyTool(biz.Value);
            StartGameWithCommandShell = App.Current.DataModel.GetStartGameWithCommandShell(biz.Value);
            LaunchArguments = App.Current.DataModel.GetLaunchArguments(biz.Value);
            _dxConfig = null;
            SetProperty(ref _enableDX12, App.Current.DataModel.GetEnableDX12(biz.Value), nameof(EnableDX12));
            OnPropertyChanged(nameof(DX12Visible));
            OnPropertyChanged(nameof(DX12StatusText));
        }

        private async Task RefreshDXConfigAsync()
        {
            var biz = App.Current.DataModel.ActiveGameBiz;
            GameDXConfig? config;
            try
            {
                config = await HoYoPlayApiService.GetDXConfigAsync(biz).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                config = null;
                Logger.Debug($"DX12 config unavailable: {ex.Message}", "GameSettings");
            }
            if (App.Current.DataModel.ActiveGameBiz != biz) return;
            _dxConfig = config;
            bool? preference = App.Current.DataModel.GetDX12Preference(biz);
            SetProperty(ref _enableDX12, preference ?? config?.UseDX12ByDefault == true, nameof(EnableDX12));
            OnPropertyChanged(nameof(DX12Visible));
            OnPropertyChanged(nameof(DX12StatusText));
        }

        private void SaveGameSettings()
        {
            var biz = App.Current.DataModel.ActiveBiz;
            var errors = new List<string>();
            if (GameResolutionVisible)
            {
                string? resolutionError = null;
                var validResolution = int.TryParse(GameSettingWidth, out var width) &&
                                      int.TryParse(GameSettingHeight, out var height) &&
                                      _gameSettingsService.TryWriteResolution(
                                          biz,
                                          new GameResolutionSetting(width, height, GameSettingFullscreen),
                                          out resolutionError);
                if (!validResolution)
                    errors.Add(resolutionError ?? "图形分辨率无效。");
            }
            if (GameFpsVisible && !_gameSettingsService.TryWriteFps(biz, GameSettingFps, out var fpsError))
                errors.Add(fpsError ?? "帧率设置失败。");
            if (GameVoiceVisible && !_gameSettingsService.TryWriteVoiceLanguage(biz, GameSettingVoiceLanguage, out var voiceError))
                errors.Add(voiceError ?? "语音设置失败。");
            if (GenshinHdrVisible)
            {
                if (!int.TryParse(HdrMaxLuminance, out var maxLuminance) ||
                    !int.TryParse(HdrSceneLuminance, out var sceneLuminance) ||
                    !int.TryParse(HdrUiLuminance, out var uiLuminance) ||
                    maxLuminance is < 300 or > 2000 ||
                    sceneLuminance is < 100 or > 500 ||
                    uiLuminance is < 150 or > 550)
                {
                    errors.Add("HDR 亮度范围无效：峰值 300-2000，场景 100-500，界面 150-550。");
                }
                else if (!_gameSettingsService.TryWriteGenshinHdr(
                             biz,
                             new GenshinHdrSettings(EnableGenshinHDR, maxLuminance, sceneLuminance, uiLuminance),
                             out var hdrError))
                    errors.Add(hdrError ?? "HDR 设置失败。");
            }
            if (errors.Count == 0)
            {
                RefreshGameSettings();
                DialogHelper.ShowInfo("游戏设置已保存。", languages.TipsStr ?? "提示");
            }
            else
                DialogHelper.ShowWarning(string.Join("\n", errors.Distinct()), languages.Error ?? "错误");
        }

        private void ChooseThirdPartyTool()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "启动工具 (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd",
                CheckFileExists = true,
                Multiselect = false,
                Title = "选择第三方启动工具",
            };
            if (dialog.ShowDialog() == true)
            {
                ThirdPartyToolPath = dialog.FileName;
                UseThirdPartyTool = true;
            }
        }

        private static string GetRegistryPortName(GameBiz biz)
            => biz.IsGlobalServer() ? "Global" : "CN";

        private static string SanitizeAccountFileName(string? name)
        {
            name = (name ?? "").Trim();
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }

        private void SaveSettings()
        {
            if (!HasValidStartupResolution) { UpdateStartupResolutionFeedback(); return; }
            var biz = App.Current.DataModel.ActiveBiz;
            var game = App.Current.DataModel.ActiveGame;
            if (game == null) return;
            string exe = game.GetExeName(biz);
            string exePath = Path.Combine(GamePath, exe);
            if (string.IsNullOrEmpty(GamePath) || !File.Exists(exePath))
            {
                DialogHelper.ShowWarning(languages.PathErrorMessageStr, languages.Error);
                return;
            }
            App.Current.DataModel.GamePath = GamePath;
            Logger.Info($"Saving game path: {GamePath} for {biz}", "Settings");
            App.Current.DataModel.Height = Height;
            App.Current.DataModel.Width = Width;
            FlashSaveIndicator();
            App.Current.DataModel.SaveDataToFile();
            ThisPageRemove();
        }

        private void ThisPageRemove()
        {
            App.Current.ThisMainWindow.NavigateBack();
        }

        // Accent color presets
        public string[] AccentColors { get; } = new[]
        {
            "#FF69B4", "#4B7BEC", "#A855F7", "#22C55E",
            "#F59E0B", "#EF4444", "#06B6D4", "#F472B6", "#60CDFF"
        };

        private int _accentColorIndex;
        public int AccentColorIndex { get => _accentColorIndex; set => SetProperty(ref _accentColorIndex, value); }

        public ICommand SetAccentColorCommand { get; }

        private int FindAccentColorIndex(string hex)
        {
            for (int i = 0; i < AccentColors.Length; i++)
                if (string.Equals(AccentColors[i], hex, StringComparison.OrdinalIgnoreCase))
                    return i;
            return 0;
        }

        private void SetAccentColor(string? hex)
        {
            if (string.IsNullOrEmpty(hex)) return;
            App.Current.DataModel.AccentColor = hex;
            AccentColorIndex = FindAccentColorIndex(hex);

            // Same palette as application startup; the gallery uses it too.
            var palette = Service.Shell.BackgroundColorTheme.FromAccent(hex);
            var accent = Service.Shell.BackgroundColorTheme.Parse(palette.Accent);
            var light = Service.Shell.BackgroundColorTheme.Parse(palette.Light);
            var dark = Service.Shell.BackgroundColorTheme.Parse(palette.Dark);
            if (accent is null || light is null || dark is null) return;
            App.Current.ApplyAccentResources(accent.Value, light.Value, dark.Value);
        }
    }
}
