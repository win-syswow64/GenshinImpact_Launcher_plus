using System;
using System.IO;
using GenShin_Launcher_Plus.Service.Shell;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Library;

internal static class AtomicJsonFile
{
    /// <summary>Follows the resolved user data root, so a migrated location is used immediately.</summary>
    public static string Root => Path.Combine(UserDataLocation.Resolve(), "Library");

    public static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static void Write(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonConvert.SerializeObject(value, Formatting.Indented));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
