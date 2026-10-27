using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Community;
using GenShin_Launcher_Plus.Views;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

internal static class BrowserWindowVerification
{
    public static int Run(string output, string? onlyGame = null, string? language = null)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var results = new List<object>();
        int failed = 0;
        var thread = new Thread(() =>
        {
            var app = UiPreview.CreateApplication();
            app.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var auth = new CommunityAuthService(root: Path.Combine(output, "login-fixture"));
                    foreach (var size in new[] { new Size(480, 360), new Size(800, 540), new Size(1000, 750) })
                    {
                        var window = new CommunityLoginWindow(auth, auth.BeginLogin(CommunityRegion.China));
                        var root = (Grid)window.Content;
                        var footer = root.Children.OfType<Border>().Single();
                        var button = ((StackPanel)footer.Child).Children.OfType<Button>().Single();
                        foreach (bool enabled in new[] { false, true })
                        {
                            button.IsEnabled = enabled;
                            root.Measure(size); root.Arrange(new Rect(size)); root.UpdateLayout();
                            var bounds = button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize));
                            bool passed = bounds.Top >= 0 && bounds.Bottom <= size.Height && bounds.Right <= size.Width && bounds.Height >= 42;
                            if (!passed) failed++;
                            results.Add(new { kind = "login-footer", width = size.Width, height = size.Height, enabled, passed });
                            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                            bitmap.Render(root);
                            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var file = File.Create(Path.Combine(output, $"login-{size.Width}-{enabled}.png")); encoder.Save(file);
                        }
                        window.Close();
                    }
                    Save();
                    foreach (string biz in (onlyGame == null ? new[] { "honkai3_cn", "honkai3_global", "honkai3_os", "honkai3_jp", "honkai3_kr", "honkai3_asia", "genshin_cn", "starrail_cn", "zzz_cn" } : new[] { onlyGame }))
                    {
                        var window = new GameNoticeWindow(GameNoticeService.CreateLaunchInfo(new GameBiz(biz), language: language)!.Url)
                            { ShowActivated = false, ShowInTaskbar = false, WindowState = WindowState.Minimized };
                        try
                        {
                            var browser = ((Grid)window.Content).Children.OfType<WebView2>().Single();
                            var complete = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                            var certificateErrors = new List<string>();
                            var resourceErrors = new List<string>();
                            var scriptErrors = new List<string>();
                            browser.CoreWebView2InitializationCompleted += async (_, args) =>
                            {
                                if (!args.IsSuccess) { complete.TrySetException(args.InitializationException); return; }
                                browser.CoreWebView2.ServerCertificateErrorDetected += (_, error) => certificateErrors.Add(error.ErrorStatus.ToString());
                                browser.CoreWebView2.WebResourceResponseReceived += (_, response) =>
                                {
                                    if (response.Response.StatusCode >= 400 && Uri.TryCreate(response.Request.Uri, UriKind.Absolute, out var resource))
                                        resourceErrors.Add($"{response.Response.StatusCode} {resource.Host}{resource.AbsolutePath}");
                                };
                                browser.CoreWebView2.NavigationCompleted += (_, result) => complete.TrySetResult(result);
                                browser.CoreWebView2.GetDevToolsProtocolEventReceiver("Runtime.exceptionThrown").DevToolsProtocolEventReceived += (_, error) => scriptErrors.Add(error.ParameterObjectAsJson);
                                await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");
                            };
                            window.Show();
                            var navigation = await complete.Task.WaitAsync(TimeSpan.FromSeconds(40));
                            string text = "";
                            for (int attempt = 0; attempt < 30; attempt++)
                            {
                                await Task.Delay(500);
                                text = JsonSerializer.Deserialize<string>(await browser.ExecuteScriptAsync("document.body.innerText.slice(0,600)")) ?? "";
                                if (!string.IsNullOrWhiteSpace(text)) break;
                            }
                            bool passed = navigation.IsSuccess && certificateErrors.Count == 0 && !string.IsNullOrWhiteSpace(text);
                            if (!passed) failed++;
                            string diagnostic = await browser.ExecuteScriptAsync("JSON.stringify({url:location.href,ready:document.readyState,hidden:document.hidden,html:document.body.innerHTML.slice(0,600),vue:typeof Vue})");
                            var status = (TextBlock)window.FindName("StatusText");
                            var retry = (Button)window.FindName("RetryButton");
                            bool blankFailureVisible = string.IsNullOrWhiteSpace(text) && retry.IsVisible && status.IsVisible && !string.IsNullOrWhiteSpace(status.Text);
                            results.Add(new { kind = "notice-live", game = biz, passed, navigation = navigation.WebErrorStatus.ToString(), certificateErrors, resourceErrors, scriptErrors, diagnostic, contentCharacters = text.Length, blankFailureVisible });
                            Console.WriteLine($"Notice {biz}: {(passed ? "PASS" : "FAIL")}; certificate errors={certificateErrors.Count}; text length={text.Length}");
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            results.Add(new { kind = "notice-live", game = biz, passed = false, error = ex.GetType().Name });
                            Console.WriteLine($"Notice {biz}: FAIL {ex.GetType().Name}");
                        }
                        finally { window.Close(); Save(); }
                    }
                }
                catch (Exception ex) { failed++; Console.Error.WriteLine(ex); }
                finally { app.Shutdown(); }
            });
            app.Run();
        });
        void Save() => File.WriteAllText(Path.Combine(output, "browser-windows.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        return failed == 0 ? 0 : 1;
    }
}
