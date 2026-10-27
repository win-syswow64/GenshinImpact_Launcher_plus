using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GenShin_Launcher_Plus.Service.Update;

/// <summary>
/// How far each promised platform has actually been taken. Only a platform with real
/// build and run evidence may be marked <see cref="PlatformState.Verified"/>; the rest
/// stay declared and say why, instead of being counted as supported.
/// </summary>
public enum PlatformState
{
    Verified,
    Declared,
}

public sealed record PlatformTarget(string Rid, string Architecture, PlatformState State, string Evidence);

/// <summary>Native or third party component that ships with the launcher.</summary>
public sealed record NativeComponent(
    string Name,
    string PackageId,
    string Purpose,
    string? LicenseFile,
    IReadOnlyList<string> RuntimePaths);

public sealed record AuditEntry(string Subject, string Severity, string Message)
{
    public const string Error = "错误";
    public const string Warning = "警告";
    public const string Info = "信息";
}

public sealed record PlatformAuditReport(bool Healthy, IReadOnlyList<AuditEntry> Entries, string Summary)
{
    public IEnumerable<AuditEntry> Problems => Entries.Where(x => x.Severity == AuditEntry.Error);
}

public static class PlatformMatrix
{
    /// <summary>The architecture this repository publishes and verifies.</summary>
    public const string PrimaryRid = "win-x64";

    public static IReadOnlyList<PlatformTarget> Targets { get; } = new[]
    {
        new PlatformTarget("win-x64", "x64", PlatformState.Verified,
            "Release 构建 + 全部受控夹具（Tests/Verify.ps1），原生 Snap.HPatch 随包分发"),
        new PlatformTarget("win-x86", "x86", PlatformState.Declared,
            "未在 32 位 Windows 上构建或运行，仅声明为构建目标"),
        new PlatformTarget("win-arm64", "arm64", PlatformState.Declared,
            "无 ARM64 设备；原生库需对应 RID 资源，未做运行验证"),
    };

    public static IReadOnlyList<NativeComponent> Components { get; } = new[]
    {
        new NativeComponent("Snap.HPatch", "Starward.NativeLib",
            "增量补丁与 zstd 流解压（游戏清单、发行包）",
            "GenShin_Launcher_Plus/ThirdParty/SnapHPatch/LICENSE",
            new[] { "runtimes/win-x64/native/Snap.HPatch.dll" }),
        new NativeComponent("LibVLC", "VideoLAN.LibVLC.Windows",
            "背景视频播放（LibVLCSharp）", null,
            new[] { "libvlc/win-x64/libvlc.dll", "libvlc/win-x64/libvlccore.dll" }),
        new NativeComponent("SkiaSharp", "SkiaSharp",
            "图像解码与编码（截图转换）", null,
            new[] { "runtimes/win-x64/native/libSkiaSharp.dll" }),
    };

    /// <summary>
    /// Checks that the promised matrix is explicit, that every declared target has a
    /// build entry, and that redistributed native components carry their license or a
    /// package reference. A missing runtime binary is reported, never silently passed.
    /// </summary>
    public static PlatformAuditReport Audit(string workspaceRoot, string? applicationDirectory = null)
    {
        var entries = new List<AuditEntry>();
        string root = Path.GetFullPath(workspaceRoot);

        int verified = Targets.Count(x => x.State == PlatformState.Verified);
        entries.Add(verified == 1
            ? new AuditEntry("平台声明", AuditEntry.Info, $"仅 {Targets.First(x => x.State == PlatformState.Verified).Rid} 有构建与运行证据。")
            : new AuditEntry("平台声明", AuditEntry.Error, $"有 {verified} 个平台被标记为已验证，必须只有一个且有证据。"));

        foreach (var target in Targets.Where(x => x.State == PlatformState.Declared))
        {
            entries.Add(string.IsNullOrWhiteSpace(target.Evidence)
                ? new AuditEntry($"{target.Rid} 未验证原因", AuditEntry.Error, "声明为未验证但没有写明原因。")
                : new AuditEntry($"{target.Rid} 未验证原因", AuditEntry.Info, target.Evidence));
        }

        string csprojPath = Path.Combine(root, "GenShin_Launcher_Plus", "GenShin_Launcher_Plus.csproj");
        string csproj = ReadIfExists(csprojPath);
        entries.Add(csproj.Length > 0
            ? new AuditEntry("项目平台声明", AuditEntry.Info, "GenShin_Launcher_Plus.csproj 可读取。")
            : new AuditEntry("项目平台声明", AuditEntry.Error, $"找不到项目文件：{csprojPath}"));

        string buildScript = Path.Combine(root, "Tools", "Build-Release.ps1");
        string script = ReadIfExists(buildScript);
        entries.Add(script.Length > 0
            ? new AuditEntry("发行脚本", AuditEntry.Info, "Tools/Build-Release.ps1 可读取。")
            : new AuditEntry("发行脚本", AuditEntry.Error, "缺少发行脚本 Tools/Build-Release.ps1。"));

        foreach (var target in Targets)
        {
            bool inProject = csproj.Contains(target.Rid, StringComparison.OrdinalIgnoreCase);
            bool inScript = script.Contains(target.Rid, StringComparison.OrdinalIgnoreCase);
            entries.Add(inProject || inScript
                ? new AuditEntry($"目标声明 {target.Rid}", AuditEntry.Info,
                    inProject && inScript ? "项目文件与发行脚本都已声明。"
                    : inProject ? "项目文件已声明；脚本未列出。" : "发行脚本已声明；项目文件未列出。")
                : new AuditEntry($"目标声明 {target.Rid}", AuditEntry.Error,
                    $"项目文件与发行脚本都没有声明 {target.Rid}。"));
        }

        foreach (var component in Components)
        {
            if (!string.IsNullOrWhiteSpace(component.LicenseFile))
            {
                string license = Path.Combine(root, component.LicenseFile!.Replace('/', Path.DirectorySeparatorChar));
                entries.Add(File.Exists(license)
                    ? new AuditEntry($"{component.Name} 许可证", AuditEntry.Info, $"{component.LicenseFile} 随包分发。")
                    : new AuditEntry($"{component.Name} 许可证", AuditEntry.Error, $"缺少许可证文件：{component.LicenseFile}。"));
            }
            else
            {
                entries.Add(csproj.Contains($"\"{component.PackageId}\"", StringComparison.OrdinalIgnoreCase)
                    ? new AuditEntry($"{component.Name} 许可证", AuditEntry.Info,
                        $"许可证随 NuGet 包 {component.PackageId} 分发，项目已引用该包。")
                    : new AuditEntry($"{component.Name} 许可证", AuditEntry.Error,
                        $"既没有仓库内许可证，项目也未引用 {component.PackageId}。"));
            }

            if (string.IsNullOrWhiteSpace(applicationDirectory)) continue;
            foreach (string relative in component.RuntimePaths)
            {
                string path = Path.Combine(applicationDirectory!, relative.Replace('/', Path.DirectorySeparatorChar));
                entries.Add(File.Exists(path)
                    ? new AuditEntry($"{component.Name} 原生文件", AuditEntry.Info, $"存在：{relative}")
                    : new AuditEntry($"{component.Name} 原生文件", AuditEntry.Warning,
                        $"当前输出缺少 {relative}；发布构建必须包含它。"));
            }
        }

        int errors = entries.Count(x => x.Severity == AuditEntry.Error);
        int warnings = entries.Count(x => x.Severity == AuditEntry.Warning);
        string summary = errors == 0
            ? $"平台矩阵检查通过：{Targets.Count} 个目标（已验证 {verified}），{Components.Count} 个原生组件"
              + (warnings > 0 ? $"，{warnings} 条提示（未发布的输出缺少原生文件属正常）。" : "。")
            : $"平台矩阵检查失败：{errors} 项错误，{warnings} 条提示。";
        return new PlatformAuditReport(errors == 0, entries, summary);
    }

    private static string ReadIfExists(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch { return ""; }
    }
}
