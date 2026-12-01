using System;
using GenShin_Launcher_Plus.Games.Features;
using Microsoft.Win32;
using System.Text;
using GenShin_Launcher_Plus.Models;
using Newtonsoft.Json;
using System.IO;
using GenShin_Launcher_Plus.Service.IService;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service
{
    /// <summary>
    /// 游戏注册表操作，通过 GameProfile 获取注册表路径
    /// </summary>
    public class RegistryService : IRegistryService
    {
        public string? GetFromRegistry(string name, string port, bool isSaveGameConfig)
        {
            var profile = App.Current.DataModel.ActiveGame;
            if (profile == null) return null;
            var biz = App.Current.DataModel.ActiveBiz;
            var installPath = App.Current.DataModel.GetExactGamePath(biz.Value);
            RegistryModel userRegistry = new();
            userRegistry.Name = name;
            userRegistry.Port = port;
            userRegistry.GameBiz = biz.Value;
            userRegistry.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            if (port != (biz.IsGlobalServer() ? "Global" : "CN")) return null;
            try
            {
                var registryKey = profile.GetRegistryKey(biz);
                var sdkValue = profile.GetSdkRegistryValue(biz);
                var sdkBytes = ToRegistryBytes(Registry.GetValue(registryKey, sdkValue, null));
                userRegistry.MIHOYOSDK_ADL_PROD = Encoding.UTF8.GetString(sdkBytes);
                userRegistry.Uid = ReadUid(profile, registryKey, biz, installPath, sdkBytes);
                if (isSaveGameConfig)
                    userRegistry.GENERAL_DATA = Encoding.UTF8.GetString(ToRegistryBytes(Registry.GetValue(registryKey, profile.DataRegistryValue, null)));
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to read registry: {ex.Message}", "Registry");
                DialogHelper.ShowInfo(App.Current.Language.SaveAccountErr);
            }
            if (!HasSavedLogin(userRegistry.MIHOYOSDK_ADL_PROD))
                return null;
            return JsonConvert.SerializeObject(userRegistry);
        }

        public void SetToRegistry(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
                throw new InvalidDataException("Invalid saved account file name.");
            var data = App.Current.DataModel;
            var biz = data.ActiveBiz;
            var profile = data.ActiveGame ?? throw new InvalidOperationException("No active game for account restoration.");
            string file = Path.Combine(Service.Shell.UserDataLocation.Resolve(), name);
            var userRegistry = JsonConvert.DeserializeObject<RegistryModel>(File.ReadAllText(file));
            var port = biz.IsGlobalServer() ? "Global" : "CN";
            if (userRegistry == null || !string.Equals(userRegistry.GameBiz, biz.Value, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(userRegistry.Port, port, StringComparison.Ordinal))
                throw new InvalidDataException("Saved account does not match the active game and server.");
            if (!HasSavedLogin(userRegistry.MIHOYOSDK_ADL_PROD))
                throw new InvalidDataException("Saved account has no login data.");

            var registryKey = profile.GetRegistryKey(biz);
            var sdkBytes = Encoding.UTF8.GetBytes(userRegistry.MIHOYOSDK_ADL_PROD);
            Registry.SetValue(registryKey, profile.GetSdkRegistryValue(biz), sdkBytes, RegistryValueKind.Binary);
            if (!string.IsNullOrEmpty(userRegistry.GENERAL_DATA) && userRegistry.GENERAL_DATA != "null")
                Registry.SetValue(registryKey, profile.DataRegistryValue, Encoding.UTF8.GetBytes(userRegistry.GENERAL_DATA));
            WriteUid(profile.Account, registryKey, biz, userRegistry.Uid, sdkBytes);
            Logger.Info($"Set {port} registry for [{profile.DisplayName}]: {name}", "Registry");
        }

        private static bool HasSavedLogin(string? login)
        {
            var value = login?.Trim('\0', ' ', '\r', '\n', '\t');
            return !string.IsNullOrEmpty(value) && value != "null";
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

        private static string ReadUid(GameProfile profile, string registryKey, GameBiz biz, string? installPath, byte[]? sdkBytes)
        {
            try
            {
                var account = profile.Account;
                if (account.UidSource == GameUidSource.LocalGameLog)
                    return ZenlessLocalAccount.ReadUid(registryKey, biz, installPath, sdkBytes) ?? "";
                if (account.UidRegistryValue is not { } valueName) return "";
                var value = Registry.GetValue(registryKey, valueName, null);
                if (account.UidSource == GameUidSource.RegistryText && value is byte[] bytes)
                    return Encoding.UTF8.GetString(bytes).Trim('\0', ' ', '\r', '\n', '\t');
                if (account.UidSource == GameUidSource.RegistryNumber)
                    return Convert.ToString(value) ?? "";
            }
            catch { }
            return "";
        }

        public static string GetCurrentUid(GameBiz biz, string? installPath = null)
        {
            try
            {
                var profile = GameProfiles.FindById(biz.Game);
                if (profile == null) return "";
                var key = profile.GetRegistryKey(biz);
                var sdkBytes = profile.Account.UidSource == GameUidSource.LocalGameLog
                    ? ToRegistryBytes(Registry.GetValue(key, profile.GetSdkRegistryValue(biz), null)) : null;
                return ReadUid(profile, key, biz, installPath, sdkBytes);
            }
            catch { return ""; }
        }

        /// <summary>只读取当前客户端的登录身份，用于首页账号列表。</summary>
        public static UserListModel? GetCurrentAccount(GameBiz biz, string? installPath = null)
        {
            try
            {
                var profile = GameProfiles.FindById(biz.Game);
                if (profile == null) return null;
                var key = profile.GetRegistryKey(biz);
                var bytes = ToRegistryBytes(Registry.GetValue(key, profile.GetSdkRegistryValue(biz), null));
                bool useFingerprint = profile.Account.UidSource == GameUidSource.LocalGameLog;
                if (useFingerprint && !ZenlessLocalAccount.HasLogin(bytes)) return null;
                string uid = ReadUid(profile, key, biz, installPath, bytes).Trim('\0', ' ', '\r', '\n', '\t');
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
                    GameBiz = biz.Value, Uid = uid, IsCurrent = true,
                    LoginFingerprint = useFingerprint ? ZenlessLocalAccount.GetLoginFingerprint(bytes) : null };
            }
            catch (Exception ex)
            {
                Logger.Warn($"Reading local login identity failed: {ex.GetType().Name}", "Account");
                return null;
            }
        }

        private static void WriteUid(GameAccountProfile account, string registryKey, GameBiz biz, string? uid, byte[] sdkBytes)
        {
            if (account.UidSource == GameUidSource.LocalGameLog)
            {
                ZenlessLocalAccount.RememberRestore(registryKey, biz, uid, sdkBytes);
                return;
            }
            if (string.IsNullOrWhiteSpace(uid) || account.UidRegistryValue is not { } valueName)
                return;
            try
            {
                if (account.UidSource == GameUidSource.RegistryText)
                {
                    Registry.SetValue(registryKey, valueName, Encoding.UTF8.GetBytes($"{uid}\0"), RegistryValueKind.Binary);
                }
                else if (account.UidSource == GameUidSource.RegistryNumber && int.TryParse(uid, out var uidValue))
                {
                    Registry.SetValue(registryKey, valueName, uidValue, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Write uid failed: {ex.Message}", "Registry");
            }
        }
    }
}
