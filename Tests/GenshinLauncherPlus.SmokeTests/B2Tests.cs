using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;

internal static class B2Tests
{
    public static Task RunAsync(Action<string, bool> check)
    {
        check("B2 settings expose per-game capabilities",
            GameSettingsService.GetCapabilities(new GameBiz("genshin_cn")) ==
            (GameSettingCapability.Resolution | GameSettingCapability.VoiceLanguage | GameSettingCapability.GenshinHdr) &&
            GameSettingsService.GetCapabilities(new GameBiz("starrail_global")) ==
            (GameSettingCapability.Resolution | GameSettingCapability.Fps | GameSettingCapability.VoiceLanguage));
        check("B2 settings reject unsafe resolution bounds",
            !GameSettingsService.ValidateResolution(new GameResolutionSetting(319, 1080, false), out _) &&
            GameSettingsService.ValidateResolution(new GameResolutionSetting(1920, 1080, true), out _));

        var originalJson = "{\"width\":1920,\"unknown\":{\"keep\":true}}";
        var updated = GameSettingsService.TryUpdateJsonField(
            originalJson, "width", JsonValue.Create(2560)!, createWhenMissing: false, out var updatedJson);
        var updatedNode = updatedJson == null ? null : JsonNode.Parse(updatedJson);
        check("B2 settings preserve unknown JSON fields", updated &&
            updatedNode?["width"]?.GetValue<int>() == 2560 &&
            updatedNode["unknown"]?["keep"]?.GetValue<bool>() == true);
        check("B2 settings reject malformed JSON without overwrite",
            !GameSettingsService.TryUpdateJsonField("{bad", "width", JsonValue.Create(1)!, false, out var noJson) &&
            noJson == null);
        check("B2 settings can create a missing JSON object",
            GameSettingsService.TryUpdateJsonField(null, "FPS", JsonValue.Create(60)!, true, out var createdJson) &&
            JsonNode.Parse(createdJson!)?["FPS"]?.GetValue<int>() == 60);

        var dx12 = new GameDXConfig
        {
            EnableDXSwitch = true,
            CmdArgs = "-use-d3d12",
        };
        check("B2 DX12 uses the official safe argument", GameLaunchService.GetSafeDX12Arguments(dx12) == "-use-d3d12");
        check("B2 DX12 rejects shell control characters",
            GameLaunchService.GetSafeDX12Arguments(new GameDXConfig
            {
                EnableDXSwitch = true,
                CmdArgs = "-use-d3d12 & whoami",
            }) == "");
        check("B2 CMD mode rejects shell injection", !CommandLineSafety.IsSafeForCommandShell("-foo & whoami"));
        check("B2 CMD mode rejects variable expansion", !CommandLineSafety.IsSafeForCommandShell("-foo %PATH%"));
        check("B2 CMD mode accepts ordinary quoted arguments", CommandLineSafety.IsSafeForCommandShell("-foo \"中文路径\""));

        var shellRequest = new GameLaunchRequest(
            new GameBiz("genshin_global"),
            @"C:\Games\原神 Client",
            @"C:\Games\原神 Client\GenshinImpact.exe",
            "-screen-width 1920",
            @"C:\Games\原神 Client",
            GameLaunchMode.CommandShell,
            UseRunAs: false);
        var shellArguments = GameLaunchService.BuildCommandShellArguments(shellRequest);
        check("B2 CMD mode quotes Chinese and space paths",
            shellArguments.Contains("\"C:\\Games\\原神 Client\"", StringComparison.Ordinal) &&
            shellArguments.Contains("GenshinImpact.exe", StringComparison.Ordinal));
        check("B2 launch arguments combine base and custom options",
            GameLaunchService.CombineArguments("-screen-width 1920", "-force-d3d12") ==
            "-screen-width 1920 -force-d3d12");

        var contentFixture = """
        {"retcode":0,"data":{"content":{"banners":[
          {"image":{"url":"https://example.com/banner.jpg","link":"https://example.com/event"}},
          {"image":{"url":"javascript:alert(1)","link":"https://example.com/bad"}}
        ],"posts":[
          {"type":"POST_TYPE_ACTIVITY","title":"公告","link":"https://example.com/news","date":"2026-09-20"},
          {"type":"POST_TYPE_ACTIVITY","title":"恶意链接","link":"javascript:alert(1)","date":"2026-09-20"}
        ]}}}
        """;
        var content = HoYoPlayApiService.ParseGameLauncherContent(contentFixture);
        check("B2 news parser keeps official HTTP(S) items", content.News.Count == 1 && content.Banners.Count == 1);
        check("B2 news parser maps activity category", content.News.FirstOrDefault()?.Category == "活动");

        var availabilityFixture = JsonSerializer.Deserialize<HoYoApiResponse<GameInfoResponse>>(
            """{"retcode":0,"data":{"games":[{"id":"1Z8W5NHUQb","biz":"hk4e_cn","display_status":"LAUNCHER_GAME_DISPLAY_STATUS_RESERVATION_ENABLED","display":{"introduction":"coming"},"reservation":{"link":"https://example.com/reserve"}}]}}""");
        var gameInfo = availabilityFixture?.Data?.Games.SingleOrDefault();
        check("B2 reservation fixture parses status and link",
            gameInfo?.DisplayStatus == "LAUNCHER_GAME_DISPLAY_STATUS_RESERVATION_ENABLED" &&
            gameInfo.Reservation?.Link == "https://example.com/reserve");
        var dxFixture = JsonSerializer.Deserialize<HoYoApiResponse<GetDXConfigsResponse>>(
            """{"retcode":0,"data":{"dx_configs":[{"game":{"id":"1Z8W5NHUQb"},"enable_dx_switch":true,"cmd_args":"-use-d3d12","support_list":["NVIDIA"]}]}}""");
        check("B2 DX12 fixture parses GPU support configuration",
            dxFixture?.Data?.DXConfigs.SingleOrDefault()?.SupportList.Contains("NVIDIA") == true);

        var cnNotice = GameNoticeService.CreateLaunchInfo(new GameBiz("genshin_cn"), "123456789", "zh-CN");
        var globalNotice = GameNoticeService.CreateLaunchInfo(new GameBiz("genshin_global"), "bad", "en-US");
        check("B2 CN notice uses the CN game biz and UID", cnNotice is not null &&
            cnNotice.Url.Contains("game_biz=hk4e_cn", StringComparison.Ordinal) &&
            cnNotice.Url.Contains("uid=123456789", StringComparison.Ordinal));
        check("B2 global notice uses the overseas host and safe fallback UID", globalNotice is not null &&
            globalNotice.Url.StartsWith("https://sdk.hoyoverse.com/", StringComparison.Ordinal) &&
            globalNotice.Url.Contains("uid=100000000", StringComparison.Ordinal));
        var honkaiGlobalNotice = GameNoticeService.CreateLaunchInfo(new GameBiz("honkai3_global"), "123", "en-US");
        check("B2 notice maps Honkai 3 global clients to bh3_os", honkaiGlobalNotice is not null &&
            honkaiGlobalNotice.Url.Contains("game_biz=bh3_os", StringComparison.Ordinal) &&
            honkaiGlobalNotice.Url.Contains("sign_type=2", StringComparison.Ordinal));
        check("B2 notice rejects unknown game identities", GameNoticeService.CreateLaunchInfo(new GameBiz("unknown_cn")) == null);

        var root = Path.Combine(Path.GetTempPath(), "glp-b2-" + Guid.NewGuid().ToString("N"));
        var oldDirectory = Directory.GetCurrentDirectory();
        try
        {
            Directory.CreateDirectory(root);
            Directory.SetCurrentDirectory(root);
            var data = new DataModel();
            data.SetLaunchArguments("genshin_cn", "-cn-only");
            data.SetLaunchArguments("genshin_global", "-global-only");
            check("B2 launch settings stay isolated by GameBiz",
                data.GetLaunchArguments("genshin_cn") == "-cn-only" &&
                data.GetLaunchArguments("genshin_global") == "-global-only");
            check("B2 SDK registry value follows the selected server",
                GameProfiles.Genshin.GetSdkRegistryValue(new GameBiz("genshin_cn")) !=
                GameProfiles.Genshin.GetSdkRegistryValue(new GameBiz("genshin_global")));

            var install = Path.Combine(root, "游戏 客户端");
            Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(install, "config.ini"), "exe_file_name=GenshinImpact.exe\n");
            File.WriteAllBytes(Path.Combine(install, "GenshinImpact.exe"), new byte[] { 0 });
            data.Width = "1920";
            data.Height = "1080";
            data.FullSize = 1;
            data.SetUseThirdPartyTool("genshin_global", false);
            data.SetEnableDX12("genshin_global", true);
            var session = new LauncherSession(data);
            var request = new GameLaunchService(session).BuildRequest(
                new GameBiz("genshin_global"), install, dx12, out var buildError);
            check("B2 launch builds an exact executable request for space paths",
                request != null && buildError == null &&
                request.ExecutablePath.EndsWith("GenshinImpact.exe", StringComparison.Ordinal) &&
                request.Arguments.Contains("-use-d3d12", StringComparison.Ordinal));

            var tool = Path.Combine(root, "工具.cmd");
            File.WriteAllText(tool, "@echo off\n");
            data.SetThirdPartyToolPath("genshin_global", tool);
            data.SetUseThirdPartyTool("genshin_global", true);
            var toolRequest = new GameLaunchService(session).BuildRequest(
                new GameBiz("genshin_global"), install, dx12, out _);
            check("B2 third-party CMD tools keep the selected GameBiz", toolRequest?.Mode == GameLaunchMode.ThirdPartyTool &&
                toolRequest.ThirdPartyToolPath == Path.GetFullPath(tool));
        }
        finally
        {
            Directory.SetCurrentDirectory(oldDirectory);
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }

        return Task.CompletedTask;
    }
}
