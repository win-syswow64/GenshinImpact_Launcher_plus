using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;

namespace GenShin_Launcher_Plus.Service.Runtime;

/// <summary>Official cloud client pages that expose the gacha record entry.</summary>
public static class CloudGachaPageCatalog
{
    public static string? GetPageUrl(GameBiz biz) => biz.Value switch
    {
        "genshin_cn" => "https://ys.mihoyo.com/cloud/",
        "genshin_global" => "https://cloudgenshin.hoyoverse.com/",
        "zzz_cn" => "https://zzz.mihoyo.com/cloud-feat/",
        _ => null,
    };

    /// <summary>Webstatic record page prefix embedded in the cloud page markup.</summary>
    public static string? GetGachaPrefix(string game) => game switch
    {
        "genshin" => "https://webstatic.mihoyo.com/hk4e/event/e20190909gacha",
        "starrail" => "https://webstatic.mihoyo.com/hkrpg/event/e20211215gacha",
        _ => null,
    };
}

public sealed record CloudGachaSession(GameBiz GameBiz, string PageUrl, DateTimeOffset StartedAt);

public sealed record CloudGachaSyncResult(bool Success, int Added, string? Uid, string Message);

/// <summary>
/// Cloud edition gacha import. The cloud page is opened in the user's browser;
/// the launcher only reads the record link the page hands back, validates it
/// against the current server, keeps the authkey in memory, and clears it after
/// the sync finishes. It never writes the key to configuration, logs or disk.
/// </summary>
public sealed class CloudGachaService : IDisposable
{
    private readonly Func<GachaSyncService> _syncFactory;
    private readonly object _gate = new();
    private string? _pendingUrl;
    private string _pendingBiz = "";
    private bool _disposed;

    public CloudGachaService(Func<GachaSyncService>? syncFactory = null)
        => _syncFactory = syncFactory ?? (() => new GachaSyncService());

    public CloudGachaSession? Session { get; private set; }

    public bool HasPendingCredential { get { lock (_gate) return _pendingUrl != null; } }

    /// <summary>Redacted description of the accepted link; never contains the authkey.</summary>
    public string PendingDescription
    {
        get
        {
            lock (_gate) return _pendingUrl is null ? "尚未读取记录链接。" : DescribeUrl(_pendingUrl);
        }
    }

    public bool IsSupported(GameBiz biz) => CloudGachaPageCatalog.GetPageUrl(biz) != null;

    public CloudGachaSession? Start(GameBiz biz)
    {
        string? url = CloudGachaPageCatalog.GetPageUrl(biz);
        if (url is null) return null;
        Cancel();
        Session = new CloudGachaSession(biz.Value, url, DateTimeOffset.Now);
        return Session;
    }

    /// <summary>
    /// Accepts the record link (or the surrounding markup) returned by the cloud
    /// page. Only official hosts for the current server are accepted.
    /// </summary>
    public bool AcceptCallback(GameBiz biz, string? input, out string message)
    {
        if (!TryExtractGachaUrl(biz, input, out string? url, out message)) return false;
        lock (_gate)
        {
            _pendingUrl = url;
            _pendingBiz = biz.Value;
        }
        message = $"已读取 {DescribeUrl(url!)}，authkey 仅保留在本次会话中。";
        return true;
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _pendingUrl = null;
            _pendingBiz = "";
        }
    }

    public async Task<CloudGachaSyncResult> SyncAsync(
        GameBiz biz,
        GachaArchiveService archive,
        string? expectedUid = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (archive is null) throw new ArgumentNullException(nameof(archive));
        string? url;
        lock (_gate)
        {
            if (_pendingUrl is null || !string.Equals(_pendingBiz, biz.Value, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请先在云游戏页面登录并读取当前区服的记录链接。");
            url = _pendingUrl;
        }

        try
        {
            var rows = await _syncFactory()
                .FetchAsync(biz, url!, new GachaSyncOptions(false, expectedUid, null, 10_000, 300, archive.Read()), progress, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(expectedUid))
            {
                foreach (var row in rows)
                {
                    if (!string.Equals(row.Uid, expectedUid, StringComparison.Ordinal))
                        throw new InvalidDataException("云游戏记录属于其他角色，已拒绝导入。");
                }
            }
            int added = archive.Merge(rows);
            string uid = expectedUid ?? rows.FirstOrDefault()?.Uid ?? "";
            return new CloudGachaSyncResult(true, added, string.IsNullOrWhiteSpace(uid) ? null : uid,
                $"云游戏记录同步完成，新增 {added} 条。");
        }
        finally
        {
            // The authkey must not survive the request, successful or not.
            Cancel();
        }
    }

    public static bool TryExtractGachaUrl(GameBiz biz, string? input, out string? url, out string message)
    {
        url = null;
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            message = "请粘贴云游戏页面中的记录链接。";
            return false;
        }

        string text = input.Trim();
        string? prefix = CloudGachaPageCatalog.GetGachaPrefix(biz.Game);
        if (prefix != null)
        {
            int index = text.LastIndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                int end = text.IndexOfAny(new[] { '"', '\'', '<', ' ', '\r', '\n' }, index);
                text = end < 0 ? text[index..] : text[index..end];
            }
        }
        text = WebUtility.HtmlDecode(text).Trim();

        try
        {
            GachaSyncService.ParseAuthorization(text, biz);
        }
        catch (Exception ex)
        {
            Logger.Debug($"Cloud gacha link rejected: {ex.GetType().Name}", "CloudGacha");
            message = "记录链接不是当前区服的官方链接，或缺少 authkey。";
            return false;
        }

        url = text;
        message = "记录链接有效。";
        return true;
    }

    /// <summary>Host and path only; query parameters (authkey) are dropped.</summary>
    public static string DescribeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "记录链接";
        return uri.GetLeftPart(UriPartial.Path) + "（authkey 已隐藏）";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cancel();
    }
}
