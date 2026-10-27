using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record FeatureGroup(string Title, IReadOnlyList<LauncherFeature> Items);

/// <summary>One status filter chip and whether it is the active one.</summary>
public sealed record FeatureFilterOption(string Name, bool IsSelected);

public sealed class FeatureHubViewModel : ObservableObject
{
    private readonly IReadOnlyList<LauncherFeature> _features;
    private readonly Func<string, bool>? _isToolVisible;
    private string _search = "";
    private string _statusFilter = "全部";

    public string Area { get; }
    public string Title => Area == "records" ? "战绩与便笺" : "功能与工具";
    public string Description => Area == "records" ? "为当前游戏预留社区账号、每日状态和挑战记录的位置。" : "现有工具与后续功能集中在这里，按用途查找。";
    public string CatalogEyebrow => Area == "records" ? "战绩与便笺 / RECORDS" : "功能目录 / CATALOG";
    public string SearchAutomationName => Area == "records" ? "查找战绩与便笺" : "查找功能";
    public bool HasPlannedItems => _features.Any(x => !x.IsAvailable);
    public string PlannedNoticeText => Area == "records"
        ? "标有“待移植”的记录项目已设计好界面：点“查看界面”可查看控件布局，但不会执行任何操作，也不会读写数据。"
        : "标有“待移植”的项目已设计好界面：点“查看界面”可查看控件布局，但不会执行任何功能，也不会读写数据。";
    public string EmptyResultText => Area == "records"
        ? "没有匹配的战绩或便笺项目，请尝试其他关键词或切换筛选。"
        : "没有匹配的功能，请尝试其他关键词或切换筛选。";
    public string OpenItemText => Area == "records" ? "打开记录 →" : "打开功能 →";
    public string PreviewToolTipText => Area == "records"
        ? "查看该记录项目的界面预览（尚未接入）"
        : "查看该功能的界面预览（尚未接入功能）";
    public string ContextLabel { get; }

    public IReadOnlyList<FeatureFilterOption> StatusFilters { get; private set; } =
        new[] { "全部", "可使用", "待移植" }.Select(x => new FeatureFilterOption(x, x == "全部")).ToList();

    public string StatusFilter
    {
        get => _statusFilter;
        set
        {
            if (!SetProperty(ref _statusFilter, value)) return;
            StatusFilters = new[] { "全部", "可使用", "待移植" }.Select(x => new FeatureFilterOption(x, x == value)).ToList();
            OnPropertyChanged(nameof(StatusFilters));
            OnPropertyChanged(nameof(Groups));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public ICommand SetStatusFilterCommand { get; }

    public string Summary => $"{_features.Count(x => x.IsAvailable)} 项可使用 · {_features.Count(x => !x.IsAvailable)} 项待移植";

    public string Search
    {
        get => _search;
        set
        {
            if (!SetProperty(ref _search, value)) return;
            OnPropertyChanged(nameof(Groups));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public IEnumerable<FeatureGroup> Groups => _features
        .Where(x => StatusFilter switch
        {
            "可使用" => x.IsAvailable,
            "待移植" => !x.IsAvailable,
            _ => true,
        })
        .Where(x => string.IsNullOrWhiteSpace(Search) || (x.Title + x.Description + x.Category + x.Status).Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase))
        .GroupBy(x => x.Category)
        .Select(x => new FeatureGroup(x.Key, x.ToList()));

    public bool IsEmpty => !Groups.Any();

    /// <summary>Executes an implemented feature's existing route.</summary>
    public ICommand OpenCommand { get; }

    /// <summary>
    /// Opens the inert UI mock of a planned feature. Gated on a preview handler only,
    /// never on <see cref="LauncherFeature.Destination"/>, so a planned card can be
    /// reviewed without being mistaken for working functionality.
    /// </summary>
    public ICommand PreviewCommand { get; }

    public bool HasPreviewHandler { get; }

    /// <summary>
    /// Hidden tools are removed here rather than only being disabled in the view, so
    /// the toolbox setting is consumed by search, grouping and the summary at once.
    /// </summary>
    public FeatureHubViewModel(
        GameBiz biz,
        string label,
        string area,
        Action<string> open,
        Func<string, bool>? isToolVisible = null,
        Action<string>? openPreview = null)
    {
        Area = area;
        ContextLabel = label + " · " + biz.Value;
        _isToolVisible = isToolVisible;
        _features = LauncherFeatureCatalog.For(biz, area)
            .Where(x => isToolVisible is null || isToolVisible(x.Id))
            .ToList();
        HasPreviewHandler = openPreview != null;
        SetStatusFilterCommand = new RelayCommand<string>(x => { if (!string.IsNullOrWhiteSpace(x)) StatusFilter = x; });
        OpenCommand = new RelayCommand<LauncherFeature>(x => { if (x?.Destination != null) open(x.Destination); }, x => x?.IsAvailable == true);
        PreviewCommand = new RelayCommand<LauncherFeature>(
            x => { if (x != null && !x.IsAvailable) openPreview?.Invoke(x.Id); },
            x => x?.IsAvailable == false && openPreview != null);
    }

    /// <summary>True when the card's only action is the design preview.</summary>
    public static bool IsPreviewOnly(LauncherFeature feature) => !feature.IsAvailable;
}
