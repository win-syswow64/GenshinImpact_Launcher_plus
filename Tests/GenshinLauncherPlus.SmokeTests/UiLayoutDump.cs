using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

/// <summary>
/// Prints the laid-out shell as text: one line per visual with its rectangle and the
/// text it shows. Used to check screen geometry without an image viewer:
///   dotnet GenshinLauncherPlus.SmokeTests.dll --ui-layout &lt;workspace-root&gt;
/// Pass a depth to skip the template plumbing, e.g. 4 for the top-level layout.
/// </summary>
internal static class UiLayoutDump
{
    public static int Run(string root, int width, int height, int minimumDepth)
    {
        Exception? error = null;
        // The shell needs an STA thread with the application resources in place.
        var thread = new Thread(() =>
        {
            try
            {
                var app = UiPreview.CreateApplication();
                foreach (string area in new[] { "home", "tools" })
                {
                    Console.WriteLine($"=== {area} @ {width}x{height} ===");
                    var failures = ShellFixture.Render(root, area, width, height, visual =>
                    {
                        var lines = new List<string>();
                        Walk(visual, visual, 0, minimumDepth, lines);
                        foreach (string line in lines) Console.WriteLine(line);
                    });
                    if (failures.Count > 0)
                    {
                        Console.WriteLine("binding failures:");
                        Console.WriteLine(ShellFixture.Describe(failures));
                    }

                    Console.WriteLine();
                }

                app.Shutdown();
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is null) return 0;
        Console.Error.WriteLine(error);
        return 1;
    }

    private static void Walk(DependencyObject node, Visual root, int depth, int minimumDepth, List<string> lines)
    {
        if (node is not FrameworkElement element) return;
        if (element.Visibility != Visibility.Visible) return;
        if (element is Rectangle or Ellipse) return;

        string? text = element switch
        {
            TextBlock block => block.Text,
            ContentControl control when control.Content is string value => value,
            _ => null,
        };
        bool interesting = depth >= minimumDepth
                           && (element is TextBlock or Button or Image or ProgressBar or ListBoxItem or Border or Panel);

        if (interesting)
        {
            var origin = element.TransformToAncestor(root).Transform(new Point(0, 0));
            string name = string.IsNullOrWhiteSpace(element.Name) ? "" : "#" + element.Name;
            string content = string.IsNullOrWhiteSpace(text) ? "" : " \"" + Truncate(text) + "\"";
            string collapsed = element.ActualWidth <= 0.5 || element.ActualHeight <= 0.5 ? "  [empty]" : "";
            lines.Add(string.Format(CultureInfo.InvariantCulture, "{0,-14}{1,-16} {2}{3}{4}",
                new string(' ', depth) + element.GetType().Name,
                name,
                string.Format(CultureInfo.InvariantCulture, "({0:0},{1:0}) {2:0}x{3:0}",
                    origin.X, origin.Y, element.ActualWidth, element.ActualHeight),
                content,
                collapsed));
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            Walk(VisualTreeHelper.GetChild(element, i), root, depth + 1, minimumDepth, lines);
    }

    private static string Truncate(string value) => value.Length <= 22 ? value : value[..22] + "…";
}
