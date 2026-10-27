using System;

namespace GenShin_Launcher_Plus.Service.Library;

public static class PlayTimeFormatting
{
    public static string Duration(TimeSpan duration)
    {
        long minutes = Math.Max(0, (long)duration.TotalMinutes);
        return $"{minutes / 60}h{minutes % 60}m";
    }
}
