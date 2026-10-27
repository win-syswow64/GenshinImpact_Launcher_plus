using System;
using System.Collections.Generic;
using System.Linq;

namespace GenShin_Launcher_Plus.Models;

/// <summary>
/// Which control the preview renderer must draw for a planned feature.
/// Adding a kind requires a matching template in <c>Views/FeaturePreviewPage.xaml</c>.
/// </summary>
public enum PreviewControlKind
{
    /// <summary>Read-only sentence or status line.</summary>
    Note,
    /// <summary>Editable single-line text (disabled in the preview).</summary>
    Input,
    /// <summary>Numeric input (disabled in the preview).</summary>
    Number,
    /// <summary>Read-only path with a future browse action.</summary>
    Path,
    /// <summary>Drop-down with a fixed option list.</summary>
    Combo,
    /// <summary>On/off setting.</summary>
    Toggle,
    /// <summary>Bounded value with unit.</summary>
    Slider,
    /// <summary>Colour swatch row.</summary>
    Swatch,
    /// <summary>Executable action that will call a service once implemented.</summary>
    Action,
    /// <summary>Emphasised action (the feature's main verb).</summary>
    PrimaryAction,
    /// <summary>Sample rows of a future list or table.</summary>
    List,
}

/// <summary>
/// One control drawn on a planned feature's preview. <see cref="Id"/> is the stable
/// key that the implementation plan and the UI-map document both refer to, and
/// <see cref="BindingHint"/> names the future view-model member or service call, so
/// wiring a feature later is a lookup rather than a redesign.
/// </summary>
public sealed record PreviewControl(
    string Id,
    PreviewControlKind Kind,
    string Label,
    string? Value = null,
    string? Unit = null,
    string? Hint = null,
    IReadOnlyList<string>? Options = null,
    IReadOnlyList<string>? Samples = null,
    double Minimum = 0,
    double Maximum = 100,
    double Step = 1,
    bool Emphasised = false)
{
    /// <summary>Template switch key; XAML data triggers cannot compare enum values directly.</summary>
    public string KindName => Kind.ToString();

    /// <summary>Human-readable line that ties the control to its future implementation.</summary>
    public string HintLine => string.IsNullOrWhiteSpace(Hint) ? Id : Id + "  →  " + Hint;

    public bool HasOptions => Options is { Count: > 0 };
    public bool HasSamples => Samples is { Count: > 0 };
    public bool HasHint => !string.IsNullOrWhiteSpace(Hint);
}

/// <summary>A titled block of controls on a preview page.</summary>
public sealed record PreviewSection(string Title, string? Caption, IReadOnlyList<PreviewControl> Controls);

/// <summary>
/// Full UI mock for one planned (not yet implemented) feature. It is intentionally
/// inert: nothing here is bound to a service, and the renderer disables every
/// interactive control.
/// </summary>
public sealed record FeaturePreview(
    string FeatureId,
    string Title,
    string Summary,
    string Icon,
    IReadOnlyList<PreviewSection> Sections)
{
    public IEnumerable<PreviewControl> AllControls => Sections.SelectMany(x => x.Controls);
}

/// <summary>
/// UI mocks for the catalog entries that have no implementation yet.
/// These previews keep the intended screens present in the product while making it
/// explicit that no behaviour is attached; see docs/UI_CONTROLS_AND_FEATURES.md.
/// </summary>
public static class FeaturePreviewCatalog
{
    public static IReadOnlyList<FeaturePreview> All { get; } = Array.Empty<FeaturePreview>();

    public static FeaturePreview? Find(string featureId) => All.FirstOrDefault(x => x.FeatureId == featureId);

    /// <summary>Planned catalog entries paired with their preview definition.</summary>
    public static IEnumerable<(LauncherFeature Feature, FeaturePreview Preview)> Planned() =>
        LauncherFeatureCatalog.All
            .Where(x => !x.IsAvailable)
            .Select(x => (x, Find(x.Id)))
            .Where(x => x.Item2 != null)
            .Select(x => (x.Item1, x.Item2!));
}
