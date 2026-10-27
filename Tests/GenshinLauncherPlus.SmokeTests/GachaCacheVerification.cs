using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json.Linq;

internal static class GachaCacheVerification
{
    public static async Task<int> RunAsync(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var results = new List<object>();
        int failures = 0;
        void Record(string game, string stage, string status, object? detail = null)
        {
            results.Add(new { game, stage, status, detail });
            Console.WriteLine($"{game} {stage}: {status} {JsonSerializer.Serialize(detail)}");
            File.WriteAllText(Path.Combine(output, "gacha-cache.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        }
        foreach (var profile in GameProfiles.All.Where(x => x.Id is "genshin" or "starrail" or "zzz"))
        foreach (var biz in profile.GetSupportedServers())
        {
            string stage = "discovery";
            string? link = null;
            try
            {
                var installed = GameSearchService.FindGame(profile, biz.Server);
                if (installed == null) { Record(biz.Value, stage, "UNAVAILABLE"); continue; }
                Record(biz.Value, stage, "PASS");
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                stage = "cache-link";
                link = await GachaCacheReader.FindAsync(biz, installed.Path, deadline.Token);
                Record(biz.Value, stage, "PASS");
                stage = "fetch";
                var rows = await new GachaSyncService().FetchAsync(biz, link, null, deadline.Token);
                Record(biz.Value, stage, "PASS", new { records = rows.Count, pools = rows.Select(x => x.Pool).Distinct().Count() });
                stage = "archive-roundtrip";
                // Never persist real records or authorization URLs in the report.
                var parsed = GachaArchiveService.Parse(GachaArchiveService.Export(rows));
                if (parsed.Count != rows.Count) throw new InvalidDataException();
                Record(biz.Value, stage, "PASS", new { records = parsed.Count });
                stage = "incremental";
                var incremental = await new GachaSyncService().FetchIncrementalAsync(biz, link, rows, rows.FirstOrDefault()?.Uid, null, deadline.Token);
                Record(biz.Value, stage, "PASS", new { newRecords = incremental.Count });
            }
            catch (Exception ex)
            {
                failures++;
                var code = Regex.Match(ex.Message, @"retcode (-?\d+)");
                Record(biz.Value, stage, "FAIL", new { error = ex.GetType().Name, code = code.Success ? code.Groups[1].Value : null });
                if (stage == "fetch" && link != null)
                {
                    try
                    {
                        var config = GachaSyncService.GetConfiguration(biz);
                        var auth = GachaSyncService.ParseAuthorization(link, biz);
                        var fields = new Uri(link).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                            .Where(x => !new[] { "page", "size", "end_id", "gacha_type", "real_gacha_type" }.Contains(x.Split('=')[0])).ToArray();
                        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
                        var parameter = biz.Game == "zzz" ? "real_gacha_type" : "gacha_type";
                        var response = JObject.Parse(await client.GetStringAsync(config.Endpoint + "?" + string.Join("&", fields) + $"&{parameter}={config.Types[0]}&page=1&size=20&end_id=0"));
                        string message = (string?)response["message"] ?? "";
                        string reason = message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ? "authorization-timeout" : message.Contains("authkey", StringComparison.OrdinalIgnoreCase) ? "authorization-error" : message.Contains("param", StringComparison.OrdinalIgnoreCase) ? "parameter-error" : "other";
                        Record(biz.Value, "original-parameters-probe", "INFO", new { code = (int?)response["retcode"], reason, omittedKeys = fields.Select(x => Uri.UnescapeDataString(x.Split('=')[0])).Where(x => !auth.ContainsKey(x)).Distinct().ToArray() });
                    }
                    catch (Exception probeError) { Record(biz.Value, "original-parameters-probe", "FAIL", new { error = probeError.GetType().Name }); }
                }
            }
        }
        return failures == 0 ? 0 : 1;
    }
}
