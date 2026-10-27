using System;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class PlayTimeStatisticsWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    public PlayTimeStatisticsWindow() : this(new PlayTimeStatisticsViewModel(App.Current.DataModel.ActiveBiz, App.Current.Services.GetRequiredService<PlayTimeService>())) { }
    public PlayTimeStatisticsWindow(PlayTimeStatisticsViewModel model)
    {
        InitializeComponent(); DataContext = model;
        Loaded += async (_, _) => await model.LoadAsync(_lifetime.Token);
        Closed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); };
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; Close(); } }
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TextBlock && e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    protected override void OnSourceInitialized(EventArgs e)
    {
        if (Owner != null) { Width = Math.Max(MinWidth, Math.Min(1008, Owner.ActualWidth - 64)); Height = Math.Max(MinHeight, Math.Min(580, Owner.ActualHeight - 72)); }
        base.OnSourceInitialized(e);
    }
}
