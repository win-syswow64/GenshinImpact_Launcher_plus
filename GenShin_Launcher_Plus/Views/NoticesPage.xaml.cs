using System.Windows;
using System.Windows.Controls;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class NoticesPage : UserControl
{
    private NoticesPageViewModel ViewModel => (NoticesPageViewModel)DataContext;

    public NoticesPage() : this(null) { }

    public NoticesPage(string? category)
    {
        InitializeComponent();
        DataContext = new NoticesPageViewModel(
            () => App.Current.DataModel.ActiveBiz,
            readState: App.Current.Services.GetRequiredService<GameNoticeReadStateService>(),
            getShowNews: biz => App.Current.DataModel.GetShowGameAnnouncement(biz),
            setShowNews: (biz, value) =>
            {
                App.Current.DataModel.SetShowGameAnnouncement(biz, value);
                App.Current.ThisMainWindow.ViewModel.RefreshGameSelector(reloadBackground: false);
            },
            openArticle: link => GameNoticeService.ShowArticle(App.Current.ThisMainWindow, link));
        if (category != null && ViewModel.Categories.FirstOrDefault(item => item.Value == category) is { } selected)
            ViewModel.SelectedCategory = selected;
        ViewModel.BackCommand = new RelayCommand(() => App.Current.ThisMainWindow.NavigateBack());
        Loaded += async (_, _) => await ViewModel.RefreshAsync();
        Unloaded += (_, _) => ViewModel.Cancel();
    }

    private async void Game_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || e.AddedItems.Count == 0) return;
        await ViewModel.RefreshAsync();
    }

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        App.Current.ThisMainWindow.NavigateBack();
    }
}
