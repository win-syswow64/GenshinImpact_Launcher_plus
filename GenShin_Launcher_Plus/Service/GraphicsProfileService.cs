using System;
using System.IO;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service;

public sealed record GraphicsProfile(string GameBiz, string HudAccent);

/// <summary>Stores launcher-side graphics presentation choices per game server.</summary>
public sealed class GraphicsProfileService
{
    private readonly string _root;

    public GraphicsProfileService(string? root = null)
        => _root = root ?? Path.Combine(AtomicJsonFile.Root, "GraphicsProfiles");

    public GraphicsProfile Read(GameBiz biz)
    {
        string path = PathFor(biz);
        if (!File.Exists(path)) return Default(biz);
        try
        {
            var value = JsonConvert.DeserializeObject<GraphicsProfile>(AtomicJsonFile.Read(path));
            return value is not null && IsColor(value.HudAccent)
                ? value with { GameBiz = biz.Value }
                : Default(biz);
        }
        catch { return Default(biz); }
    }

    public void Write(GameBiz biz, string hudAccent)
    {
        if (!biz.IsKnown()) throw new ArgumentException("Unknown game server.", nameof(biz));
        if (!IsColor(hudAccent)) throw new ArgumentException("HUD accent color must be a hex color.", nameof(hudAccent));
        AtomicJsonFile.Write(PathFor(biz), new GraphicsProfile(biz.Value, hudAccent.ToUpperInvariant()));
    }

    private string PathFor(GameBiz biz)
        => Path.Combine(_root, biz.Value + ".json");

    private static GraphicsProfile Default(GameBiz biz) => new(biz.Value, "#FF69B4");

    private static bool IsColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != 7 || value[0] != '#') return false;
        for (int index = 1; index < value.Length; index++)
            if (!Uri.IsHexDigit(value[index])) return false;
        return true;
    }
}
