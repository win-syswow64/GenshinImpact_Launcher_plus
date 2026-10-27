using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Shell;

public enum UserDataMigrationPhase
{
    None,
    Staging,
    Committed,
}

public sealed record UserDataMigrationJournal(
    UserDataMigrationPhase Phase,
    string SourceRoot,
    string TargetRoot,
    string StagingRoot,
    DateTimeOffset StartedAt);

public sealed record UserDataMigrationPlan(
    bool CanMigrate,
    string SourceRoot,
    string TargetRoot,
    long SourceBytes,
    int SourceFiles,
    long RequiredBytes,
    long AvailableBytes,
    IReadOnlyList<string> Problems)
{
    public string Summary => CanMigrate
        ? $"可迁移 {SourceFiles} 个文件（{SourceBytes} 字节）到 {TargetRoot}。"
        : string.Join(" ", Problems);
}

public sealed record UserDataMigrationResult(
    bool Success,
    bool RolledBack,
    long BytesCopied,
    int FileCount,
    string Message);

/// <summary>
/// Moves <c>UserData</c> to another drive with a journal, a staging copy and an
/// atomic pointer switch. The original data is never modified before the copy is
/// verified, so a failure - including a crash mid-copy or mid-switch - leaves a
/// runnable launcher with the previous data.
/// </summary>
public sealed class UserDataMigrationService
{
    /// <summary>Extra room required beyond the data itself for the atomic switch.</summary>
    public const long HeadroomBytes = 16L * 1024 * 1024;

    private readonly Func<string, long> _availableBytes;
    private readonly string _pointerPath;
    private readonly string _journalPath;

    public UserDataMigrationService(
        string pointerPath,
        string journalPath,
        Func<string, long>? availableBytes = null)
    {
        _pointerPath = pointerPath;
        _journalPath = journalPath;
        _availableBytes = availableBytes ?? GetAvailableBytes;
    }

    public string JournalPath => _journalPath;

    // Live services cache their data paths. Only switch the root before any
    // of them is constructed, while all launcher/worker readers are absent.
    public void Schedule(string source, string target, bool removeSource = false)
    {
        var plan = Plan(source, target);
        if (!plan.CanMigrate) throw new InvalidOperationException(plan.Summary);
        AtomicJsonFile.Write(_journalPath + ".pending", new PendingMigration(source, target, removeSource));
    }

    private sealed record PendingMigration(string Source, string Target, bool RemoveSource);

    public static IDisposable PrepareProcessDataAccess(string? configRoot = null)
    {
        configRoot ??= UserDataLocation.ConfigRoot;
        Directory.CreateDirectory(configRoot);
        string gate = Path.Combine(configRoot, "UserData.access.lock");
        var service = new UserDataMigrationService(Path.Combine(configRoot, UserDataLocation.PointerFileName),
            Path.Combine(configRoot, "UserDataMigration.journal.json"));
        FileStream? exclusive = null;
        try { exclusive = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { /* An existing launcher or tracker still owns the old root. */ }
        if (exclusive != null)
        {
            using (exclusive)
            {
                service.Recover();
                string pending = service._journalPath + ".pending";
                if (File.Exists(pending))
                {
                    var request = JsonConvert.DeserializeObject<PendingMigration>(File.ReadAllText(pending))
                        ?? throw new InvalidDataException("Invalid pending migration.");
                    // Recovery may already have completed this request's pointer
                    // commit. Do not copy into the now-populated target again.
                    if (UserDataLocation.PathsEqual(service.ReadPointerRoot(), request.Target) && Directory.Exists(request.Target))
                        File.Delete(pending);
                    else
                    {
                        var result = service.Migrate(request.Source, request.Target, request.RemoveSource);
                        if (result.Success) File.Delete(pending);
                        else Logger.Warn(result.Message + " 迁移请求保留，下次启动重试；当前继续使用原目录。", "Migration");
                    }
                }
            }
        }
        return new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
    }

    /// <summary>Pure pre-flight check: no directory is created or modified.</summary>
    public static UserDataMigrationPlan BuildPlan(
        string sourceRoot,
        string targetRoot,
        long sourceBytes,
        int sourceFiles,
        long availableBytes,
        bool targetHasContent)
    {
        var problems = new List<string>();
        string? source = UserDataLocation.Normalize(sourceRoot);
        string? target = UserDataLocation.Normalize(targetRoot);

        if (source is null) problems.Add("当前用户数据目录无效。");
        if (target is null) problems.Add("目标目录必须是完整的绝对路径。");
        if (source is not null && target is not null)
        {
            if (UserDataLocation.PathsEqual(source, target)) problems.Add("目标目录与当前用户数据目录相同。");
            else if (IsInside(target, source)) problems.Add("目标目录不能位于当前用户数据目录内部。");
            else if (IsInside(source, target)) problems.Add("当前用户数据目录不能位于目标目录内部。");
        }
        if (targetHasContent) problems.Add("目标目录已存在内容，请先选择一个空目录。");

        long required = sourceBytes + HeadroomBytes;
        if (target is not null && !targetHasContent && availableBytes < required)
            problems.Add($"目标磁盘可用空间不足：需要 {required} 字节，可用 {availableBytes} 字节。");

        return new UserDataMigrationPlan(
            problems.Count == 0,
            source ?? sourceRoot,
            target ?? targetRoot,
            sourceBytes,
            sourceFiles,
            required,
            availableBytes,
            problems);
    }

    public UserDataMigrationPlan Plan(string sourceRoot, string targetRoot)
    {
        long bytes = DirectorySize(sourceRoot, out int files);
        bool targetHasContent = HasContent(targetRoot);
        long available = _availableBytes(UserDataLocation.Normalize(targetRoot) ?? targetRoot);
        return BuildPlan(sourceRoot, targetRoot, bytes, files, available, targetHasContent);
    }

    /// <summary>Copies, verifies, switches the pointer and only then (optionally) removes the source.</summary>
    public UserDataMigrationResult Migrate(string sourceRoot, string targetRoot, bool removeSource = false)
    {
        string? source = UserDataLocation.Normalize(sourceRoot);
        string? target = UserDataLocation.Normalize(targetRoot);
        if (source is null || target is null)
            return new UserDataMigrationResult(false, false, 0, 0, "用户数据目录无效。");
        try { Directory.CreateDirectory(source); }
        catch (Exception ex)
        {
            return new UserDataMigrationResult(false, false, 0, 0, $"无法访问当前用户数据目录：{ex.Message}");
        }

        var plan = Plan(source, target);
        if (!plan.CanMigrate) return new UserDataMigrationResult(false, false, 0, 0, plan.Summary);

        string staging = target + ".migrating-" + Guid.NewGuid().ToString("N");
        WriteJournal(new UserDataMigrationJournal(UserDataMigrationPhase.Staging, source, target, staging, DateTimeOffset.Now));

        long copied = 0;
        int files = 0;
        try
        {
            Directory.CreateDirectory(staging);
            CopyTree(source, staging, ref copied, ref files);

            if (!Verify(source, staging, out string verificationError))
                throw new InvalidDataException(verificationError);

            if (Directory.Exists(target))
            {
                if (HasContent(target)) throw new InvalidDataException("目标目录在迁移过程中出现了内容，已放弃迁移。");
                Directory.Delete(target, recursive: false);
            }
            Directory.Move(staging, target);
            UserDataLocation.WritePointer(_pointerPath, target);
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(staging);
            ClearJournal();
            Logger.Warn($"User data migration rolled back: {ex.Message}", "Migration");
            return new UserDataMigrationResult(false, true, 0, 0,
                $"迁移失败并已回滚，原数据未改动：{ex.Message}");
        }

        WriteJournal(new UserDataMigrationJournal(UserDataMigrationPhase.Committed, source, target, "", DateTimeOffset.Now));
        ClearJournal();

        bool removed = false;
        if (removeSource && !UserDataLocation.PathsEqual(source, target))
        {
            TryDeleteDirectory(source);
            removed = Directory.Exists(source) == false;
        }

        string message = removed
            ? $"已迁移 {files} 个文件（{copied} 字节）到 {target}，原目录已清理。"
            : $"已迁移 {files} 个文件（{copied} 字节）到 {target}，原目录保留作为回退。";
        return new UserDataMigrationResult(true, false, copied, files, message);
    }

    /// <summary>
    /// Finishes or rolls back a migration that was interrupted by a crash. Safe to
    /// call on every startup; returns null when there is nothing to recover.
    /// </summary>
    public UserDataMigrationResult? Recover()
    {
        var journal = ReadJournal();
        if (journal is null) return null;

        if (journal.Phase == UserDataMigrationPhase.Staging)
        {
            // A crash may occur after the atomic pointer switch but before
            // the committed journal. The pointer is the commit decision.
            if (UserDataLocation.PathsEqual(ReadPointerRoot(), journal.TargetRoot) &&
                Directory.Exists(journal.TargetRoot))
            {
                ClearJournal();
                return new UserDataMigrationResult(true, false, 0, 0,
                    $"上次迁移已提交，当前使用 {journal.TargetRoot}；原目录保留。 ");
            }
            UserDataLocation.WritePointer(_pointerPath, journal.SourceRoot);
            TryDeleteDirectory(journal.StagingRoot);
            ClearJournal();
            Logger.Warn("An unfinished user data migration was rolled back.", "Migration");
            return new UserDataMigrationResult(false, true, 0, 0,
                "上次用户数据迁移未完成，已回滚，当前仍使用原目录。");
        }

        if (!UserDataLocation.PathsEqual(ReadPointerRoot(), journal.TargetRoot)
            && Directory.Exists(journal.TargetRoot))
        {
            UserDataLocation.WritePointer(_pointerPath, journal.TargetRoot);
        }
        ClearJournal();
        return new UserDataMigrationResult(true, false, 0, 0,
            $"上次用户数据迁移已确认，当前使用 {journal.TargetRoot}。");
    }

    /// <summary>Rolls back to the default root and returns the data directory in use.</summary>
    public void ResetToDefault() => UserDataLocation.ClearPointer(_pointerPath);

    public static long DirectorySize(string path) => DirectorySize(path, out _);

    public static long DirectorySize(string path, out int fileCount)
    {
        fileCount = 0;
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                    fileCount++;
                }
                catch { }
            }
        }
        catch { }
        return total;
    }

    private static void CopyTree(string source, string destination, ref long bytes, ref int files)
    {
        foreach (string dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));

        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            string target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
            bytes += new FileInfo(target).Length;
            files++;
        }
    }

    private static bool Verify(string source, string staging, out string error)
    {
        long expected = DirectorySize(source, out int expectedFiles);
        long actual = DirectorySize(staging, out int actualFiles);
        if (expected != actual || expectedFiles != actualFiles)
        {
            error = $"复制校验失败：源 {expectedFiles} 个文件/{expected} 字节，目标 {actualFiles} 个文件/{actual} 字节。";
            return false;
        }
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string copy = Path.Combine(staging, Path.GetRelativePath(source, file));
            using var input = File.OpenRead(file);
            using var output = File.OpenRead(copy);
            if (!SHA256.HashData(input).SequenceEqual(SHA256.HashData(output)))
            {
                error = "复制内容校验失败：" + Path.GetRelativePath(source, file);
                return false;
            }
        }
        error = "";
        return true;
    }

    private static bool HasContent(string path)
    {
        try
        {
            return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch
        {
            return false;
        }
    }

    private static bool IsInside(string candidate, string parent)
    {
        string a = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string b = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private static long GetAvailableBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return 0;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return 0;
        }
    }

    private UserDataMigrationJournal? ReadJournal()
    {
        try
        {
            if (!File.Exists(_journalPath)) return null;
            return JsonConvert.DeserializeObject<UserDataMigrationJournal>(AtomicJsonFile.Read(_journalPath));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Unable to read the migration journal: {ex.Message}", "Migration");
            return null;
        }
    }

    private void WriteJournal(UserDataMigrationJournal journal) => AtomicJsonFile.Write(_journalPath, journal);

    private void ClearJournal()
    {
        try { if (File.Exists(_journalPath)) File.Delete(_journalPath); }
        catch { }
    }

    private string? ReadPointerRoot()
    {
        UserDataLocation.TryReadPointer(_pointerPath, out string? root, out _);
        return root;
    }
}
