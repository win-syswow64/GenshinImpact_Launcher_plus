using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

/// <summary>Offline-first item metadata cache with language-level replacement.</summary>
public sealed class GachaMetadataService
{
    private readonly string _path;
    private readonly object _gate = new();
    private (DateTime Modified, long Size)? _stamp;
    private IReadOnlyList<GachaItemMetadata> _cached = Array.Empty<GachaItemMetadata>();
    private bool _portraitMetadata;
    public bool HasPortraitMetadata { get { lock (_gate) { Read(); return _portraitMetadata; } } }

    public GachaMetadataService(string? path = null)
        => _path = Path.GetFullPath(path ?? Path.Combine(AtomicJsonFile.Root, "gacha-metadata.json"));

    public IReadOnlyList<GachaItemMetadata> Read()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) { _portraitMetadata = false; return Array.Empty<GachaItemMetadata>(); }
            var file = new FileInfo(_path);
            var stamp = (file.LastWriteTimeUtc, file.Length);
            if (_stamp == stamp) return _cached;
            try
            {
                var root = JObject.Parse(AtomicJsonFile.Read(_path));
                _portraitMetadata = (int?)root["portrait_version"] == 1;
                _cached = root["schema_version"]?.Value<int>() is 1 && root["items"] is JArray items
                    ? items.ToObject<List<GachaItemMetadata>>() ?? new List<GachaItemMetadata>()
                    : Array.Empty<GachaItemMetadata>();
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidCastException)
            {
                // Public metadata is recoverable; do not repeatedly parse a corrupt cache for every record.
                _cached = Array.Empty<GachaItemMetadata>();
                _portraitMetadata = false;
            }
            _stamp = stamp;
            return _cached;
        }
    }

    public string? ResolveName(GachaRow row, string? preferredLanguage = null)
    {
        string itemId = (string?)row.Data["item_id"] ?? "";
        var items = Read().Where(x => x.Game == row.Game && x.ItemId == itemId).ToList();
        GachaItemMetadata? selected = Select(items, preferredLanguage ?? row.Language);
        return selected?.Name ?? row.Name;
    }

    public string? SelectLanguage(string game, string? requestedLanguage)
    {
        var languages = Read().Where(x => x.Game == game).Select(x => x.Language)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return SelectLanguage(languages, requestedLanguage);
    }

    public int Replace(string game, string language, IEnumerable<GachaItemMetadata> source)
    {
        var items = Validate(game, language, source).ToList();
        lock (_gate)
        {
            var all = Read().Where(x => !(x.Game == game && string.Equals(x.Language, language, StringComparison.OrdinalIgnoreCase))).ToList();
            all.AddRange(items);
            Write(all);
            return items.Count;
        }
    }

    public async Task<GachaMetadataUpdateResult> UpdateAsync(
        string game,
        string language,
        Func<CancellationToken, Task<IEnumerable<GachaItemMetadata>>> fetch,
        CancellationToken ct = default)
    {
        if (fetch is null) throw new ArgumentNullException(nameof(fetch));
        try
        {
            var received = (await fetch(ct).ConfigureAwait(false)).ToList();
            int count = Replace(game, language, received);
            return new GachaMetadataUpdateResult(game, language, count, false, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) { throw; }
        catch when (Read().Any(x => x.Game == game && string.Equals(x.Language, language, StringComparison.OrdinalIgnoreCase)))
        {
            int count = Read().Count(x => x.Game == game && string.Equals(x.Language, language, StringComparison.OrdinalIgnoreCase));
            return new GachaMetadataUpdateResult(game, language, count, true, DateTimeOffset.UtcNow);
        }
    }

    public static string? SelectLanguage(IEnumerable<string> available, string? requested)
    {
        var list = available.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            string exact = list.FirstOrDefault(x => string.Equals(x, requested, StringComparison.OrdinalIgnoreCase)) ?? "";
            if (exact.Length > 0) return exact;
            string neutral = requested!.Split('-', '_')[0];
            string baseMatch = list.FirstOrDefault(x => x.StartsWith(neutral + "-", StringComparison.OrdinalIgnoreCase) ||
                x.Equals(neutral, StringComparison.OrdinalIgnoreCase)) ?? "";
            if (baseMatch.Length > 0) return baseMatch;
        }
        return list.FirstOrDefault(x => x.Equals("en-US", StringComparison.OrdinalIgnoreCase) ||
            x.Equals("en", StringComparison.OrdinalIgnoreCase)) ?? list[0];
    }

    private static GachaItemMetadata? Select(IEnumerable<GachaItemMetadata> items, string? requested)
    {
        var list = items.ToList();
        string? language = SelectLanguage(list.Select(x => x.Language), requested);
        return language is null ? null : list.FirstOrDefault(x => string.Equals(x.Language, language, StringComparison.OrdinalIgnoreCase));
    }

    private IEnumerable<GachaItemMetadata> Validate(string game, string language, IEnumerable<GachaItemMetadata> source)
    {
        if (!GachaGameIds.IsSupported(game)) throw new ArgumentException("Unsupported gacha game.", nameof(game));
        if (string.IsNullOrWhiteSpace(language)) throw new ArgumentException("Metadata language is required.", nameof(language));
        var list = source.ToList();
        if (list.Any(x => x.Game != game || !string.Equals(x.Language, language, StringComparison.OrdinalIgnoreCase) ||
                          string.IsNullOrWhiteSpace(x.ItemId) || string.IsNullOrWhiteSpace(x.Name)))
            throw new InvalidDataException("Gacha metadata contains an invalid item.");
        if (list.GroupBy(x => x.ItemId, StringComparer.Ordinal).Any(x => x.Count() > 1))
            throw new InvalidDataException("Gacha metadata contains duplicate item IDs.");
        return list;
    }

    private void Write(IEnumerable<GachaItemMetadata> items)
    {
        var root = new JObject { ["schema_version"] = 1, ["portrait_version"] = 1, ["updated_at"] = DateTimeOffset.UtcNow,
            ["items"] = JArray.FromObject(items.OrderBy(x => x.Game).ThenBy(x => x.Language).ThenBy(x => x.ItemId)) };
        AtomicJsonFile.Write(_path, root);
        _stamp = null;
    }
}
