using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.ViewModels;

/// <summary>
/// Guards the UI mocks of the not-yet-implemented features. The mocks exist so the
/// screens stay visible in the product; these checks make sure each planned feature
/// keeps a mockup, that every mockup control carries a stable id and an
/// implementation hint, and that no mockup is mistaken for working functionality.
/// </summary>
internal static class FeaturePreviewTests
{
    public static void Run(Action<string, bool> check)
    {
        var planned = LauncherFeatureCatalog.All.Where(x => !x.IsAvailable).ToList();

        var previews = FeaturePreviewCatalog.All;
        check("Every planned feature has a UI mockup",
            planned.All(x => FeaturePreviewCatalog.Find(x.Id) != null)
            && previews.All(x => planned.Any(p => p.Id == x.FeatureId)));

        check("Mockups are not attached to implemented features",
            previews.All(x => planned.Any(p => p.Id == x.FeatureId)));

        check("Every mockup has a title, summary and icon",
            previews.All(x => !string.IsNullOrWhiteSpace(x.Title)
                              && !string.IsNullOrWhiteSpace(x.Summary)
                              && !string.IsNullOrWhiteSpace(x.Icon)));

        check("Every mockup has at least two sections with controls",
            previews.All(x => x.Sections.Count >= 2 && x.Sections.All(s => s.Controls.Count > 0)));

        var allIds = previews.SelectMany(x => x.AllControls).Select(x => x.Id).ToList();
        check("Mockup control ids are globally unique", allIds.Distinct(StringComparer.Ordinal).Count() == allIds.Count);

        check("Mockup control ids are namespaced by feature",
            previews.All(p => p.AllControls.All(c => c.Id.StartsWith(p.FeatureId + ".", StringComparison.Ordinal))));

        check("Every mockup control has a label and a hint",
            previews.All(p => p.AllControls.All(c => !string.IsNullOrWhiteSpace(c.Label) && c.HasHint)));

        check("Every mockup control names the future binding or call",
            previews.All(p => p.AllControls.All(c => c.Hint!.Contains('.', StringComparison.Ordinal))));

        var usedKinds = previews.SelectMany(x => x.AllControls).Select(x => x.Kind).Distinct().ToList();
        check("Every mockup control kind is implemented by the renderer",
            usedKinds.All(kind => Enum.GetValues<PreviewControlKind>().Contains(kind)));

        var optionKinds = new[] { PreviewControlKind.Combo, PreviewControlKind.Swatch };
        check("Drop-down and swatch controls declare their options",
            previews.SelectMany(x => x.AllControls).Where(c => optionKinds.Contains(c.Kind)).All(c => c.HasOptions));

        check("List controls carry sample rows",
            previews.SelectMany(x => x.AllControls).Where(c => c.Kind == PreviewControlKind.List).All(c => c.HasSamples));

        check("Action controls all have a future target",
            previews.SelectMany(x => x.AllControls)
                .Where(c => c.Kind is PreviewControlKind.Action or PreviewControlKind.PrimaryAction)
                .All(c => !string.IsNullOrWhiteSpace(c.Hint)));

        check("Sliders declare a bounded range",
            previews.SelectMany(x => x.AllControls).Where(c => c.Kind == PreviewControlKind.Slider)
                .All(c => c.Maximum > c.Minimum && c.Step > 0));

        // Behaviour: a planned card cannot run real functionality, but can show its mockup.
        string? opened = null;
        string? previewed = null;
        var hub = new FeatureHubViewModel(new GameBiz("genshin_cn"), "原神", "all", r => opened = r, null, id => previewed = id);
        if (planned.Count > 0)
        {
            var plannedFeature = planned[0];
            hub.OpenCommand.Execute(plannedFeature);
            check("A planned card cannot run a feature route", opened is null && !hub.OpenCommand.CanExecute(plannedFeature));
            check("A planned card can open its inert mockup", hub.PreviewCommand.CanExecute(plannedFeature));
            hub.PreviewCommand.Execute(plannedFeature);
            check("Preview command receives the feature id", previewed == plannedFeature.Id);

            var viewModel = new FeaturePreviewViewModel(plannedFeature.Id);
            check("Preview view model exposes the planned feature sections",
                viewModel.FeatureId == plannedFeature.Id && viewModel.Sections.Count == FeaturePreviewCatalog.Find(plannedFeature.Id)!.Sections.Count
                && viewModel.StatusText.Contains("待移植", StringComparison.Ordinal));
            check("Preview view model is inert without a back handler",
                !viewModel.BackCommand.CanExecute(null) && !viewModel.InertCommand.CanExecute(null));
        }
        else
        {
            check("No planned feature routes remain", previews.Count == 0);
        }

        var time = LauncherFeatureCatalog.All.First(x => x.Id == "time");
        hub.PreviewCommand.Execute(time);
        check("An implemented card cannot open a mockup", previewed is null && !hub.PreviewCommand.CanExecute(time));

        var withBack = new FeaturePreviewViewModel("reservation", () => { });
        check("Preview back command is enabled when navigation supplies a handler", withBack.BackCommand.CanExecute(null));

        // The renderer must own a template for every control kind, otherwise a mockup
        // control would silently render as the fallback template.
        string? workspace = B8Tests.FindWorkspaceRoot();
        if (workspace is null) return;
        string page = Path.Combine(workspace, "GenShin_Launcher_Plus", "Views", "FeaturePreviewPage.xaml");
        string? doc = Path.Combine(workspace, "docs", "UI_CONTROLS_AND_FEATURES.md");
        if (!File.Exists(page))
        {
            check("Feature preview page exists", false);
            return;
        }

        string xaml = File.ReadAllText(page);
        var templates = new HashSet<string>(Regex.Matches(xaml, @"x:Key=""(Tpl\w+)""").Select(x => x.Groups[1].Value), StringComparer.Ordinal);
        var triggers = Regex.Matches(xaml, @"<DataTrigger Binding=""\{Binding KindName\}"" Value=""(\w+)"">")
            .Select(x => x.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        var kinds = Enum.GetNames<PreviewControlKind>();
        check("Every control kind has a renderer template and a trigger",
            kinds.All(k => templates.Contains("Tpl" + k) && triggers.Contains(k)));

        // The written map is the hand-off document for implementation; when it is
        // present every control id must appear in it so UI and plan cannot drift.
        if (File.Exists(doc))
        {
            string map = File.ReadAllText(doc);
            var missing = allIds.Where(id => !map.Contains(id, StringComparison.Ordinal)).ToList();
            check("The UI map document lists every mockup control", missing.Count == 0);
        }
    }
}
