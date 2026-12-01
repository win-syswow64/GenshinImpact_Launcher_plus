using System.Collections.Generic;

namespace GenShin_Launcher_Plus.Service;

public class AudioPackInfo
{
    public string Field { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool IsInstalled { get; set; }
    public bool IsSelected { get; set; }
    public string ButtonText => IsInstalled ? "已安装" : "安装";
    public bool CanInstall => !IsInstalled;
}

public class GameResourceIssue
{
    public string RelativePath { get; set; } = "";
    public long Size { get; set; }
    public string MD5 { get; set; } = "";
    public string ManifestField { get; set; } = "";
    public string Reason { get; set; } = "";
}

public class GameResourceVerificationResult
{
    public int TotalFiles { get; set; }
    public int ValidFiles { get; set; }
    public int MissingFiles { get; set; }
    public int InvalidFiles { get; set; }
    public List<GameResourceIssue> Issues { get; set; } = new();
    public bool IsHealthy => MissingFiles == 0 && InvalidFiles == 0;
}
