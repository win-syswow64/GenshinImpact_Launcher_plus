namespace GenShin_Launcher_Plus.Models
{
    /// <summary>
    /// 游戏及区服的组合键。安装路径、缓存和本地状态按此键隔离。
    /// </summary>
    public record struct GameBiz
    {
        private string _value;
        public string Value => _value ?? "";

        public string Game => Value.Contains('_') ? Value[..Value.IndexOf('_')] : Value;
        public string Server => Value.Contains('_') ? Value[(Value.IndexOf('_') + 1)..] : "";

        public GameBiz(string? value) => _value = value ?? "";

        // 原神
        public const string genshin_cn = "genshin_cn";
        public const string genshin_global = "genshin_global";
        public const string genshin_bilibili = "genshin_bilibili";

        // 崩坏：星穹铁道
        public const string starrail_cn = "starrail_cn";
        public const string starrail_global = "starrail_global";
        public const string starrail_bilibili = "starrail_bilibili";

        // 绝区零
        public const string zzz_cn = "zzz_cn";
        public const string zzz_global = "zzz_global";
        public const string zzz_bilibili = "zzz_bilibili";

        public const string petitplanet_cn = "petitplanet_cn";
        public const string petitplanet_global = "petitplanet_global";

        // 崩坏3
        public const string honkai3_cn = "honkai3_cn";
        public const string honkai3_global = "honkai3_global";
        // 国际服地区共用部分资源，各自保留启动器 ID、注册表键和安装身份。
        public const string honkai3_os = "honkai3_os";
        public const string honkai3_jp = "honkai3_jp";
        public const string honkai3_kr = "honkai3_kr";
        public const string honkai3_asia = "honkai3_asia";

        public bool IsKnown() => GameProfiles.ContainsChannel(Value);

        public bool IsChinaServer() => Server is "cn";
        public bool IsGlobalServer() => Server is "global" or "os" or "jp" or "kr" or "asia";
        public bool IsBilibili() => Server is "bilibili";
        public bool IsHonkai3Subregion() => Value is honkai3_os or honkai3_jp or honkai3_kr or honkai3_asia;

        /// <summary>仅判断磁盘客户端的区服归属，安装目录仍按完整 GameBiz 保存。</summary>
        public bool MatchesInstalledServer(string? detectedServer) => string.IsNullOrEmpty(detectedServer)
            || string.Equals(Server, detectedServer, StringComparison.OrdinalIgnoreCase)
            || (IsHonkai3Subregion() || Value == honkai3_global) && detectedServer is "global" or "os" or "jp" or "kr" or "asia";

        public override string ToString() => Value;

        public static implicit operator GameBiz(string? value) => new(value);
        public static implicit operator string(GameBiz value) => value.Value;
    }
}
