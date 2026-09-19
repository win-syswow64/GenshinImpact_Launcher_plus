using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record FeatureGroup(string Title, IReadOnlyList<LauncherFeature> Items);

public sealed class FeatureHubViewModel : ObservableObject
{
    private readonly IReadOnlyList<LauncherFeature> _features;
    private string _search = "";
    public string Area { get; }
    public string Title => Area == "records" ? "战绩与便笺" : "功能与工具";
    public string Description => Area == "records" ? "为当前游戏预留社区账号、每日状态和挑战记录的位置。" : "现有工具与后续功能集中在这里，按用途查找。";
    public string ContextLabel { get; }
    public string Summary => $"{_features.Count(x => x.IsAvailable)} 项可使用 · {_features.Count(x => !x.IsAvailable)} 项待移植";
    public string Search { get => _search; set { if (SetProperty(ref _search, value)) { OnPropertyChanged(nameof(Groups)); OnPropertyChanged(nameof(IsEmpty)); } } }
    public IEnumerable<FeatureGroup> Groups => _features
        .Where(x => string.IsNullOrWhiteSpace(Search) || (x.Title + x.Description + x.Category + x.Status).Contains(Search.Trim(), System.StringComparison.OrdinalIgnoreCase))
        .GroupBy(x => x.Category).Select(x => new FeatureGroup(x.Key, x.ToList()));
    public bool IsEmpty => !Groups.Any();
    public ICommand OpenCommand { get; }

    public FeatureHubViewModel(GameBiz biz, string label, string area, System.Action<string> open)
    {
        Area = area;
        ContextLabel = label + " · " + biz.Value;
        _features = LauncherFeatureCatalog.For(biz, area).ToList();
        OpenCommand = new RelayCommand<LauncherFeature>(x => { if (x?.Destination != null) open(x.Destination); }, x => x?.IsAvailable == true);
    }
}
