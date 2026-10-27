using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Community;
using Microsoft.Web.WebView2.Wpf;

// Opt-in, read-only account verification. IPC input is memory-only and never logged.
internal static class AccountVerification
{
    public static async Task<int> VerifyRecordsAsync(string output)
    {
        output = Path.GetFullPath(output);
        var auth = new CommunityAuthService(root: Path.Combine(output, "private-community"));
        var records = new CommunityRecordService(auth, Path.Combine(output, "private-cache"));
        var results = new List<object>();
        int failures = 0;
        foreach (var account in auth.GetAccounts())
        foreach (string game in new[] { "genshin", "starrail", "zzz" })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var roles = await auth.GetRolesAsync(account, game, deadline.Token);
            results.Add(new { game, stage = "roles", count = roles.Count });
            foreach (var role in roles)
            foreach (var kind in Enum.GetValues<CommunityPageKind>().Where(x => x.RequiredGame() is "" || x.RequiredGame() == game))
            {
                try
                {
                    var page = await records.GetPageAsync(role, kind, forceRefresh: true, cancellationToken: deadline.Token);
                    results.Add(new { game, stage = kind.ToString(), status = page.FromCache ? "CACHE" : "PASS", hasData = page.HasData });
                    Console.WriteLine($"{game} {kind}: {(page.FromCache ? "CACHE" : "PASS")}");
                }
                catch (Exception ex)
                {
                    failures++;
                    int? code = (ex as CommunityApiException)?.Retcode;
                    results.Add(new { game, stage = kind.ToString(), status = "FAIL", error = ex.GetType().Name, code });
                    Console.WriteLine($"{game} {kind}: {ex.GetType().Name}; code={code}");
                }
            }
        }
        File.WriteAllText(Path.Combine(output, "community-records.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return failures == 0 ? 0 : 1;
    }

    public static int Run(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                typeof(Application).GetField("_resourceAssembly", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(null, typeof(GenShin_Launcher_Plus.App).Assembly);
                var app = new GenShin_Launcher_Plus.App(false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.LoadProgramCore.LoadLanguageCore();
                var extraction = new List<object>();
                var registry = new RegistryService();
                foreach (var biz in GameProfiles.All.SelectMany(x => x.GetSupportedServers()).Distinct())
                {
                    app.DataModel.ActiveGameBiz = biz.Value;
                    string? data = registry.GetFromRegistry("verification", biz.IsGlobalServer() ? "Global" : "CN", false);
                    var account = data == null ? null : Newtonsoft.Json.JsonConvert.DeserializeObject<RegistryModel>(data);
                    extraction.Add(new { game = biz.Value, extracted = account != null && !string.IsNullOrWhiteSpace(account.MIHOYOSDK_ADL_PROD),
                        hasUid = !string.IsNullOrWhiteSpace(account?.Uid) });
                }
                File.WriteAllText(Path.Combine(output, "game-account-extraction.json"), JsonSerializer.Serialize(extraction, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine("Game account extraction checked; report contains availability only.");
                var auth = new CommunityAuthService(root: Path.Combine(output, "private-community"));
                var session = auth.BeginLogin(CommunityRegion.China);
                var window = new GenShin_Launcher_Plus.Views.CommunityLoginWindow(auth, session);
                var browser = ((Panel)window.Content).Children.OfType<WebView2>().Single();
                using var closed = new CancellationTokenSource();
                window.Closed += (_, _) => closed.Cancel();
                string pipeName = "GLP.Verification.Login." + Environment.ProcessId;
                Console.WriteLine("Login control pipe: " + pipeName);
                _ = Task.Run(async () =>
                {
                    while (!closed.IsCancellationRequested)
                    {
                        try
                        {
                            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                            await pipe.WaitForConnectionAsync(closed.Token);
                            using var reader = new StreamReader(pipe);
                            using var writer = new StreamWriter(pipe) { AutoFlush = true };
                            string? line = await reader.ReadLineAsync(closed.Token);
                            using var request = JsonDocument.Parse(line ?? "{}");
                            var command = request.RootElement.Clone();
                            string result = await app.Dispatcher.InvokeAsync(() => HandleAsync(command)).Task.Unwrap();
                            await writer.WriteLineAsync(result);
                        }
                        catch (OperationCanceledException) { break; }
                        catch (Exception ex) { Console.WriteLine("Login control error: " + ex.GetType().Name); }
                    }
                });
                async Task<string> HandleAsync(JsonElement command)
                {
                    if (browser.CoreWebView2 == null) return "{\"status\":\"browser_not_ready\"}";
                    var uri = new Uri(browser.CoreWebView2.Source);
                    if (uri.Scheme != "https" || !(uri.Host.EndsWith(".mihoyo.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".miyoushe.com", StringComparison.OrdinalIgnoreCase)))
                        return "{\"status\":\"non_official_page\"}";
                    string op = command.GetProperty("op").GetString()!;
                    Task<string> Script(string script) => browser.ExecuteScriptAsync("(()=>{const d=document.querySelector('iframe')?.contentDocument||document;return " + script.Replace("document.", "d.", StringComparison.Ordinal) + ";})()");
                    if (op == "inspect") return await Script("JSON.stringify({url:location.origin+location.pathname,inputs:[...document.querySelectorAll('input')].map(x=>({type:x.type,placeholder:x.placeholder})),buttons:[...document.querySelectorAll('button,a,[role=button],label,span')].map(x=>x.innerText).filter(Boolean),frames:[...document.querySelectorAll('iframe')].map(x=>x.src),body:document.body.innerText.slice(0,1800)})");
                    if (op == "click")
                    {
                        string text = JsonSerializer.Serialize(command.GetProperty("text").GetString());
                        return await Script($"(()=>{{const e=[...document.querySelectorAll('button,a,span,div,label')].find(x=>x.innerText?.trim()==={text}&&x.children.length<3);if(e) e.click();return !!e;}})()");
                    }
                    if (op == "fill")
                    {
                        string phone = JsonSerializer.Serialize(command.GetProperty("phone").GetString());
                        string password = JsonSerializer.Serialize(command.GetProperty("password").GetString());
                        return await Script($"(()=>{{const a=[...document.querySelectorAll('input')].filter(x=>x.offsetWidth>0);const p=a.find(x=>x.type==='password');const u=a.find(x=>/手机|账号|邮箱/.test(x.placeholder)&&x.type!=='password');if(!p||!u)return 'fields_missing';const set=(e,v)=>{{Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(e,v);e.dispatchEvent(new Event('input',{{bubbles:true}}));e.dispatchEvent(new Event('change',{{bubbles:true}}));}};set(u,{phone});set(p,{password});return 'filled';}})()");
                    }
                    if (op == "verify")
                    {
                        try
                        {
                            var cookies = await browser.CoreWebView2.CookieManager.GetCookiesAsync("https://" + CommunityAuthService.GetHost(CommunityRegion.China));
                            var account = await auth.CompleteLoginAsync(session.Id, string.Join("; ", cookies.Select(x => x.Name + "=" + x.Value)), closed.Token);
                            var rows = new List<object>();
                            var records = new CommunityRecordService(auth, Path.Combine(output, "private-cache"));
                            foreach (string game in new[] { "genshin", "starrail", "zzz" })
                            {
                                var roles = await auth.GetRolesAsync(account, game, closed.Token);
                                rows.Add(new { game, stage = "roles", count = roles.Count, status = "PASS" });
                                foreach (var role in roles)
                                {
                                    try
                                    {
                                        var daily = await records.GetDailyNoteAsync(role, true, closed.Token);
                                        rows.Add(new { game, stage = "daily-note", status = daily.FromCache ? "CACHE" : "PASS", privacyDisabled = daily.PrivacyDisabled });
                                    }
                                    catch (Exception ex) { rows.Add(new { game, stage = "daily-note", status = ex.GetType().Name }); }
                                }
                            }
                            string report = JsonSerializer.Serialize(new { login = "PASS", results = rows }, new JsonSerializerOptions { WriteIndented = true });
                            File.WriteAllText(Path.Combine(output, "community-account.json"), report);
                            return JsonSerializer.Serialize(new { login = "PASS", resultCount = rows.Count });
                        }
                        catch (Exception ex) { return JsonSerializer.Serialize(new { login = "NOT_VERIFIED", reason = ex.GetType().Name }); }
                    }
                    return "{\"status\":\"unknown_operation\"}";
                }
                window.ShowDialog();
                app.Shutdown();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure != null) { Console.Error.WriteLine(failure.GetType().Name); return 1; }
        return 0;
    }
}
