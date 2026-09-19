using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Models.Sophon;

namespace GenShin_Launcher_Plus.Service;

internal static class GameResourceCleanup
{
    public static async Task<int> ApplyAsync(ChunkDownloadPlan plan, IEnumerable<DeprecatedFile> deprecated,
        IEnumerable<PatchTarget>? patchDeletes, CancellationToken ct)
    {
        var current = plan.Files.Select(f => Path.GetFullPath(f.FullPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        foreach (var item in deprecated.Select(f => (f.Name, Size: (long?)null, MD5: (string?)null))
            .Concat((patchDeletes ?? Enumerable.Empty<PatchTarget>()).Select(f => (f.Name, Size: (long?)f.Size, MD5: (string?)f.MD5))))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var path = HoYoPlayApiService.ResolveSafeChildPath(plan.InstallPath, item.Name);
                if (path == null || current.Contains(path) || !CrossServerReuseService.IsResource(item.Name) ||
                    !CrossServerReuseService.IsSafePath(plan.InstallPath, path) || !File.Exists(path)) continue;
                if (item.Size.HasValue && !await SophonPatchService.MatchesAsync(path, item.Size.Value, item.MD5!, ct)) continue;
                File.Delete(path); // Unlink this installation's entry only.
                count++;
            }
            catch (IOException ex) { Logger.Warn($"Cannot remove obsolete resource: {ex.Message}", "Install"); }
            catch (UnauthorizedAccessException ex) { Logger.Warn($"Cannot remove obsolete resource: {ex.Message}", "Install"); }
        }
        return count;
    }
}
