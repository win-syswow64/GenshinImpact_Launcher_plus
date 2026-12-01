using System.Windows.Controls;
using GenShin_Launcher_Plus.Service.Community;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Views;

public partial class CommunityRecordsPage : UserControl
{
    private int _selectionRevision;
    public string Route { get; }

    public CommunityRecordsPage(string route, CommunityPageKind? previousPage = null, CommunityAccount? previousAccount = null)
    {
        InitializeComponent();
        Route = route;
        var data = App.Current.DataModel;
        var auth = App.Current.Services.GetRequiredService<CommunityAuthService>();
        var records = App.Current.Services.GetRequiredService<CommunityRecordService>();
        var selfQuery = App.Current.Services.GetRequiredService<CommunitySelfQueryService>();
        var biz = data.ActiveBiz;
        var region = biz.IsGlobalServer() ? CommunityRegion.Global : CommunityRegion.China;
        DataContext = new CommunityRecordsViewModel(route, biz.Game, auth, records, selfQuery, previousPage,
            region, previousAccount?.Region == region ? previousAccount.Id : null);
        Loaded += async (_, _) =>
        {
            if (DataContext is CommunityRecordsViewModel vm && vm.HasAccounts)
                await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)vm.RefreshCommand).ExecuteAsync(null);
        };
        Unloaded += (_, _) => (DataContext as CommunityRecordsViewModel)?.Cancel();
    }

    private async void Navigation_SelectionChanged(object sender, SelectionChangedEventArgs e) => await RefreshSelectionAsync();
    private async void Account_DropDownClosed(object sender, System.EventArgs e) => await RefreshSelectionAsync();
    private async System.Threading.Tasks.Task RefreshSelectionAsync()
    {
        if (!IsLoaded || DataContext is not CommunityRecordsViewModel vm || !vm.HasAccounts) return;
        int revision = ++_selectionRevision;
        // Let an in-flight refresh observe cancellation before loading the selected category.
        while (vm.IsBusy && IsLoaded) await System.Threading.Tasks.Task.Delay(20);
        if (IsLoaded && revision == _selectionRevision) await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)vm.RefreshCommand).ExecuteAsync(null);
    }
}
