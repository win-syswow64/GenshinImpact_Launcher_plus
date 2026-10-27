using System;
using Microsoft.Win32;
using System.Text;
using GenShin_Launcher_Plus.Models;
using Newtonsoft.Json;
using System.IO;
using System.Windows;
using GenShin_Launcher_Plus.Service.IService;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service
{
    /// <summary>
    /// 游戏注册表操作，通过 GameProfile 获取注册表路径
    /// </summary>
    public class RegistryService : IRegistryService
    {
        private const string StarRailUidRegistryValue = "App_LastUserID_h2841727341";
        private const string GenshinLastUidRegistryValue = "__LastUid___h2153286551";
        private const string Honkai3LastUidRegistryValue = "GENERAL_DATA_V2_LastLoginUserId_h47158221";

        public string? GetFromRegistry(string name, string port, bool isSaveGameConfig)
        {
            var profile = App.Current.DataModel.ActiveGame;
            if (profile == null) return null;
            var biz = App.Current.DataModel.ActiveBiz;
            RegistryModel userRegistry = new();
            userRegistry.Name = name;
            userRegistry.Port = port;
            userRegistry.GameBiz = biz.Value;
            userRegistry.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            try
            {
                if (port == "CN")
                {
                    var registryKey = profile.GetRegistryKey(biz);
                    var sdkValue = profile.GetSdkRegistryValue(biz);
                    object? cnsdk = Registry.GetValue(registryKey, sdkValue, string.Empty);
                    var sdkBytes = ToRegistryBytes(cnsdk);
                    if (sdkBytes.Length == 0)
                        Logger.Warn($"Empty CN SDK registry value: {registryKey}\\{sdkValue}", "Registry");
                    userRegistry.MIHOYOSDK_ADL_PROD = Encoding.UTF8.GetString(sdkBytes);
                    userRegistry.Uid = ReadUid(registryKey, biz);
                    Logger.Debug($"Read CN registry for [{profile.DisplayName}]: {name}", "Registry");
                    if (isSaveGameConfig)
                    {
                        object? data = Registry.GetValue(registryKey, profile.DataRegistryValue, string.Empty);
                        userRegistry.GENERAL_DATA = Encoding.UTF8.GetString(ToRegistryBytes(data));
                    }
                }
                else if (port == "Global")
                {
                    var registryKey = profile.GetRegistryKey(biz);
                    var sdkValue = profile.GetSdkRegistryValue(biz);
                    object? globalsdk = Registry.GetValue(registryKey, sdkValue, string.Empty);
                    var sdkBytes = ToRegistryBytes(globalsdk);
                    if (sdkBytes.Length == 0)
                        Logger.Warn($"Empty Global SDK registry value: {registryKey}\\{sdkValue}", "Registry");
                    userRegistry.MIHOYOSDK_ADL_PROD = Encoding.UTF8.GetString(sdkBytes);
                    userRegistry.Uid = ReadUid(registryKey, biz);
                    Logger.Debug($"Read Global registry for [{profile.DisplayName}]: {name}", "Registry");
                    if (isSaveGameConfig)
                    {
                        object? data = Registry.GetValue(registryKey, profile.DataRegistryValue, string.Empty);
                        userRegistry.GENERAL_DATA = Encoding.UTF8.GetString(ToRegistryBytes(data));
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to read registry: {ex.Message}", "Registry");
                DialogHelper.ShowInfo(App.Current.Language.SaveAccountErr);
            }
            if (string.IsNullOrEmpty(userRegistry.MIHOYOSDK_ADL_PROD))
                return null;
            return JsonConvert.SerializeObject(userRegistry);
        }

        public void SetToRegistry(string name)
        {
            var activeProfile = App.Current.DataModel.ActiveGame;
            if (activeProfile == null) return;
            var profile = activeProfile;
            if (profile == null) return;
            string file = Path.Combine(Service.Shell.UserDataLocation.Resolve(), name);
            string json = File.ReadAllText(file);
            RegistryModel userRegistry = JsonConvert.DeserializeObject<RegistryModel>(json);
            if (string.IsNullOrWhiteSpace(userRegistry.GameBiz))
                throw new InvalidOperationException("Account data has no game/server metadata.");
            var targetBiz = new GameBiz(userRegistry.GameBiz);
            if (!string.Equals(targetBiz.Value, App.Current.DataModel.ActiveGameBiz, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Account belongs to {targetBiz.Value}, current game is {App.Current.DataModel.ActiveGameBiz}.");
            profile = GameProfiles.FindById(targetBiz.Game) ?? activeProfile;
            if (userRegistry.MIHOYOSDK_ADL_PROD != null &&
                userRegistry.MIHOYOSDK_ADL_PROD != "null" &&
                userRegistry.MIHOYOSDK_ADL_PROD != string.Empty)
            {
                if (userRegistry.Port == "CN")
                {
                    var registryKey = profile.GetRegistryKey(targetBiz);
                    var sdkValue = profile.GetSdkRegistryValue(targetBiz);
                    Registry.SetValue(registryKey, sdkValue, Encoding.UTF8.GetBytes(userRegistry.MIHOYOSDK_ADL_PROD));
                    if (userRegistry.GENERAL_DATA != null && userRegistry.GENERAL_DATA != "null" && userRegistry.GENERAL_DATA != string.Empty)
                        Registry.SetValue(registryKey, profile.DataRegistryValue, Encoding.UTF8.GetBytes(userRegistry.GENERAL_DATA));
                    WriteUid(registryKey, targetBiz, userRegistry.Uid);
                    Logger.Info($"Set CN registry for [{profile.DisplayName}]: {name}", "Registry");
                }
                else if (userRegistry.Port == "Global")
                {
                    var registryKey = profile.GetRegistryKey(targetBiz);
                    var sdkValue = profile.GetSdkRegistryValue(targetBiz);
                    Registry.SetValue(registryKey, sdkValue, Encoding.UTF8.GetBytes(userRegistry.MIHOYOSDK_ADL_PROD));
                    if (userRegistry.GENERAL_DATA != null && userRegistry.GENERAL_DATA != "null" && userRegistry.GENERAL_DATA != string.Empty)
                        Registry.SetValue(registryKey, profile.DataRegistryValue, Encoding.UTF8.GetBytes(userRegistry.GENERAL_DATA));
                    WriteUid(registryKey, targetBiz, userRegistry.Uid);
                    Logger.Info($"Set Global registry for [{profile.DisplayName}]: {name}", "Registry");
                }
                else
                {
                    Logger.Warn($"Unknown registry port: {userRegistry.Port}", "Registry");
                    DialogHelper.ShowInfo("Error : The file does not support ! !");
                }
            }
            else
            {
                Logger.Warn($"Invalid registry data for: {name}", "Registry");
                DialogHelper.ShowInfo("Error : The file does not support ! !");
            }
        }

        private static byte[] ToRegistryBytes(object? value)
        {
            return value switch
            {
                byte[] bytes => bytes,
                string text when !string.IsNullOrEmpty(text) => Encoding.UTF8.GetBytes(text),
                _ => Array.Empty<byte>(),
            };
        }

        private static string ReadUid(string registryKey, GameBiz biz)
        {
            try
            {
                if (biz.Game == "genshin")
                {
                    if (Registry.GetValue(registryKey, GenshinLastUidRegistryValue, null) is byte[] bytes)
                    {
                        var text = Encoding.UTF8.GetString(bytes).Trim('\0', ' ', '\r', '\n', '\t');
                        return text;
                    }
                }
                if (biz.Game == "starrail")
                {
                    return Convert.ToString(Registry.GetValue(registryKey, StarRailUidRegistryValue, "")) ?? "";
                }
                if (biz.Game == "honkai3")
                {
                    return Convert.ToString(Registry.GetValue(registryKey, Honkai3LastUidRegistryValue, "")) ?? "";
                }
            }
            catch { }
            return "";
        }

        public static string GetCurrentUid(GameBiz biz)
        {
            try
            {
                var profile = GameProfiles.FindById(biz.Game);
                return profile == null ? "" : ReadUid(profile.GetRegistryKey(biz), biz);
            }
            catch { return ""; }
        }

        /// <summary>Read the client's local login identity without saving or restoring credentials.</summary>
        public static UserListModel? GetCurrentAccount(GameBiz biz)
        {
            try
            {
                var profile = GameProfiles.FindById(biz.Game);
                if (profile == null) return null;
                var key = profile.GetRegistryKey(biz);
                var bytes = ToRegistryBytes(Registry.GetValue(key, profile.GetSdkRegistryValue(biz), null));
                string uid = ReadUid(key, biz).Trim('\0', ' ', '\r', '\n', '\t');
                if (bytes.Length == 0 && string.IsNullOrWhiteSpace(uid)) return null;
                string name = string.Empty;
                try
                {
                    var sdk = Newtonsoft.Json.Linq.JObject.Parse(Encoding.UTF8.GetString(bytes).TrimEnd('\0'));
                    var display = (string?)sdk["display_name"] ?? (string?)sdk["username"];
                    if (!string.IsNullOrWhiteSpace(display)) name = display;
                }
                catch (JsonException) { }
                return new UserListModel { UserName = string.Empty, DisplayName = name,
                    GameBiz = biz.Value, Uid = uid, IsCurrent = true };
            }
            catch (Exception ex)
            {
                Logger.Warn($"Reading local login identity failed: {ex.GetType().Name}", "Account");
                return null;
            }
        }

        private static void WriteUid(string registryKey, GameBiz biz, string? uid)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return;
            try
            {
                if (biz.Game == "genshin")
                {
                    Registry.SetValue(registryKey, GenshinLastUidRegistryValue, Encoding.UTF8.GetBytes($"{uid}\0"), RegistryValueKind.Binary);
                }
                else if ((biz.Game == "starrail" || biz.Game == "honkai3") && int.TryParse(uid, out var uidValue))
                {
                    Registry.SetValue(registryKey, biz.Game == "starrail" ? StarRailUidRegistryValue : Honkai3LastUidRegistryValue, uidValue, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Write uid failed: {ex.Message}", "Registry");
            }
        }
    }
}
