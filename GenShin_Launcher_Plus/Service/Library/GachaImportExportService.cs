using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

/// <summary>Parses the supported UIGF generations and common single-account exports.</summary>
public static class GachaImportExportService
{
    public static GachaImportPreview Preview(string json, string? gameHint = null, string? uidHint = null)
    {
        var parsed = ParseAny(json, out string format, out var warnings, gameHint, uidHint);
        var first = parsed.FirstOrDefault();
        return new GachaImportPreview(format, first?.Game ?? NormalizeGameHint(gameHint) ?? "", first?.Uid ?? uidHint ?? "",
            parsed.Count, warnings);
    }

    public static List<GachaRow> ParseAny(
        string json,
        out string format,
        out IReadOnlyList<string> warnings,
        string? gameHint = null,
        string? uidHint = null)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("The gacha export is empty.");
        JToken token;
        try { token = JToken.Parse(json); }
        catch (Exception ex) { throw new InvalidDataException("The gacha export is not valid JSON.", ex); }

        if (token is JObject v4 && v4["info"]?["version"]?.Value<string>() is { } version &&
            version is "v4.0" or "v4.1" or "v4.2")
        {
            format = "UIGF " + version;
            warnings = Array.Empty<string>();
            return GachaArchiveService.Parse(json);
        }

        JObject root = token as JObject ?? new JObject { ["list"] = token };
        JArray? list = root["list"] as JArray ?? root["records"] as JArray ?? root["items"] as JArray;
        if (list is null && root["data"] is JArray dataArray) list = dataArray;
        if (list is null && root["data"]?["list"] is JArray dataList) list = dataList;
        if (list is null) throw new InvalidDataException("The export does not contain a supported gacha record list.");

        JObject info = root["info"] as JObject ?? root["metadata"] as JObject ?? new JObject();
        string? formatVersion = info["uigf_version"]?.Value<string>() ?? info["srgf_version"]?.Value<string>();
        format = formatVersion is null
            ? (root["records"] is JArray ? "Common gacha export" : "Legacy UIGF export")
            : (info["srgf_version"] is not null ? "SRGF " + formatVersion : "UIGF " + formatVersion);

        string? game = NormalizeGameHint(
            gameHint ?? info["game_biz"]?.Value<string>() ?? info["game"]?.Value<string>() ??
            info["biz"]?.Value<string>() ?? root["game_biz"]?.Value<string>());
        string? uid = Text(info["uid"]) ?? Text(root["uid"]) ?? uidHint;
        if (string.IsNullOrWhiteSpace(uid))
            uid = list.Select(x => x["uid"]).Select(Text).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        if (!IsUid(uid)) throw new InvalidDataException("The legacy export does not contain a valid account UID.");

        if (game is null)
        {
            bool hasBeyond = list.Any(x => x["op_gacha_type"] is not null && x["gacha_type"] is null);
            bool hasZzz = list.Any(x => x["real_gacha_type"] is not null);
            if (hasBeyond) game = "hk4e_ugc";
            else if (hasZzz) game = "nap";
            else if (info["srgf_version"] is not null) game = "hkrpg";
            else throw new InvalidDataException("The export does not identify a game; choose an explicit game before importing it.");
        }
        if (!GachaGameIds.IsSupported(game)) throw new InvalidDataException("The export identifies an unsupported game.");

        int timezone = info["region_time_zone"]?.Value<int?>() ?? info["timezone"]?.Value<int?>() ??
            GachaSyncService.GetTimezone(game, uid!, info["region"]?.Value<string>());
        if (timezone is < -12 or > 14) throw new InvalidDataException("The export timezone is invalid.");
        string? lang = info["lang"]?.Value<string>() ?? root["lang"]?.Value<string>();
        var rows = new List<GachaRow>(list.Count);
        foreach (JToken itemToken in list)
        {
            if (itemToken is not JObject item) throw new InvalidDataException("The export contains an invalid gacha record.");
            var copy = (JObject)item.DeepClone();
            string recordUid = Text(copy["uid"]) ?? uid!;
            if (!string.Equals(recordUid, uid, StringComparison.Ordinal))
                throw new InvalidDataException("The export contains records from more than one account.");
            copy["uid"] = uid;
            if (copy["gacha_type"] is null && copy["real_gacha_type"] is not null)
                copy["gacha_type"] = copy["real_gacha_type"]!.DeepClone();
            if (copy["name"] is null && copy["item_name"] is not null)
                copy["name"] = copy["item_name"]!.DeepClone();
            if (copy["lang"] is null && lang is not null) copy["lang"] = lang;
            string poolField = game == "hk4e_ugc" ? "op_gacha_type" : "gacha_type";
            if (copy[poolField] is null && game == "hk4e_ugc" && copy["gacha_type"] is not null)
                copy[poolField] = copy["gacha_type"]!.DeepClone();
            rows.Add(new GachaRow(game, uid!, timezone, copy) { Language = Text(copy["lang"]) ?? lang });
        }

        // Reuse the strict v4 validator after normalization.  This also
        // validates IDs, dates, ranks and duplicate keys before any write.
        var validated = GachaArchiveService.Parse(GachaArchiveService.Export(rows));
        warnings = new[] { "Legacy or third-party records were normalized to UIGF v4.2; the original input was not modified." };
        return validated;
    }

    private static string? NormalizeGameHint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string text = value.Trim().ToLowerInvariant();
        return text switch
        {
            "genshin" or "hk4e" or "hk4e_cn" or "hk4e_global" => "hk4e",
            "starrail" or "hkrpg" or "hkrpg_cn" or "hkrpg_global" => "hkrpg",
            "zzz" or "nap" or "nap_cn" or "nap_global" => "nap",
            "genshin_beyond" or "hk4e_ugc" or "hk4eugc" => "hk4e_ugc",
            _ => GachaGameIds.IsSupported(text) ? text : null,
        };
    }

    private static string? Text(JToken? token)
    {
        if (token is null || token.Type is JTokenType.Null or JTokenType.Undefined) return null;
        return token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
    }

    private static bool IsUid(string? uid) => long.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out long value) && value > 0;
}

public static class GachaExcelExporter
{
    private const string SpreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelationshipNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static void Write(string path, IEnumerable<GachaRow> source)
    {
        string target = Path.GetFullPath(path);
        string? parent = Path.GetDirectoryName(target);
        if (string.IsNullOrWhiteSpace(parent)) throw new IOException("Excel output has no parent directory.");
        Directory.CreateDirectory(parent);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var archive = System.IO.Compression.ZipFile.Open(temporary, System.IO.Compression.ZipArchiveMode.Create))
            {
                Add(archive, "[Content_Types].xml", """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                      <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                      <Default Extension="xml" ContentType="application/xml"/>
                      <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                      <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                    </Types>
                    """);
                Add(archive, "_rels/.rels", """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                      <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                    </Relationships>
                    """);
                Add(archive, "xl/workbook.xml", $"""
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <workbook xmlns="{SpreadsheetNamespace}" xmlns:r="{RelationshipNamespace}">
                      <sheets><sheet name="Gacha Records" sheetId="1" r:id="rId1"/></sheets>
                    </workbook>
                    """);
                Add(archive, "xl/_rels/workbook.xml.rels", """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                      <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                    </Relationships>
                    """);
                Add(archive, "xl/worksheets/sheet1.xml", BuildSheet(source));
            }
            File.Move(temporary, target, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string BuildSheet(IEnumerable<GachaRow> source)
    {
        var rows = source.OrderBy(x => x.Game, StringComparer.Ordinal)
            .ThenBy(x => x.Uid, StringComparer.Ordinal).ThenBy(x => x.Timestamp).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
        var cells = new List<string[]> {
            new[] { "Game", "UID", "Pool", "Name", "Item Type", "Rank", "Time", "Record ID", "Language", "UP" }
        };
        cells.AddRange(rows.Select(row => new[] {
            row.Game, row.Uid, row.Pool, row.Name,
            (string?)row.Data["item_type"] ?? "", row.Rank, row.Time, row.Id,
            row.Language ?? (string?)row.Data["lang"] ?? "", UpText(row.Data["is_up"]),
        }));
        var builder = new System.Text.StringBuilder();
        builder.Append($"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"{SpreadsheetNamespace}\"><sheetData>");
        for (int rowIndex = 0; rowIndex < cells.Count; rowIndex++)
        {
            builder.Append($"<row r=\"{rowIndex + 1}\">");
            for (int column = 0; column < cells[rowIndex].Length; column++)
            {
                string address = ColumnName(column + 1) + (rowIndex + 1);
                builder.Append($"<c r=\"{address}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{System.Security.SecurityElement.Escape(cells[rowIndex][column])}</t></is></c>");
            }
            builder.Append("</row>");
        }
        return builder.Append("</sheetData></worksheet>").ToString();
    }

    private static string UpText(JToken? token) => token is null ? "" :
        token.Type == JTokenType.Boolean ? (token.Value<bool>() ? "TRUE" : "FALSE") : token.ToString();

    private static string ColumnName(int index)
    {
        string result = "";
        while (index > 0)
        {
            index--;
            result = (char)('A' + index % 26) + result;
            index /= 26;
        }
        return result;
    }

    private static void Add(System.IO.Compression.ZipArchive archive, string name, string text)
    {
        var entry = archive.CreateEntry(name, System.IO.Compression.CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), new System.Text.UTF8Encoding(false));
        writer.Write(text.Trim());
    }
}
