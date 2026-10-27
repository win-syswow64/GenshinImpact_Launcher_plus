using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.Service.Shell;

namespace GenShin_Launcher_Plus.Service.Community;

/// <summary>
/// Stores the optional game-login credential for the current Windows user.
/// The file contains only DPAPI-protected values; the plaintext stoken and mid
/// are never serialized, logged, or exposed through the view model.
/// </summary>
public sealed class GameAuthCredentialStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private GameAuthCredential? _credential;
    private DateTimeOffset? _updatedAt;

    public GameAuthCredentialStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(UserDataLocation.Resolve(), "Community", "game-auth.json"));
        Load();
    }

    public string StoragePath => _path;

    public bool HasCredential
    {
        get { lock (_gate) return _credential != null; }
    }

    public DateTimeOffset? LastUpdated
    {
        get { lock (_gate) return _updatedAt; }
    }

    public bool TryGet(out GameAuthCredential credential)
    {
        lock (_gate)
        {
            if (_credential is null)
            {
                credential = null!;
                return false;
            }

            credential = _credential;
            return true;
        }
    }

    public void Save(GameAuthCredential credential)
    {
        if (credential is null) throw new ArgumentNullException(nameof(credential));
        if (string.IsNullOrWhiteSpace(credential.Stoken))
            throw new ArgumentException("stoken 不能为空。", nameof(credential));
        if (string.IsNullOrWhiteSpace(credential.Mid))
            throw new ArgumentException("mid 不能为空。", nameof(credential));

        var updated = DateTimeOffset.UtcNow;
        var document = new JObject
        {
            ["version"] = 1,
            ["protected_stoken"] = CommunitySecretProtector.Protect(credential.Stoken.Trim()),
            ["protected_mid"] = CommunitySecretProtector.Protect(credential.Mid.Trim()),
            ["aid"] = credential.Aid.HasValue ? new JValue(credential.Aid.Value) : JValue.CreateNull(),
            ["updated_at"] = updated,
        };

        lock (_gate)
        {
            AtomicJsonFile.Write(_path, document);
            _credential = credential with
            {
                Stoken = credential.Stoken.Trim(),
                Mid = credential.Mid.Trim(),
            };
            _updatedAt = updated;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _credential = null;
            _updatedAt = null;
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return;
            try
            {
                var document = JObject.Parse(AtomicJsonFile.Read(_path));
                string protectedStoken = Text(document["protected_stoken"]);
                string protectedMid = Text(document["protected_mid"]);
                if (string.IsNullOrWhiteSpace(protectedStoken) || string.IsNullOrWhiteSpace(protectedMid)) return;

                string stoken = CommunitySecretProtector.Unprotect(protectedStoken);
                string mid = CommunitySecretProtector.Unprotect(protectedMid);
                if (string.IsNullOrWhiteSpace(stoken) || string.IsNullOrWhiteSpace(mid)) return;

                long? aid = null;
                if (long.TryParse(Text(document["aid"]), out long parsedAid) && parsedAid > 0) aid = parsedAid;
                _credential = new GameAuthCredential(stoken, mid, aid);
                if (DateTimeOffset.TryParse(Text(document["updated_at"]), out var updated)) _updatedAt = updated;
            }
            catch (Exception)
            {
                // A credential encrypted by another Windows user or a partially
                // written file is treated as absent; no secret is surfaced.
                _credential = null;
                _updatedAt = null;
            }
        }
    }

    private static string Text(JToken? token)
        => token == null || token.Type is JTokenType.Null or JTokenType.Undefined
            ? string.Empty
            : token.Type == JTokenType.String ? token.Value<string>() ?? string.Empty : token.ToString();
}

/// <summary>Extracts the game-login fields from the formats users commonly paste.</summary>
public static class GameAuthCredentialParser
{
    public static bool TryCreate(
        string? stokenInput,
        string? midInput,
        string? cookieHeader,
        out GameAuthCredential credential,
        out string error)
    {
        string stoken = ReadCookieValue(stokenInput, "stoken_v2", "stoken") ?? stokenInput?.Trim() ?? string.Empty;
        string mid = ReadCookieValue(midInput, "mid", "ltmid_v2", "ltmid") ?? midInput?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(mid))
            mid = ReadCookieValue(cookieHeader, "ltmid_v2", "ltmid", "mid") ?? string.Empty;

        long? aid = ParseLong(ReadCookieValue(cookieHeader,
            "ltuid_v2", "ltuid", "stuid_v2", "stuid", "account_id_v2", "account_id"));

        if (string.IsNullOrWhiteSpace(stoken))
        {
            credential = null!;
            error = "请输入 stoken，或在 cookie 中提供 stoken。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(mid))
        {
            credential = null!;
            error = "未找到 mid；请填写 mid，或粘贴包含 ltmid 的 cookie。";
            return false;
        }

        credential = new GameAuthCredential(stoken, mid, aid);
        error = string.Empty;
        return true;
    }

    public static string? ReadCookieValue(string? input, params string[] names)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string part in input.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = part.IndexOf('=');
            if (separator <= 0) continue;
            string name = part[..separator].Trim();
            if (!wanted.Contains(name)) continue;
            string value = part[(separator + 1)..].Trim().Trim('"');
            if (value.Length > 0) return value;
        }
        return null;
    }

    private static long? ParseLong(string? value)
        => long.TryParse(value, out long parsed) && parsed > 0 ? parsed : null;
}
