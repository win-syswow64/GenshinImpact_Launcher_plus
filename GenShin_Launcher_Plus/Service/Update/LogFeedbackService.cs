using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using GenShin_Launcher_Plus.Service.Shell;

namespace GenShin_Launcher_Plus.Service.Update;

/// <summary>
/// Removes everything that could identify a person or grant access to an account.
/// The rules are applied to the preview and to every exported file, so the raw logs
/// never leave the machine unredacted.
/// </summary>
public sealed partial class LogRedactor
{
    public const string Placeholder = "<已隐藏>";

    public static readonly string[] SecretKeys =
    {
        "authkey", "auth_key", "cookie_token", "cookie", "stoken", "ltoken", "ltmid", "lmid",
        "login_ticket", "game_token", "session_id", "sessionid", "password", "passwd", "secret",
        "ticket", "access_token", "refresh_token", "token", "sign", "device_id", "device_fp",
        "deviceid", "ds", "cnonce", "mid", "account_id", "accountid",
    };

    [GeneratedRegex(@"(?i)([A-Za-z]:\\Users\\)[^\\\s""']+")]
    private static partial Regex UserPathRegex();

    [GeneratedRegex(@"(?i)([A-Za-z]:\\Documents and Settings\\)[^\\\s""']+")]
    private static partial Regex LegacyUserPathRegex();

    [GeneratedRegex(@"(?i)\b(cookie|set-cookie)\s*:\s*[^\r\n]+")]
    private static partial Regex CookieHeaderRegex();

    /// <summary>
    /// Matches <c>key=value</c>, <c>key: value</c> and the quoted JSON form
    /// <c>"key":"value"</c>. The optional quote after the key is what makes the JSON
    /// shape match; without it every quoted credential in a log line would survive.
    /// </summary>
    [GeneratedRegex(@"\b([A-Za-z0-9_\-\.]+)""?\s*[=:]\s*(""?)([^\s""'&,;\)\}]{4,})")]
    private static partial Regex AssignmentRegex();

    public (string Text, int Count) Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return (text ?? "", 0);
        int count = 0;
        string result = text!;

        result = Replace(UserPathRegex(), result, "$1<user>", ref count);
        result = Replace(LegacyUserPathRegex(), result, "$1<user>", ref count);
        result = Replace(CookieHeaderRegex(), result, "Cookie: " + Placeholder, ref count);

        result = AssignmentRegex().Replace(result, match =>
        {
            string key = match.Groups[1].Value;
            if (!IsSecretKey(key)) return match.Value;
            count++;
            return $"{key}={Placeholder}";
        });

        return (result, count);
    }

    public static bool IsSecretKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        string normalized = key!.Trim().ToLowerInvariant();
        return SecretKeys.Contains(normalized)
               || SecretKeys.Any(secret => normalized.EndsWith("_" + secret, StringComparison.Ordinal))
               || normalized.StartsWith("x-rpc-", StringComparison.Ordinal);
    }

    private static string Replace(Regex regex, string input, string replacement, ref int count)
    {
        count += regex.Matches(input).Count;
        return regex.Replace(input, replacement);
    }
}

public sealed record LogFeedbackFile(string Name, string Path, long Bytes, bool Truncated);

public sealed record LogFeedbackBundle(
    string Preview,
    IReadOnlyList<LogFeedbackFile> Files,
    long Bytes,
    int RedactedItems,
    bool Truncated,
    string Summary);

public sealed record LogFeedbackExportResult(bool Success, string Message, string? Path, long Bytes)
{
    public static LogFeedbackExportResult Failure(string message) => new(false, message, null, 0);
}

/// <summary>
/// Builds the feedback package the user can inspect before anything is written.
/// Collecting and exporting are local operations only: this service has no upload
/// step and never sends anything by itself.
/// </summary>
public sealed class LogFeedbackService
{
    public const long MaxTotalBytes = 8L * 1024 * 1024;
    public const int MaxFiles = 6;

    private readonly string _logDirectory;
    private readonly string _applicationName;
    private readonly string _applicationVersion;
    private readonly Func<string> _environmentSummary;

    public LogFeedbackService(
        string logDirectory,
        Func<string>? environmentSummary = null,
        string? applicationName = null,
        string? applicationVersion = null)
    {
        _logDirectory = logDirectory ?? "";
        _environmentSummary = environmentSummary ?? (() => "");
        _applicationName = string.IsNullOrWhiteSpace(applicationName) ? "原神启动器Plus" : applicationName!;
        _applicationVersion = applicationVersion
                              ?? typeof(LogFeedbackService).Assembly.GetName().Version?.ToString()
                              ?? "";
    }

    public LogRedactor Redactor { get; } = new();

    /// <summary>Short environment summary for the preview. Paths are redacted later
    /// like any other content, so nothing identifying leaves the machine unredacted.</summary>
    public static string DescribeEnvironment(string installRoot, string userDataRoot, string installType)
        => $"系统：{RuntimeInformation.OSDescription}（{RuntimeInformation.OSArchitecture}）" + Environment.NewLine
           + $"运行时：.NET {Environment.Version}" + Environment.NewLine
           + $"安装类型：{installType}" + Environment.NewLine
           + $"启动器目录：{installRoot}" + Environment.NewLine
           + $"用户数据目录：{userDataRoot}";

    /// <summary>
    /// Reads the newest logs, redacts them and returns a preview. Nothing is written
    /// until <see cref="Export"/> is called with a path the user chose.
    /// </summary>
    public LogFeedbackBundle Collect(string? extraLogPath = null)
    {
        var files = new List<LogFeedbackFile>();
        var preview = new StringBuilder();
        long total = 0;
        int redacted = 0;
        bool truncated = false;

        preview.AppendLine($"{_applicationName} 反馈包");
        preview.AppendLine($"版本：{_applicationVersion}");
        preview.AppendLine($"时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");

        // The environment summary carries installation and user data paths, so it goes
        // through the same redaction as the log text.
        var (safeEnvironment, environmentRedactions) = Redactor.Redact(Safe(_environmentSummary));
        redacted += environmentRedactions;
        if (safeEnvironment.Length > 0) preview.AppendLine(safeEnvironment);
        preview.AppendLine();

        var candidates = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(_logDirectory) && Directory.Exists(_logDirectory))
                candidates.AddRange(Directory.GetFiles(_logDirectory, "*.log")
                    .OrderByDescending(x => x)
                    .Take(Math.Max(1, MaxFiles)));
        }
        catch (Exception ex)
        {
            preview.AppendLine($"无法读取日志目录：{ex.GetType().Name}");
        }
        if (!string.IsNullOrWhiteSpace(extraLogPath) && File.Exists(extraLogPath))
            candidates.Insert(0, extraLogPath!);

        if (candidates.Count == 0)
            preview.AppendLine("没有可用的日志文件。");

        foreach (string path in candidates)
        {
            long size = 0;
            try { size = new FileInfo(path).Length; }
            catch { }
            bool fileTruncated = total + size > MaxTotalBytes;
            long allowed = fileTruncated ? Math.Max(0, MaxTotalBytes - total) : size;

            string text = ReadPrefix(path, allowed, out bool cut);
            var (safeText, count) = Redactor.Redact(text);
            redacted += count;
            total += Math.Min(size, allowed);
            truncated |= fileTruncated || cut;

            files.Add(new LogFeedbackFile(Path.GetFileName(path), path, Math.Min(size, allowed), fileTruncated || cut));
            preview.AppendLine($"--- {Path.GetFileName(path)}（{(fileTruncated || cut ? "已截断" : "完整")}，{CacheCleanupResult.FormatSize(allowed)}）---");
            preview.AppendLine(safeText.TrimEnd());
            preview.AppendLine();
            if (total >= MaxTotalBytes) break;
        }

        string summary = files.Count == 0
            ? "没有可导出的日志。"
            : $"{files.Count} 个日志文件，共 {CacheCleanupResult.FormatSize(total)}，"
              + $"已隐藏 {redacted} 处敏感内容" + (truncated ? "，内容已截断。" : "。");

        return new LogFeedbackBundle(preview.ToString(), files, total, redacted, truncated, summary);
    }

    /// <summary>Writes the inspected bundle to a path the user selected. A .zip target
    /// also contains the redacted logs; the raw files are never copied as-is.</summary>
    public LogFeedbackExportResult Export(LogFeedbackBundle bundle, string targetPath)
    {
        if (bundle is null) return LogFeedbackExportResult.Failure("没有可导出的内容。");
        if (string.IsNullOrWhiteSpace(targetPath) || !Path.IsPathFullyQualified(targetPath))
            return LogFeedbackExportResult.Failure("请选择绝对路径作为导出位置。");

        try
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
            Directory.CreateDirectory(directory);

            if (targetPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
                var entry = archive.CreateEntry("反馈预览.txt", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                    writer.Write(bundle.Preview);

                foreach (var file in bundle.Files)
                {
                    var logEntry = archive.CreateEntry("logs/" + file.Name, CompressionLevel.Optimal);
                    using var writer = new StreamWriter(logEntry.Open(), new UTF8Encoding(false));
                    var (safeText, _) = Redactor.Redact(ReadPrefix(file.Path, file.Bytes, out _));
                    writer.Write(safeText);
                }
            }
            else
            {
                File.WriteAllText(targetPath, bundle.Preview, new UTF8Encoding(false));
            }

            long written = new FileInfo(targetPath).Length;
            return new LogFeedbackExportResult(true,
                $"已导出到 {targetPath}（{CacheCleanupResult.FormatSize(written)}），内容已脱敏，未上传任何数据。",
                targetPath, written);
        }
        catch (Exception ex)
        {
            return LogFeedbackExportResult.Failure($"导出失败：{ex.Message}");
        }
    }

    private static string ReadPrefix(string path, long bytes, out bool truncated)
    {
        truncated = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (bytes <= 0) { truncated = stream.Length > 0; return ""; }
            long take = Math.Min(bytes, stream.Length);
            var buffer = new byte[take];
            int read = stream.Read(buffer, 0, buffer.Length);
            truncated = stream.Length > read;
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch
        {
            return "";
        }
    }

    private static string Safe(Func<string> factory)
    {
        try { return factory() ?? ""; }
        catch { return ""; }
    }
}
