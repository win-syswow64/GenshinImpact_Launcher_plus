using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using GenShin_Launcher_Plus.Service.Library;

namespace GenShin_Launcher_Plus.Controls;

public sealed class PlayTimeChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<PlayTimeChartPoint>), typeof(PlayTimeChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public IReadOnlyList<PlayTimeChartPoint>? Points { get => (IReadOnlyList<PlayTimeChartPoint>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public static readonly DependencyProperty BarBrushProperty = DependencyProperty.Register(nameof(BarBrush), typeof(Brush), typeof(PlayTimeChart), new FrameworkPropertyMetadata(Brushes.LightSkyBlue, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(nameof(LabelBrush), typeof(Brush), typeof(PlayTimeChart), new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(nameof(GridBrush), typeof(Brush), typeof(PlayTimeChart), new FrameworkPropertyMetadata(Brushes.DimGray, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush BarBrush { get => (Brush)GetValue(BarBrushProperty); set => SetValue(BarBrushProperty, value); }
    public Brush LabelBrush { get => (Brush)GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public PlayTimeChart()
    {
        SetResourceReference(BarBrushProperty, "AccentBrush");
        SetResourceReference(LabelBrushProperty, "TextFillSecondaryBrush");
        SetResourceReference(GridBrushProperty, "PanelStrokeBrush");
    }
    private const double Left = 40, Top = 12, Bottom = 30;
    private FormattedText Label(string text) => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, LabelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        double width = Math.Max(0, ActualWidth - Left - 8), height = Math.Max(0, ActualHeight - Top - Bottom);
        if (width <= 0 || height <= 0) return;
        double max = Math.Max(1, Math.Ceiling(Points?.Select(x => x.Duration.TotalHours).DefaultIfEmpty(0).Max() ?? 0));
        var line = new Pen(GridBrush, 1);
        for (int i = 0; i <= 2; i++)
        {
            double y = Top + height * i / 2;
            dc.DrawLine(line, new Point(Left, y), new Point(Left + width, y));
            dc.DrawText(Label((max * (2 - i) / 2).ToString("0.#", CultureInfo.InvariantCulture) + "h"), new Point(2, y - 6));
        }
        if (Points is not { Count: > 0 }) return;
        double step = width / Points.Count;
        for (int i = 0; i < Points.Count; i++)
        {
            double x = Left + step * (i + .5), h = Math.Max(0, height * Points[i].Duration.TotalHours / max);
            if (h > 0) dc.DrawRoundedRectangle(BarBrush, null, new Rect(x - Math.Min(24, step * .45) / 2, Top + height - h, Math.Min(24, step * .45), h), 3, 3);
            var text = Label(Points[i].Label);
            dc.DrawText(text, new Point(x - text.Width / 2, Top + height + 9));
        }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Points is not { Count: > 0 } || ActualWidth <= Left + 8) return;
        double x = e.GetPosition(this).X;
        int index = (int)((x - Left) / (ActualWidth - Left - 8) * Points.Count);
        ToolTip = x < Left || index < 0 || index >= Points.Count ? null : $"{Points[index].Start:yyyy-MM-dd} - {Points[index].End:yyyy-MM-dd}\n{PlayTimeFormatting.Duration(Points[index].Duration)}";
    }
}
