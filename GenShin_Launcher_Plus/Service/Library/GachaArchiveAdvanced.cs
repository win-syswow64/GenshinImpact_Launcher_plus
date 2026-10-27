using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

public sealed partial class GachaArchiveService
{
    public IReadOnlyList<GachaRow> Read(string? game, string? uid)
    {
        return Read().Where(x => (game is null || string.Equals(x.Game, game, StringComparison.OrdinalIgnoreCase)) &&
            (uid is null || string.Equals(x.Uid, uid, StringComparison.Ordinal))).ToList();
    }

    public GachaImportPreview PreviewImport(string json, string? gameHint = null, string? uidHint = null)
        => GachaImportExportService.Preview(json, gameHint, uidHint);

    public int ImportAny(string json, string? gameHint = null, string? uidHint = null)
        => Merge(GachaImportExportService.ParseAny(json, out _, out _, gameHint, uidHint));

    public void ExportExcelTo(string path, string? game = null, string? uid = null)
        => GachaExcelExporter.Write(path, Read(game, uid));

    /// <summary>
    /// Revises only the local copy of a record.  The immutable record identity
    /// (game, UID and ID) is never changed, and the complete archive is
    /// validated before it is replaced on disk.
    /// </summary>
    public GachaRow Revise(string game, string uid, string id, string? time = null, string? pool = null)
    {
        if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("修订记录需要游戏、UID 和记录 ID。 ");
        if (string.IsNullOrWhiteSpace(time) && string.IsNullOrWhiteSpace(pool))
            throw new ArgumentException("请至少修改记录时间或卡池。 ");

        lock (_gate)
        {
            var rows = Read().ToList();
            int index = rows.FindIndex(x => string.Equals(x.Game, game, StringComparison.OrdinalIgnoreCase) &&
                x.Uid == uid && x.Id == id);
            if (index < 0) throw new KeyNotFoundException("找不到要修订的抽卡记录。 ");

            var original = rows[index];
            var data = (Newtonsoft.Json.Linq.JObject)original.Data.DeepClone();
            if (!string.IsNullOrWhiteSpace(time))
            {
                string normalizedTime = time.Trim();
                if (!DateTime.TryParseExact(normalizedTime, "yyyy-MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw new InvalidDataException("记录时间必须是 yyyy-MM-dd HH:mm:ss 格式。 ");
                data["time"] = normalizedTime;
            }

            if (!string.IsNullOrWhiteSpace(pool))
            {
                string normalizedPool = pool.Trim();
                if (!int.TryParse(normalizedPool, NumberStyles.Integer, CultureInfo.InvariantCulture, out int poolId) || poolId <= 0)
                    throw new InvalidDataException("卡池编号必须是正整数。 ");
                data[original.Game == "hk4e_ugc" ? "op_gacha_type" : "gacha_type"] =
                    poolId.ToString(CultureInfo.InvariantCulture);
            }

            rows[index] = original with { Data = data };
            var validated = Parse(Export(rows));
            var revised = validated.First(x => string.Equals(x.Game, game, StringComparison.OrdinalIgnoreCase) &&
                x.Uid == uid && x.Id == id);
            AtomicJsonFile.Write(_path, Newtonsoft.Json.Linq.JObject.Parse(Export(validated)));
            return revised;
        }
    }

    public GachaDeletePreview PreviewDelete(GachaDeleteFilter filter)
    {
        filter.Validate();
        var matched = Read().Where(row => Matches(row, filter)).ToList();
        var byAccount = matched.GroupBy(x => (x.Game, x.Uid))
            .ToDictionary(x => $"{x.Key.Game}:{x.Key.Uid}", x => x.Count(), StringComparer.OrdinalIgnoreCase);
        return new GachaDeletePreview(matched.Count, byAccount,
            matched.Count == 0 ? null : matched.Min(x => x.Timestamp),
            matched.Count == 0 ? null : matched.Max(x => x.Timestamp));
    }

    public int Delete(GachaDeleteFilter filter)
    {
        filter.Validate();
        lock (_gate)
        {
            var rows = Read().ToList();
            int removed = rows.RemoveAll(x => Matches(x, filter));
            if (removed > 0) ReplaceInternal(rows);
            return removed;
        }
    }

    public int DeleteAccount(string game, string uid) => Delete(new GachaDeleteFilter(game, uid));

    private static bool Matches(GachaRow row, GachaDeleteFilter filter)
    {
        if (filter.Game is not null && !string.Equals(row.Game, filter.Game, StringComparison.OrdinalIgnoreCase)) return false;
        if (filter.Uid is not null && !string.Equals(row.Uid, filter.Uid, StringComparison.Ordinal)) return false;
        DateTimeOffset timestamp = row.Timestamp;
        if (filter.FromInclusive.HasValue && timestamp < filter.FromInclusive.Value) return false;
        if (filter.ToInclusive.HasValue && timestamp > filter.ToInclusive.Value) return false;
        return true;
    }

    private void ReplaceInternal(IEnumerable<GachaRow> rows)
    {
        var list = rows.ToList();
        var validated = Parse(Export(list));
        AtomicJsonFile.Write(_path, Newtonsoft.Json.Linq.JObject.Parse(Export(validated)));
    }
}
