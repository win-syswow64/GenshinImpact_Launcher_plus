using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Core
{
    public class DataModel
    {
        public DataModel(string? settingsPath = null)
        {
            _settingsPath = Path.GetFullPath(settingsPath ?? @"Config\Setting.ini");
            parser = new(_settingsPath);
            // Migrate from old format if needed
            MigrateFromOldFormat();
        }

        IniParser parser { get; set; }
        private readonly string _settingsPath;

        internal void WriteInstallSnapshot(string destination)
        {
            // Settings are persisted by setters; workers read an immutable copy.
            parser.SaveSettings();
            File.Copy(_settingsPath, destination, true);
        }

        private void MigrateFromOldFormat()
        {
            string oldBiz = parser.GetSetting("setup", "ActiveGameBiz", 0);
            if (!string.IsNullOrEmpty(oldBiz)) return; // already migrated

            string game = parser.GetSetting("setup", "SelectedGame", 0);
            if (string.IsNullOrEmpty(game)) game = "genshin";

            string gamePath = parser.GetSetting("setup", "GamePath", 0);
            string biz = $"{game}_{DetectLegacyServer(gamePath)}";

            parser.AddSetting("setup", "ActiveGameBiz", biz);

            // Migrate per-game paths
            if (!string.IsNullOrEmpty(gamePath))
            {
                parser.AddSetting(biz, "GamePath", gamePath);
                parser.AddSetting(game, "GamePath", gamePath);
            }

            // Migrate per-game paths for other games
            foreach (var profile in GameProfiles.All)
            {
                if (profile.Id == game) continue;
                string path = parser.GetSetting(profile.Id, "GamePath", 0);
                if (!string.IsNullOrEmpty(path))
                {
                    // One physical client belongs to one server. Separate
                    // hard-linked clients still have separate root paths.
                    parser.AddSetting($"{profile.Id}_{DetectLegacyServer(path)}", "GamePath", path);
                }
            }

            parser.SaveSettings();
        }

        private static string DetectLegacyServer(string? gamePath)
        {
            if (string.IsNullOrWhiteSpace(gamePath)) return "cn";
            try
            {
                string configIni = Path.Combine(gamePath, "Config.ini");
                if (!File.Exists(configIni)) return "cn";
                var gameConfig = new IniParser(configIni);
                string cps = gameConfig.GetSetting("General", "cps", 0) ?? "mihoyo";
                if (cps.Contains("bilibili", StringComparison.OrdinalIgnoreCase)) return "bilibili";
                if (cps.Contains("hoyoverse", StringComparison.OrdinalIgnoreCase)) return "global";
            }
            catch { }
            return "cn";
        }

        // === Language ===
        private string _ReadLang;
        public string ReadLang
        {
            get { _ReadLang = parser.GetSetting("setup", "Language", 0); return _ReadLang; }
            set { _ReadLang = value; parser.AddSetting("setup", "Language", _ReadLang); }
        }

        // === Active GameBiz (e.g. "genshin_cn", "starrail_global") ===
        private string _ActiveGameBiz;
        public string ActiveGameBiz
        {
            get
            {
                _ActiveGameBiz = parser.GetSetting("setup", "ActiveGameBiz", 0);
                if (string.IsNullOrEmpty(_ActiveGameBiz)) _ActiveGameBiz = "genshin_cn";
                return _ActiveGameBiz;
            }
            set
            {
                _ActiveGameBiz = value;
                parser.AddSetting("setup", "ActiveGameBiz", _ActiveGameBiz);
            }
        }

        public GameBiz ActiveBiz => new(ActiveGameBiz);

        public GameProfile ActiveGame
        {
            get
            {
                try
                {
                    string game = ActiveBiz.Game;
                    var profile = GameProfiles.FindById(game);
                    if (profile != null) return profile;
                }
                catch { }
                // Hardcoded fallback if static init fails
                try
                {
                    var list = GameProfiles.All;
                    if (list != null && list.Count > 0) return list[0];
                }
                catch { }
                return new GameProfile
                {
                    Id = "genshin", DisplayName = "Genshin",
                    CnExeName = "YuanShen.exe", GlobalExeName = "GenshinImpact.exe",
                    CnDataFolder = "YuanShen_Data", GlobalDataFolder = "GenshinImpact_Data",
                };
            }
        }

        // === Per-GameBiz path management ===
        public string GamePath
        {
            get => GetGamePath(ActiveGameBiz);
            set => SetGamePath(ActiveGameBiz, value);
        }

        public string GetGamePath(string gameBiz)
        {
            var path = parser.GetSetting(gameBiz, "GamePath", 0);
            if (!string.IsNullOrEmpty(path)) return path;

            // Fall back to game-level path (backward compat)
            var game = new GameBiz(gameBiz).Game;
            path = parser.GetSetting(game, "GamePath", 0);
            if (!string.IsNullOrEmpty(path)) return path;

            // Fall back to global path
            return parser.GetSetting("setup", "GamePath", 0);
        }

        public string GetExactGamePath(string gameBiz)
        {
            return parser.GetSetting(gameBiz, "GamePath", 0) ?? string.Empty;
        }

        public void SetGamePath(string gameBiz, string path)
        {
            parser.AddSetting(gameBiz, "GamePath", path ?? string.Empty);
            parser.SaveSettings();
        }

        // === B1 download/install policy ===
        // These values intentionally live next to the per-GameBiz path.  A
        // server switch must not silently inherit another server's language
        // or download-mode choice.
        public string GetDownloadMode(string gameBiz)
        {
            var value = parser.GetSetting(gameBiz, "DownloadMode", 0);
            return string.IsNullOrWhiteSpace(value) ? "Auto" : value.Trim();
        }

        public void SetDownloadMode(string gameBiz, string value)
        {
            parser.AddSetting(gameBiz, "DownloadMode", string.IsNullOrWhiteSpace(value) ? "Auto" : value.Trim());
            parser.SaveSettings();
        }

        public IReadOnlyList<string> GetSelectedAudioLanguages(string gameBiz)
        {
            var value = parser.GetSetting(gameBiz, "AudioLanguages", 0) ?? "";
            return value.Split(new[] { '|', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public bool HasSelectedAudioLanguages(string gameBiz)
            => parser.GetSetting(gameBiz, "AudioLanguages", 0) != null;

        public void SetSelectedAudioLanguages(string gameBiz, IEnumerable<string> languages)
        {
            var value = string.Join('|', languages.Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            parser.AddSetting(gameBiz, "AudioLanguages", value);
            parser.SaveSettings();
        }

        public bool EnableHardLinkReuse
        {
            get
            {
                var value = parser.GetSetting("setup", "EnableHardLinkReuse", 0);
                return !bool.TryParse(value, out var enabled) || enabled;
            }
            set
            {
                parser.AddSetting("setup", "EnableHardLinkReuse", value.ToString());
                parser.SaveSettings();
            }
        }

        public long DownloadRateLimitBytesPerSecond
        {
            get
            {
                var value = parser.GetSetting("setup", "DownloadRateLimitBytesPerSecond", 0);
                return long.TryParse(value, out var limit) && limit > 0 ? limit : 0;
            }
            set
            {
                parser.AddSetting("setup", "DownloadRateLimitBytesPerSecond", Math.Max(0, value).ToString());
                parser.SaveSettings();
            }
        }

        public bool EnableResourceBlacklist
        {
            get
            {
                var value = parser.GetSetting("setup", "EnableResourceBlacklist", 0);
                return bool.TryParse(value, out var enabled) && enabled;
            }
            set
            {
                parser.AddSetting("setup", "EnableResourceBlacklist", value.ToString());
                parser.SaveSettings();
            }
        }

        public string ResourceBlacklistPath
        {
            get => parser.GetSetting("setup", "ResourceBlacklistPath", 0) ?? "";
            set
            {
                parser.AddSetting("setup", "ResourceBlacklistPath", value ?? "");
                parser.SaveSettings();
            }
        }

        // === B2 launch settings ===
        // Launch settings are scoped to GameBiz.  A global launch argument or
        // third-party tool would otherwise leak from the active CN client to
        // the global/Bilibili client when the selector changes.
        public string GetLaunchArguments(string gameBiz)
            => parser.GetSetting(gameBiz, "LaunchArguments", 0) ?? "";

        public void SetLaunchArguments(string gameBiz, string value)
        {
            parser.AddSetting(gameBiz, "LaunchArguments", value ?? "");
            parser.SaveSettings();
        }

        // === B2 launcher presentation settings ===
        // These flags are scoped to GameBiz so a server switch does not carry
        // notification preferences from another client.
        public bool GetShowGameAnnouncement(string gameBiz)
        {
            var value = parser.GetSetting(gameBiz, "ShowGameAnnouncement", 0);
            return !bool.TryParse(value, out var enabled) || enabled;
        }

        public void SetShowGameAnnouncement(string gameBiz, bool value)
        {
            parser.AddSetting(gameBiz, "ShowGameAnnouncement", value.ToString());
            parser.SaveSettings();
        }

        public bool GetDisableGameNoticeRedHot(string gameBiz)
            => bool.TryParse(parser.GetSetting(gameBiz, "DisableGameNoticeRedHot", 0), out var disabled) && disabled;

        public void SetDisableGameNoticeRedHot(string gameBiz, bool value)
        {
            parser.AddSetting(gameBiz, "DisableGameNoticeRedHot", value.ToString());
            parser.SaveSettings();
        }

        public string GetThirdPartyToolPath(string gameBiz)
            => parser.GetSetting(gameBiz, "ThirdPartyToolPath", 0) ?? "";

        public void SetThirdPartyToolPath(string gameBiz, string value)
        {
            parser.AddSetting(gameBiz, "ThirdPartyToolPath", value ?? "");
            parser.SaveSettings();
        }

        public bool GetUseThirdPartyTool(string gameBiz)
            => bool.TryParse(parser.GetSetting(gameBiz, "UseThirdPartyTool", 0), out var enabled) && enabled;

        public void SetUseThirdPartyTool(string gameBiz, bool value)
        {
            parser.AddSetting(gameBiz, "UseThirdPartyTool", value.ToString());
            parser.SaveSettings();
        }

        public bool GetStartGameWithCommandShell(string gameBiz)
            => bool.TryParse(parser.GetSetting(gameBiz, "StartGameWithCommandShell", 0), out var enabled) && enabled;

        public void SetStartGameWithCommandShell(string gameBiz, bool value)
        {
            parser.AddSetting(gameBiz, "StartGameWithCommandShell", value.ToString());
            parser.SaveSettings();
        }

        public bool GetEnableDX12(string gameBiz)
            => GetDX12Preference(gameBiz) == true;

        public bool? GetDX12Preference(string gameBiz)
            => bool.TryParse(parser.GetSetting(gameBiz, "EnableDX12", 0), out var enabled) ? enabled : null;

        public void SetEnableDX12(string gameBiz, bool value)
        {
            parser.AddSetting(gameBiz, "EnableDX12", value.ToString());
            parser.SaveSettings();
        }

        public bool GetEnableGenshinHDR(string gameBiz)
            => bool.TryParse(parser.GetSetting(gameBiz, "EnableGenshinHDR", 0), out var enabled) && enabled;
        public void SetEnableGenshinHDR(string gameBiz, bool value)
        {
            parser.AddSetting(gameBiz, "EnableGenshinHDR", value.ToString());
            parser.SaveSettings();
        }

        public bool GetBackgroundTasksAutoOpen()
            => bool.TryParse(parser.GetSetting("setup", "BackgroundTasksAutoOpen", 0), out var enabled) && enabled;

        public void SetBackgroundTasksAutoOpen(bool value)
        {
            parser.AddSetting("setup", "BackgroundTasksAutoOpen", value.ToString());
            parser.SaveSettings();
        }

        // === B6 runtime tools: hotkeys and gamepad ===
        // Global shortcuts and controller input are machine-wide, so they are
        // stored once instead of per GameBiz.  A missing value means "use the
        // service default"; "0" means the user disabled that shortcut.
        public string GetHotkey(string name)
            => parser.GetSetting("setup", name, 0) ?? "";

        public void SetHotkey(string name, string value)
        {
            parser.AddSetting("setup", name, value ?? "");
            parser.SaveSettings();
        }

        public bool EnableGamepadNavigation
        {
            get
            {
                var value = parser.GetSetting("setup", "EnableGamepadNavigation", 2);
                return value == null || !bool.TryParse(value, out var enabled) || enabled;
            }
            set
            {
                parser.AddSetting("setup", "EnableGamepadNavigation", value.ToString());
                parser.SaveSettings();
            }
        }

        public bool EnableGamepadSimulateInput
        {
            get => bool.TryParse(parser.GetSetting("setup", "EnableGamepadSimulateInput", 0), out var enabled) && enabled;
            set
            {
                parser.AddSetting("setup", "EnableGamepadSimulateInput", value.ToString());
                parser.SaveSettings();
            }
        }

        // === B7 application lifecycle ===
        // Close behaviour and tray visibility belong to the application, not to a
        // game server, so they live in the shared setup section.
        public int CloseBehaviorSetting
        {
            get
            {
                var value = parser.GetSetting("setup", "CloseBehavior", 2);
                return int.TryParse(value, out var parsed) && parsed is >= 0 and <= 2 ? parsed : 0;
            }
            set
            {
                parser.AddSetting("setup", "CloseBehavior", Math.Clamp(value, 0, 2).ToString());
                parser.SaveSettings();
            }
        }

        public bool ShowTrayIcon
        {
            get
            {
                var value = parser.GetSetting("setup", "ShowTrayIcon", 2);
                return value == null || !bool.TryParse(value, out var enabled) || enabled;
            }
            set
            {
                parser.AddSetting("setup", "ShowTrayIcon", value.ToString());
                parser.SaveSettings();
            }
        }

        // === Background ===
        private string _BackgroundPath;
        public string BackgroundPath
        {
            get { _BackgroundPath = parser.GetSetting("setup", "BackgroundPath", 0); return _BackgroundPath; }
            set { _BackgroundPath = value; parser.AddSetting("setup", "BackgroundPath", _BackgroundPath); }
        }

        // === Resolution ===
        public string Width
        {
            get => GetLaunchWidth(ActiveGameBiz);
            set => parser.AddSetting(ActiveGameBiz, "LaunchWidth", value);
        }

        public string Height
        {
            get => GetLaunchHeight(ActiveGameBiz);
            set => parser.AddSetting(ActiveGameBiz, "LaunchHeight", value);
        }
        public string GetLaunchWidth(string gameBiz) => int.TryParse(parser.GetSetting(gameBiz, "LaunchWidth", 0) ?? parser.GetSetting("setup", "Width", 0), out int value) && value is >= 320 and <= 16384 ? value.ToString() : "1600";
        public string GetLaunchHeight(string gameBiz) => int.TryParse(parser.GetSetting(gameBiz, "LaunchHeight", 0) ?? parser.GetSetting("setup", "Height", 0), out int value) && value is >= 200 and <= 8640 ? value.ToString() : "900";
        public ushort GetLaunchFullscreen(string gameBiz) => ushort.TryParse(parser.GetSetting(gameBiz, "LaunchFullscreen", 0) ?? parser.GetSetting("setup", "FullSize", 1), out var value) && value <= 1 ? value : (ushort)0;
        public bool GetLaunchBorderless(string gameBiz) => bool.TryParse(parser.GetSetting(gameBiz, "LaunchBorderless", 0) ?? parser.GetSetting("setup", "isPopup", 2), out var value) && value;

        private double _MainWidth;
        public double MainWidth
        {
            get { _MainWidth = Convert.ToDouble(parser.GetSetting("setup", "MainWidth", 1)); return _MainWidth == 1 ? 0 : _MainWidth; }
            set { _MainWidth = value; parser.AddSetting("setup", "MainWidth", Convert.ToString(_MainWidth)); }
        }

        private double _MainHeight;
        public double MainHeight
        {
            get { _MainHeight = Convert.ToDouble(parser.GetSetting("setup", "MainHeight", 1)); return _MainHeight == 1 ? 0 : _MainHeight; }
            set { _MainHeight = value; parser.AddSetting("setup", "MainHeight", Convert.ToString(_MainHeight)); }
        }

        // === Image ===
        private string _ImageDate;
        public string ImageDate
        {
            get { _ImageDate = parser.GetSetting("setup", "ImageDate", 1); return _ImageDate; }
            set { _ImageDate = value; parser.AddSetting("setup", "ImageDate", Convert.ToString(_ImageDate)); SaveDataToFile(); }
        }

        private string _ImagePid;
        public string ImagePid
        {
            get { _ImagePid = parser.GetSetting("setup", "ImagePid", 0); return _ImagePid; }
            set { _ImagePid = value; parser.AddSetting("setup", "ImagePid", _ImagePid); }
        }

        // === Game settings ===
        private string _MaxFps;
        public string MaxFps
        {
            get { _MaxFps = parser.GetSetting("setup", "MaxFps", 0); return _MaxFps; }
            set { _MaxFps = value; parser.AddSetting("setup", "MaxFps", _MaxFps); }
        }

        private string _SwitchUser;
        public string SwitchUser
        {
            get
            {
                _SwitchUser = parser.GetSetting(ActiveGameBiz, "SwitchUser", 0);
                return _SwitchUser;
            }
            set
            {
                _SwitchUser = value;
                parser.AddSetting(ActiveGameBiz, "SwitchUser", _SwitchUser);
            }
        }

        public bool IsPopup
        {
            get => GetLaunchBorderless(ActiveGameBiz);
            set => parser.AddSetting(ActiveGameBiz, "LaunchBorderless", value.ToString());
        }

        private bool _IsWebBg;
        public bool IsWebBg
        {
            get { _IsWebBg = Convert.ToBoolean(parser.GetSetting("setup", "isWebBg", 2)); return _IsWebBg; }
            set { _IsWebBg = value; parser.AddSetting("setup", "isWebBg", Convert.ToString(_IsWebBg)); }
        }

        private bool _IsLocalDailyImage;
        public bool IsLocalDailyImage
        {
            get { _IsLocalDailyImage = Convert.ToBoolean(parser.GetSetting("setup", "IsLocalDailyImage", 2)); return _IsLocalDailyImage; }
            set { _IsLocalDailyImage = value; parser.AddSetting("setup", "IsLocalDailyImage", Convert.ToString(_IsLocalDailyImage)); }
        }

        public ushort FullSize
        {
            get => GetLaunchFullscreen(ActiveGameBiz);
            set => parser.AddSetting(ActiveGameBiz, "LaunchFullscreen", value.ToString());
        }

        private bool _IsUnFPS;
        public bool IsUnFPS
        {
            get { _IsUnFPS = Convert.ToBoolean(parser.GetSetting("setup", "isUnFPS", 2)); return _IsUnFPS; }
            set { _IsUnFPS = value; parser.AddSetting("setup", "isUnFPS", Convert.ToString(_IsUnFPS)); }
        }

        private bool _IsCloseUpdate;
        public bool IsCloseUpdate
        {
            get { _IsCloseUpdate = Convert.ToBoolean(parser.GetSetting("setup", "IsCloseUpdate", 2)); return _IsCloseUpdate; }
            set { _IsCloseUpdate = value; parser.AddSetting("setup", "IsCloseUpdate", Convert.ToString(_IsCloseUpdate)); }
        }

        private bool _NavScreenshots = true;
        public bool NavScreenshots
        {
            get { _NavScreenshots = Convert.ToBoolean(parser.GetSetting("setup", "NavScreenshots", 2)); return _NavScreenshots; }
            set { _NavScreenshots = value; parser.AddSetting("setup", "NavScreenshots", Convert.ToString(_NavScreenshots)); }
        }

        private bool _NavQQGroup = true;
        public bool NavQQGroup
        {
            get { _NavQQGroup = Convert.ToBoolean(parser.GetSetting("setup", "NavQQGroup", 2)); return _NavQQGroup; }
            set { _NavQQGroup = value; parser.AddSetting("setup", "NavQQGroup", Convert.ToString(_NavQQGroup)); }
        }

        private bool _NavAbout = true;
        public bool NavAbout
        {
            get { _NavAbout = Convert.ToBoolean(parser.GetSetting("setup", "NavAbout", 2)); return _NavAbout; }
            set { _NavAbout = value; parser.AddSetting("setup", "NavAbout", Convert.ToString(_NavAbout)); }
        }

        private bool _NavLanguage = true;
        public bool NavLanguage
        {
            get { _NavLanguage = Convert.ToBoolean(parser.GetSetting("setup", "NavLanguage", 2)); return _NavLanguage; }
            set { _NavLanguage = value; parser.AddSetting("setup", "NavLanguage", Convert.ToString(_NavLanguage)); }
        }

        private bool _IsRunThenClose;
        public bool IsRunThenClose
        {
            get { _IsRunThenClose = Convert.ToBoolean(parser.GetSetting("setup", "IsRunThenClose", 2)); return _IsRunThenClose; }
            set { _IsRunThenClose = value; parser.AddSetting("setup", "IsRunThenClose", Convert.ToString(_IsRunThenClose)); }
        }

        private string _AccentColor;
        public string AccentColor
        {
            get { _AccentColor = parser.GetSetting("setup", "AccentColor", 0); if (string.IsNullOrEmpty(_AccentColor)) _AccentColor = "#60CDFF"; return _AccentColor; }
            set { _AccentColor = value; parser.AddSetting("setup", "AccentColor", _AccentColor); }
        }

        private bool _UseXunkongWallpaper;
        public bool UseXunkongWallpaper
        {
            get { _UseXunkongWallpaper = Convert.ToBoolean(parser.GetSetting("setup", "UseXunkongWallpaper", 2)); return _UseXunkongWallpaper; }
            set { _UseXunkongWallpaper = value; parser.AddSetting("setup", "UseXunkongWallpaper", Convert.ToString(_UseXunkongWallpaper)); }
        }

        // === Legacy: kept for backward compat, replaced by ActiveGameBiz ===
        private string _SelectedGame;
        public string SelectedGame
        {
            get { _SelectedGame = parser.GetSetting("setup", "SelectedGame", 0); if (string.IsNullOrEmpty(_SelectedGame)) _SelectedGame = "genshin"; return _SelectedGame; }
            set { _SelectedGame = value; parser.AddSetting("setup", "SelectedGame", _SelectedGame); }
        }

        public void EXEname(string value)
        {
            parser.AddSetting("setup", "LauncherPlusName", value);
            parser.SaveSettings();
        }

        public void SaveDataToFile()
        {
            parser.SaveSettings();
        }
        // === Per-Game Background ===
        public string GetSelectedBackgroundId(string gameId)
        {
            return parser.GetSetting($"bg_{gameId}", "SelectedBgId", 0) ?? "";
        }

        public void SetSelectedBackgroundId(string gameId, string bgId)
        {
            parser.AddSetting($"bg_{gameId}", "SelectedBgId", bgId ?? "");
        }

        public string GetCustomBackground(string gameId)
        {
            return parser.GetSetting($"bg_{gameId}", "CustomBgPath", 0) ?? "";
        }

        public void SetCustomBackground(string gameId, string path)
        {
            parser.AddSetting($"bg_{gameId}", "CustomBgPath", path ?? "");
        }
    }
}
