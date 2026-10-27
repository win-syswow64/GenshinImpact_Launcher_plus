using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.Service.Shell;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// Keeps the read marker for official launcher posts.  Only a hash of the
/// GameBiz/link pair is persisted; article content and URLs are not copied into
/// the local read-state file.
/// </summary>
public sealed class GameNoticeReadStateService
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);

    public GameNoticeReadStateService(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(UserDataLocation.Resolve(), "Notices", "read.json"));
        Load();
    }

    public string StoragePath => _path;

    public bool IsRead(string gameBiz, GameNewsItem item)
    {
        if (item is null) return false;
        lock (_gate) return _read.Contains(BuildKey(gameBiz, item));
    }

    public void MarkRead(string gameBiz, GameNewsItem item)
    {
        if (item is null) return;
        lock (_gate)
        {
            if (_read.Add(BuildKey(gameBiz, item))) SaveLocked();
        }
    }

    public void MarkAllRead(string gameBiz, IEnumerable<GameNewsItem> items)
    {
        if (items is null) return;
        lock (_gate)
        {
            bool changed = false;
            foreach (var item in items)
                if (item != null) changed |= _read.Add(BuildKey(gameBiz, item));
            if (changed) SaveLocked();
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return;
            try
            {
                var root = JObject.Parse(AtomicJsonFile.Read(_path));
                if (root["read"] is not JArray values) return;
                foreach (var value in values.Values<string>().Where(x => !string.IsNullOrWhiteSpace(x)))
                    _read.Add(value);
            }
            catch (Exception)
            {
                _read.Clear();
            }
        }
    }

    private void SaveLocked()
    {
        var root = new JObject
        {
            ["version"] = 1,
            ["read"] = new JArray(_read.OrderBy(x => x, StringComparer.Ordinal)),
        };
        AtomicJsonFile.Write(_path, root);
    }

    private static string BuildKey(string gameBiz, GameNewsItem item)
    {
        string value = (gameBiz ?? string.Empty).Trim().ToLowerInvariant() + "\n" + (item.Link ?? string.Empty).Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
