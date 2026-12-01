using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GenShin_Launcher_Plus.Controls;

/// <summary>Clips artwork to a rounded border as its size changes.</summary>
public sealed class RoundedClipBorder : Border
{
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateClip();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == CornerRadiusProperty) UpdateClip();
    }

    private void UpdateClip()
    {
        if (RenderSize.Width > 0 && RenderSize.Height > 0)
            Clip = new RectangleGeometry(new Rect(RenderSize), CornerRadius.TopLeft, CornerRadius.TopLeft);
    }
}
