using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// Download modes exposed by the HoYoPlay launcher protocol.  Patch is a
/// delta-first mode; it must always have a chunk or package fallback.
/// </summary>
public enum GameDownloadMode
{
    Auto = 0,
    Chunk = 1,
    Patch = 2,
    CompressedPackage = 3,
    SingleFile = 4,
}

public sealed record DownloadModeDecision(
    GameDownloadMode Mode,
    GameDownloadMode? Fallback,
    string Reason,
    bool IsFallback);

/// <summary>Converts official API values and user preferences into one safe mode.</summary>
public static class GameDownloadModeResolver
{
    public static GameDownloadMode Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return GameDownloadMode.Auto;
        return value.Trim().ToUpperInvariant() switch
        {
            "DOWNLOAD_MODE_CHUNK" or "CHUNK" => GameDownloadMode.Chunk,
            "DOWNLOAD_MODE_LDIFF" or "LDIFF" or "PATCH" => GameDownloadMode.Patch,
            "DOWNLOAD_MODE_FILE" or "FILE" or "SINGLE_FILE" => GameDownloadMode.SingleFile,
            "DOWNLOAD_MODE_PACKAGE" or "PACKAGE" or "COMPRESSED_PACKAGE" => GameDownloadMode.CompressedPackage,
            _ => GameDownloadMode.Auto,
        };
    }

    public static DownloadModeDecision Resolve(
        GameDownloadMode preference,
        string? officialDefault,
        bool hasChunk,
        bool hasPatch,
        bool hasPackage,
        bool hasSingleFile)
    {
        var requested = preference == GameDownloadMode.Auto ? Parse(officialDefault) : preference;
        var available = new HashSet<GameDownloadMode>();
        if (hasChunk) available.Add(GameDownloadMode.Chunk);
        if (hasPatch) available.Add(GameDownloadMode.Patch);
        if (hasPackage) available.Add(GameDownloadMode.CompressedPackage);
        if (hasSingleFile) available.Add(GameDownloadMode.SingleFile);

        if (requested == GameDownloadMode.Patch && !hasPatch)
        {
            var fallback = hasChunk
                ? GameDownloadMode.Chunk
                : hasPackage
                    ? GameDownloadMode.CompressedPackage
                    : hasSingleFile
                        ? GameDownloadMode.SingleFile
                        : GameDownloadMode.Auto;
            return new(fallback, null, "差分资源不可用，已回退到可用的完整资源模式。", true);
        }
        if (requested != GameDownloadMode.Auto && available.Contains(requested))
            return new(requested, requested == GameDownloadMode.Patch && hasChunk ? GameDownloadMode.Chunk : null, "已按下载偏好选择资源模式。", false);

        var selected = available.Contains(requested)
            ? requested
            : available.Contains(GameDownloadMode.Chunk)
                ? GameDownloadMode.Chunk
                : available.Contains(GameDownloadMode.CompressedPackage)
                    ? GameDownloadMode.CompressedPackage
                    : available.Contains(GameDownloadMode.SingleFile)
                        ? GameDownloadMode.SingleFile
                        : GameDownloadMode.Auto;
        var reason = selected == GameDownloadMode.Auto
            ? "服务器没有返回可用的资源计划。"
            : requested == selected
                ? "已使用服务器默认下载模式。"
                : "服务器默认模式不可用，已选择可用回退。";
        return new(selected, selected == GameDownloadMode.Patch && hasChunk ? GameDownloadMode.Chunk : null, reason, requested != selected);
    }
}
