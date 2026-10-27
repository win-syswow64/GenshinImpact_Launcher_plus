using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.ViewModels;

/// <summary>
/// Read-only view-model for a planned feature's UI mock. It exposes the controls
/// exactly as the finished screen should look but binds nothing to a service:
/// every interactive control is rendered disabled until the feature is implemented.
/// </summary>
public sealed class FeaturePreviewViewModel : ObservableObject
{
    private readonly System.Action? _back;

    public FeaturePreview? Preview { get; }
    public string Title => Preview?.Title ?? "功能界面预览";
    public string Summary => Preview?.Summary ?? "该功能的界面尚未设计。";
    public string Icon => Preview?.Icon ?? "\uE9CE";
    public string FeatureId { get; }
    public IReadOnlyList<PreviewSection> Sections => Preview?.Sections ?? (IReadOnlyList<PreviewSection>)System.Array.Empty<PreviewSection>();
    public string StatusText => "待移植 · 界面已预留";
    public string NoticeText => "以下控件为界面预留，尚未接入功能代码；点击不会执行任何操作。";

    public ICommand BackCommand { get; }
    public ICommand InertCommand { get; }

    public FeaturePreviewViewModel(string featureId, System.Action? back = null)
    {
        FeatureId = featureId;
        _back = back;
        Preview = FeaturePreviewCatalog.Find(featureId);
        BackCommand = new RelayCommand(() => _back?.Invoke(), () => _back != null);
        // The single command every mock control binds to: it deliberately does nothing,
        // so the UI stays clickable for review without touching real state.
        InertCommand = new RelayCommand(() => { }, () => false);
    }
}
