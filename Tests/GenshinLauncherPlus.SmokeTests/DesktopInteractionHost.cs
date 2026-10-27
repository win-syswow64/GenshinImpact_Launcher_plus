using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

internal static class DesktopInteractionHost
{
    public static int Run(string folder)
    {
        Directory.CreateDirectory(folder);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                typeof(Application).GetField("_resourceAssembly", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(null, typeof(GenShin_Launcher_Plus.App).Assembly);
                var app = new GenShin_Launcher_Plus.App(initializeRuntimeServices: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var window = new GenShin_Launcher_Plus.MainWindow { Width = 1280, Height = 800, Title = "GLP Desktop Interaction Test" };
                app.MainWindow = window;
                window.Show();
                File.WriteAllText(Path.Combine(folder, "ready.json"), JsonSerializer.Serialize(new
                { pid = Environment.ProcessId, hwnd = new WindowInteropHelper(window).Handle.ToInt64() }));
                var deadline = Stopwatch.StartNew();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                timer.Tick += (_, _) =>
                {
                    string captureRequest = Path.Combine(folder, "capture-request.json");
                    if (File.Exists(captureRequest))
                    {
                        using var request = JsonDocument.Parse(File.ReadAllText(captureRequest));
                        File.Delete(captureRequest);
                        string name = request.RootElement.GetProperty("name").GetString()!;
                        long handle = request.RootElement.GetProperty("hwnd").GetInt64();
                        var target = app.Windows.Cast<Window>().FirstOrDefault(x => new WindowInteropHelper(x).Handle.ToInt64() == handle);
                        bool captured = false;
                        if (target?.Content is FrameworkElement content && Path.GetFileName(name) == name)
                        {
                            content.UpdateLayout();
                            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
                                (int)Math.Ceiling(content.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                            bitmap.Render(content);
                            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                            using var file = File.Create(Path.Combine(folder, name + ".png"));
                            encoder.Save(file); captured = true;
                        }
                        File.WriteAllText(Path.Combine(folder, "capture-result.json"), JsonSerializer.Serialize(new { name, captured }));
                    }
                    if (!File.Exists(Path.Combine(folder, "stop")) && deadline.Elapsed < TimeSpan.FromMinutes(5)) return;
                    timer.Stop(); window.RequestExit(); window.Close(); app.Shutdown();
                };
                timer.Start();
                app.Run();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (failure == null) return 0;
        File.WriteAllText(Path.Combine(folder, "host-error.txt"), failure.ToString());
        return 1;
    }
}
