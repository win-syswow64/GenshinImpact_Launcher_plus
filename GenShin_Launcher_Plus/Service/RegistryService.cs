using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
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
        private const string StarRailUidRegistryValue = "App_LastUserID_h2841727341";
        private const string GenshinLastUidRegistryValue = "__LastUid___h2153286551";
        private const string Honkai3LastUidRegistryValue = "GENERAL_DATA_V2_LastLoginUserId_h47158221";
        private sealed record RestoredZenlessAccount(GameBiz Game, DateTime AtUtc, string? Uid, byte[] LoginHash);
        private static readonly ConcurrentDictionary<string, RestoredZenlessAccount> RestoredZenlessAccounts =
            new(StringComparer.OrdinalIgnoreCase);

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
                    userRegistry.Uid = ReadUid(registryKey, biz, installPath, sdkBytes);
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
                    userRegistry.Uid = ReadUid(registryKey, biz, installPath, sdkBytes);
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
            WriteUid(registryKey, biz, userRegistry.Uid, sdkBytes);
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

        private static string ReadUid(string registryKey, GameBiz biz, string? installPath, byte[]? sdkBytes)
        {
            try
            {
                if (biz.Game == "zzz")
                {
                    if (sdkBytes == null || !HasZenlessLogin(sdkBytes)) return "";
                    if (string.IsNullOrWhiteSpace(installPath))
                        installPath = GameSearchService.FindGamePath(GameProfiles.ZZZ, biz.Server);
                    RestoredZenlessAccounts.TryGetValue(registryKey, out var restored);
                    return ZenlessLocalAccount.ReadLastGameUid(installPath, biz, restored?.AtUtc ?? default)
                        ?? (restored != null && restored.Game == biz &&
                            CryptographicOperations.FixedTimeEquals(restored.LoginHash, SHA256.HashData(sdkBytes)) ? restored.Uid : null)
                        ?? "";
                }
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

        public static string GetCurrentUid(GameBiz biz, string? installPath = null)
        {
            try
            {
                var profile = GameProfiles.FindById(biz.Game);
                if (profile == null) return "";
                var key = profile.GetRegistryKey(biz);
                var sdkBytes = biz.Game == "zzz" ? ToRegistryBytes(Registry.GetValue(key, profile.GetSdkRegistryValue(biz), null)) : null;
                return ReadUid(key, biz, installPath, sdkBytes);
            }
            catch { return ""; }
        }

        /// <summary>Read the client's local login identity without saving or restoring credentials.</summary>
        public static UserListModel? GetCurrentAccount(GameBiz biz, string? installPath = null)
        {
            try
            {
                var profile = GameProfiles.FindById(biz.Game);
                if (profile == null) return null;
                var key = profile.GetRegistryKey(biz);
                var bytes = ToRegistryBytes(Registry.GetValue(key, profile.GetSdkRegistryValue(biz), null));
                if (biz.Game == "zzz" && !HasZenlessLogin(bytes)) return null;
                string uid = ReadUid(key, biz, installPath, bytes).Trim('\0', ' ', '\r', '\n', '\t');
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
                    LoginFingerprint = biz.Game == "zzz" ? Convert.ToHexString(SHA256.HashData(bytes)) : null };
            }
            catch (Exception ex)
            {
                Logger.Warn($"Reading local login identity failed: {ex.GetType().Name}", "Account");
                return null;
            }
        }

        internal static string? GetZenlessLoginFingerprint(string? snapshot)
        {
            return HasSavedLogin(snapshot) ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot!))) : null;
        }

        private static bool HasZenlessLogin(ReadOnlySpan<byte> sdk)
        {
            sdk = sdk.Trim((byte)0);
            return !sdk.IsEmpty && !sdk.SequenceEqual("null"u8);
        }

        private static void WriteUid(string registryKey, GameBiz biz, string? uid, byte[] sdkBytes)
        {
            if (biz.Game == "zzz")
            {
                RestoredZenlessAccounts[registryKey] = new(biz, DateTime.UtcNow, ZenlessLocalAccount.NormalizeUid(uid),
                    SHA256.HashData(sdkBytes));
                return;
            }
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
