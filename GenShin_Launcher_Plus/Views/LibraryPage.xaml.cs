using System.Windows.Controls;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class LibraryPage : UserControl
{
    public int SelectedTab => LibraryTabs.SelectedIndex;
    public LibraryPage(int initialTab = 0)
    {
        InitializeComponent();
        var app = App.Current;
        var viewModel = new LibraryPageViewModel(app.DataModel.ActiveBiz, app.DataModel.ActiveGame?.DisplayName ?? "",
            app.DataModel.GetExactGamePath(app.DataModel.ActiveBiz.Value) ?? "",
            app.Services.GetRequiredService<GachaArchiveService>(), app.Services.GetRequiredService<PlayTimeService>(),
            app.Services.GetRequiredService<GachaMetadataService>(),
            app.Services.GetRequiredService<Service.Runtime.CloudGameService>());
        DataContext = viewModel;
        LibraryTabs.SelectedIndex = initialTab == 2 && !viewModel.SupportsCloud ? 1 : initialTab;
        Loaded += async (_, _) => await viewModel.LoadAsync();
        Unloaded += (_, _) => viewModel.Cancel();
    }
}
