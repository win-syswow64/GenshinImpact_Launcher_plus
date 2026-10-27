using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GenShin_Launcher_Plus.Service.Library;

namespace GenShin_Launcher_Plus.Controls;

/// <summary>Starward-style cached image adapted for WPF; URL bindings never invoke ImageSourceConverter.</summary>
public sealed class CachedWishImage : Image
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(nameof(Url), typeof(string),
        typeof(CachedWishImage), new PropertyMetadata(null, OnUrlChanged));
    private long _request;
    public string? Url { get => (string?)GetValue(UrlProperty); set => SetValue(UrlProperty, value); }
    public Task LoadingTask { get; private set; } = Task.CompletedTask;
    public CachedWishImage()
    {
        Loaded += (_, _) => Reload();
        Unloaded += (_, _) => { _request++; Source = null; };
    }
    private static void OnUrlChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e) => ((CachedWishImage)sender).Reload();
    private void Reload()
    {
        long request = ++_request;
        Source = null;
        if (!IsLoaded || string.IsNullOrWhiteSpace(Url)) { LoadingTask = Task.CompletedTask; return; }
        LoadingTask = LoadAsync(Url, request);
    }
    private async Task LoadAsync(string url, long request)
    {
        try
        {
            var image = await WishImageCache.Shared.GetAsync(url);
            if (request == _request && IsLoaded) Source = image;
        }
        catch (Exception) { if (request == _request) Source = null; }
    }
}
