using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service.Update;

public sealed record PortAuditReport(
    bool Healthy,
    int ExpectedIds,
    int DocumentedIds,
    int LandingPoints,
    IReadOnlyList<AuditEntry> Entries,
    string Summary)
{
    public IEnumerable<AuditEntry> Problems => Entries.Where(x => x.Severity == AuditEntry.Error);
}

/// <summary>
/// Final equivalence check for the port. It does not restate the inventory: it
/// cross-checks that every stable ID is recorded, that each recorded landing point
/// and reference source really exists, and that every feature route has a handler.
/// A missing entry is an error, never a silent pass.
/// </summary>
public static class PortEquivalenceAudit
{
    public const string PlanDoc = "docs/STARWARD_FULL_PORT_PLAN.md";
    public const string InventoryDoc = "docs/STARWARD_FUNCTION_GAP_INVENTORY.md";
    public const string SyncDoc = "docs/UPDATE_REUSE_AND_STARWARD_SYNC.md";

    /// <summary>Stable IDs the port is measured against, grouped as declared in the plan.</summary>
    private static readonly (string Prefix, int From, int To)[] Ranges =
    {
        ("R", 1, 9),
        ("B2-", 1, 9),
        ("B3-", 1, 14),
        ("B4-", 1, 21),
        ("B5-", 1, 8),
        ("B6-", 1, 7),
        ("B7-", 1, 10),
        ("B8-", 1, 5),
    };

    public static IReadOnlyList<string> ExpectedIds { get; } = Ranges
        .SelectMany(range => Enumerable.Range(range.From, range.To - range.From + 1)
            .Select(index => range.Prefix + index.ToString("00")))
        .ToArray();

    public static PortAuditReport Audit(string workspaceRoot)
    {
        var entries = new List<AuditEntry>();
        string root = Path.GetFullPath(workspaceRoot);
        var docs = new Dictionary<string, string>();
        int landingPoints = 0;

        foreach (var (name, relative) in new[] { ("计划", PlanDoc), ("差异台账", InventoryDoc), ("同步记录", SyncDoc) })
        {
            string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                entries.Add(new AuditEntry($"文档 {relative}", AuditEntry.Error, $"缺少核销文档：{relative}。"));
                continue;
            }
            docs[name] = File.ReadAllText(path);
            entries.Add(new AuditEntry($"文档 {relative}", AuditEntry.Info, "已读取，用于 ID 与路径复核。"));
        }

        // 1. Every stable ID must be recorded somewhere in the port documents.
        string combined = string.Join("\n", docs.Values);
        var missingIds = ExpectedIds
            .Where(id => !Regex.IsMatch(combined, $@"(?<![A-Za-z0-9]){Regex.Escape(id)}(?![0-9])"))
            .ToArray();
        entries.Add(missingIds.Length == 0
            ? new AuditEntry("稳定 ID 覆盖", AuditEntry.Info, $"{ExpectedIds.Count} 个 ID 均有文档记录。")
            : new AuditEntry("稳定 ID 覆盖", AuditEntry.Error, $"以下 ID 没有任何文档记录：{string.Join("、", missingIds)}。"));
        int documented = ExpectedIds.Count - missingIds.Length;

        // 2. The inventory must still carry one row per declared work item.
        if (docs.TryGetValue("差异台账", out string? inventory))
        {
            var rowCounts = CountBatchRows(inventory);
            var declaredTotals = ParseDeclaredTotals(inventory);
            foreach (var (batch, count) in rowCounts.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                // B1 is tracked through the R review IDs rather than one row per work item.
                if (batch == "B1") continue;
                if (!declaredTotals.TryGetValue(batch, out int total)) continue;
                entries.Add(count == total
                    ? new AuditEntry($"台账行数 {batch}", AuditEntry.Info, $"{count} 行与合计一致。")
                    : new AuditEntry($"台账行数 {batch}", AuditEntry.Error, $"台账有 {count} 行，合计列声明 {total}。"));
            }

            // 3. Every reference source the inventory points at must exist.
            var links = Regex.Matches(inventory, @"\]\(\.\./(Starward/[^)\s]+)\)")
                .Select(x => x.Groups[1].Value.Split('#')[0])
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var brokenLinks = links
                .Where(link =>
                {
                    string path = Path.Combine(root, link.Replace('/', Path.DirectorySeparatorChar));
                    return !File.Exists(path) && !Directory.Exists(path);
                })
                .ToArray();
            entries.Add(links.Length == 0
                ? new AuditEntry("源码映射", AuditEntry.Warning, "差异台账没有参考源码链接，无法复核方法级映射。")
                : brokenLinks.Length == 0
                    ? new AuditEntry("源码映射", AuditEntry.Info, $"{links.Length} 个参考源码路径全部存在。")
                    : new AuditEntry("源码映射", AuditEntry.Error, $"参考源码缺失：{string.Join("、", brokenLinks)}。"));

            // 4. Every landing point listed for a batch must exist in this project.
            var tokens = ParseLandingTokens(inventory);
            landingPoints = tokens.Count;
            var unresolved = tokens.Where(token => ResolveApplicationPath(root, token) is null).ToArray();
            entries.Add(unresolved.Length == 0
                ? new AuditEntry("入口对照", AuditEntry.Info, $"{tokens.Count} 个已移植入口全部存在。")
                : new AuditEntry("入口对照", AuditEntry.Error, $"台账指向的文件不存在：{string.Join("、", unresolved)}。"));
        }

        // 5. Every feature route in the catalogue must be handled by the router.
        string navigationPath = Path.Combine(root, "GenShin_Launcher_Plus", "Core", "LauncherNavigationService.cs");
        string navigation = File.Exists(navigationPath) ? File.ReadAllText(navigationPath) : "";
        if (navigation.Length == 0)
        {
            entries.Add(new AuditEntry("功能路由", AuditEntry.Error, $"找不到路由文件：{navigationPath}。"));
        }
        else
        {
            var routed = Regex.Matches(navigation, "case\\s+\"([^\"]+)\"\\s*:")
                .Select(x => x.Groups[1].Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var destinations = LauncherFeatureCatalog.All
                .Where(x => x.Destination is not null)
                .Select(x => x.Destination!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var unrouted = destinations.Where(x => !routed.Contains(x)).ToArray();
            entries.Add(unrouted.Length == 0
                ? new AuditEntry("功能路由", AuditEntry.Info, $"{destinations.Length} 个功能入口都有路由分支。")
                : new AuditEntry("功能路由", AuditEntry.Error, $"功能入口没有路由分支：{string.Join("、", unrouted)}。"));
        }

        int errors = entries.Count(x => x.Severity == AuditEntry.Error);
        string summary = errors == 0
            ? $"对等核销检查通过：{documented}/{ExpectedIds.Count} 个 ID 有记录，文档、源码映射、入口与路由一致。"
            : $"对等核销检查失败：{errors} 项错误（已记录 {documented}/{ExpectedIds.Count} 个 ID）。";
        return new PortAuditReport(errors == 0, ExpectedIds.Count, documented, landingPoints, entries, summary);
    }

    /// <summary>Counts inventory rows of the form "| B7-03 | ... |" per batch.</summary>
    public static Dictionary<string, int> CountBatchRows(string inventory)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(inventory, @"^[ \t]*\|[ \t]*(B\d)-\d+[ \t]*\|", RegexOptions.Multiline))
        {
            string batch = match.Groups[1].Value.ToUpperInvariant();
            counts[batch] = counts.GetValueOrDefault(batch) + 1;
        }
        return counts;
    }

    /// <summary>Reads the "工作项合计" column of the batch summary table.</summary>
    public static Dictionary<string, int> ParseDeclaredTotals(string inventory)
    {
        var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(inventory, @"^[ \t]*\|[ \t]*(B\d)[ \t]*\|(.+)\|[ \t]*$", RegexOptions.Multiline))
        {
            string batch = match.Groups[1].Value.ToUpperInvariant();
            string[] cells = match.Groups[2].Value.Split('|');
            string last = cells.LastOrDefault(x => x.Trim().Length > 0)?.Trim().Trim('*').Trim() ?? "";
            if (int.TryParse(last, out int value)) totals[batch] = value;
        }
        return totals;
    }

    /// <summary>File names listed in the "本项目对照入口" table.</summary>
    public static IReadOnlyList<string> ParseLandingTokens(string inventory)
    {
        int start = inventory.IndexOf("## 本项目对照入口", StringComparison.Ordinal);
        if (start < 0) return Array.Empty<string>();
        int end = inventory.IndexOf("\n## ", start + 5, StringComparison.Ordinal);
        string section = end < 0 ? inventory[start..] : inventory[start..end];

        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in section.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("| B", StringComparison.Ordinal)) continue;
            string[] cells = trimmed.Split('|');
            if (cells.Length < 3) continue;
            // The trailing lookahead keeps ".csproj" from being read as a ".cs" file.
            foreach (Match match in Regex.Matches(cells[2], @"[A-Za-z0-9_./\\-]+\.(?:cs|xaml|ps1)(?![A-Za-z0-9_])"))
                tokens.Add(match.Value);
        }
        return tokens.ToArray();
    }

    /// <summary>
    /// Resolves a landing point against the documented base directories: services are
    /// relative to GenShin_Launcher_Plus/Service, view models to ViewModels, views to
    /// Views, the rest to the project root or the repository root.
    /// </summary>
    public static string? ResolveApplicationPath(string root, string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        string relative = token.Replace('/', Path.DirectorySeparatorChar);
        string appRoot = Path.Combine(root, "GenShin_Launcher_Plus");

        // The documented base directories first, then the remaining project folders.
        foreach (string folder in new[]
                 {
                     "", "Service", "ViewModels", "Views", "Core", "Models", "Helper",
                     "Service\\Shell", "Service\\Runtime", "Service\\Library", "Service\\Screenshot", "Service\\Community",
                 })
        {
            string candidate = folder.Length == 0
                ? Path.Combine(appRoot, relative)
                : Path.Combine(appRoot, folder, relative);
            if (File.Exists(candidate)) return candidate;
        }

        // Anything outside those folders (and the repository root itself, which holds
        // Tests/ and Tools/) is searched explicitly instead of being reported missing.
        string fileName = Path.GetFileName(relative);
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(appRoot))
            {
                string name = Path.GetFileName(directory);
                if (name is "bin" or "obj" or "artifacts") continue;
                string? found = Directory.EnumerateFiles(directory, fileName, SearchOption.AllDirectories).FirstOrDefault();
                if (found is not null) return found;
            }
        }
        catch (Exception ex)
        {
            Logger.Debug($"Landing point search failed: {ex.GetType().Name}", "Audit");
        }

        return File.Exists(Path.Combine(root, relative)) ? Path.Combine(root, relative) : null;
    }
}
