using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Update;

public sealed class UpdatePlanFileEntry
{
    [JsonProperty("path")]
    public string Path { get; set; } = "";

    [JsonProperty("size")]
    public long Size { get; set; }

    [JsonProperty("hash")]
    public string Hash { get; set; } = "";
}

/// <summary>
/// Durable record of an update that is being applied. It exists so a crash in the
/// middle of the switch can be detected on the next start and either completed or
/// rolled back, instead of leaving a half-replaced installation behind.
/// </summary>
public sealed class UpdateJournalEntry
{
    [JsonProperty("version")]
    public string Version { get; set; } = "";

    [JsonProperty("phase")]
    public string Phase { get; set; } = nameof(UpdateJournalPhase.Prepared);

    [JsonProperty("install_root")]
    public string InstallRoot { get; set; } = "";

    [JsonProperty("staging_directory")]
    public string StagingDirectory { get; set; } = "";

    [JsonProperty("backup_directory")]
    public string BackupDirectory { get; set; } = "";

    [JsonProperty("files")]
    public List<UpdatePlanFileEntry> Files { get; set; } = new();

    [JsonProperty("deletions")]
    public List<string> Deletions { get; set; } = new();

    [JsonProperty("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    [JsonProperty("message")]
    public string Message { get; set; } = "";
}

public enum UpdateJournalPhase
{
    /// <summary>Staging is complete and verified; the switch has not started.</summary>
    Prepared,

    /// <summary>The switch is running. A journal in this phase after a restart means it was interrupted.</summary>
    Applying,

    Applied,
    RolledBack,
    Failed,
}

public sealed class UpdateJournal
{
    public const string FileName = "journal.json";

    public static string PathFor(string installRoot) => Path.Combine(installRoot, "Config", "Update", FileName);

    public static UpdateJournalEntry? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonConvert.DeserializeObject<UpdateJournalEntry>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Update journal could not be read: {ex.GetType().Name}", "Update");
            return null;
        }
    }

    public static void Write(string path, UpdateJournalEntry entry)
    {
        entry.UpdatedAt = DateTimeOffset.Now;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonConvert.SerializeObject(entry, Formatting.Indented));
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch { }
            }
        }
    }

    public static void Clear(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

/// <summary>Records which files existed before the switch, so a rollback knows both
/// what to copy back and what to delete.</summary>
internal sealed class UpdateBackupIndex
{
    public sealed class Item
    {
        [JsonProperty("path")]
        public string Path { get; set; } = "";

        [JsonProperty("existed")]
        public bool Existed { get; set; }
    }

    [JsonProperty("files")]
    public List<Item> Files { get; set; } = new();

    public const string FileName = "backup.json";

    public static string PathFor(string backupDirectory) => Path.Combine(backupDirectory, FileName);
}

/// <summary>
/// Performs the actual switch. It runs in the update agent process, never in the
/// launcher itself, and every step is verified: a failed switch restores the
/// previous files so a runnable version is always left behind.
/// </summary>
public sealed class UpdateApplier
{
    private readonly string _installRoot;
    private readonly string _userDataRoot;

    public UpdateApplier(string installRoot, string userDataRoot)
    {
        _installRoot = Path.GetFullPath(installRoot);
        _userDataRoot = userDataRoot ?? "";
    }

    /// <summary>Verifies the staging directory without touching the installation.</summary>
    public async Task<(bool Ok, string Message)> VerifyStagingAsync(
        UpdateJournalEntry entry,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entry.StagingDirectory) || !Directory.Exists(entry.StagingDirectory))
            return (false, "暂存目录不存在，未做任何改动。");
        foreach (var file in entry.Files)
        {
            string? staged = UpdatePaths.Combine(entry.StagingDirectory, file.Path);
            if (staged is null) return (false, $"暂存目录包含不安全路径：{file.Path}。");
            var (ok, _) = await UpdateHashes.VerifyFileAsync(staged, file.Size, file.Hash, cancellationToken).ConfigureAwait(false);
            if (!ok) return (false, $"暂存文件校验失败：{file.Path}。");
        }
        return (true, $"暂存文件已校验（{entry.Files.Count} 个）。");
    }

    public async Task<UpdateApplyResult> ApplyAsync(UpdateJournalEntry entry, CancellationToken cancellationToken = default)
    {
        string journalPath = UpdateJournal.PathFor(_installRoot);
        var plan = new List<(UpdatePlanFileEntry File, string Target, string Staged, bool Existed)>();
        var deleted = new List<(string Target, bool Existed)>();

        try
        {
            if (string.IsNullOrWhiteSpace(entry.StagingDirectory) || !Directory.Exists(entry.StagingDirectory))
                return UpdateApplyResult.Failure("暂存目录不存在，未做任何改动。");

            foreach (var file in entry.Files)
            {
                string? target = UpdatePaths.Combine(_installRoot, file.Path);
                if (target is null) return UpdateApplyResult.Failure($"安装路径不安全：{file.Path}。");
                if (UpdatePaths.IsProtectedRelativePath(file.Path, _userDataRoot))
                    return UpdateApplyResult.Failure($"拒绝覆盖受保护的用户目录：{file.Path}。");
                string? staged = UpdatePaths.Combine(entry.StagingDirectory, file.Path);
                if (staged is null || !File.Exists(staged))
                    return UpdateApplyResult.Failure($"暂存文件缺失：{file.Path}。");
                plan.Add((file, target, staged, File.Exists(target)));
            }

            foreach (string relative in entry.Deletions)
            {
                string? target = UpdatePaths.Combine(_installRoot, relative);
                if (target is null) continue;
                if (UpdatePaths.IsProtectedRelativePath(relative, _userDataRoot)) continue;
                deleted.Add((target, File.Exists(target)));
            }

            if (!plan.Any())
                return UpdateApplyResult.Failure("更新计划不包含任何文件。");

            string backupDirectory = string.IsNullOrWhiteSpace(entry.BackupDirectory)
                ? Path.Combine(_installRoot, "Config", "Update", "backup", entry.Version)
                : entry.BackupDirectory;
            Directory.CreateDirectory(backupDirectory);

            entry.Phase = nameof(UpdateJournalPhase.Applying);
            entry.BackupDirectory = backupDirectory;
            entry.Message = "正在替换文件。";
            UpdateJournal.Write(journalPath, entry);

            WriteBackupIndex(backupDirectory, plan, deleted);

            int copied = 0;
            int current = 0;
            foreach (var item in plan)
            {
                // A file that already matches the release is left untouched: the switch
                // stays idempotent and never rewrites a file that is still in use.
                var (alreadyCurrent, _) = await UpdateHashes
                    .VerifyFileAsync(item.Target, item.File.Size, item.File.Hash, cancellationToken)
                    .ConfigureAwait(false);
                if (alreadyCurrent)
                {
                    current++;
                    continue;
                }
                if (item.Existed) BackupFile(item.Target, backupDirectory, item.File.Path);
                CopyFile(item.Staged, item.Target);
                copied++;
            }

            foreach (var item in deleted)
            {
                if (!item.Existed || !File.Exists(item.Target)) continue;
                BackupFile(item.Target, backupDirectory, Path.GetRelativePath(_installRoot, item.Target));
                File.Delete(item.Target);
            }
            int removed = deleted.Count(x => x.Existed);

            foreach (var item in plan)
            {
                var (ok, _) = await UpdateHashes
                    .VerifyFileAsync(item.Target, item.File.Size, item.File.Hash, cancellationToken)
                    .ConfigureAwait(false);
                if (!ok)
                {
                    string message = $"替换后校验失败：{item.File.Path}。";
                    bool restored = Restore(entry, out string restoreMessage);
                    return new UpdateApplyResult(false, restored, message + " " + restoreMessage, copied, removed);
                }
            }

            entry.Phase = nameof(UpdateJournalPhase.Applied);
            entry.Message = $"已替换 {copied} 个文件（{current} 个已是最新），删除 {removed} 个文件。";
            UpdateJournal.Write(journalPath, entry);
            return new UpdateApplyResult(true, false, entry.Message, copied, removed);
        }
        catch (Exception ex)
        {
            Logger.Error($"Update apply failed: {ex.GetType().Name}: {ex.Message}", "Update");
            bool restored = Restore(entry, out string restoreMessage);
            return new UpdateApplyResult(false, restored, $"更新失败：{ex.Message} {restoreMessage}", 0, 0);
        }
    }

    /// <summary>Puts the backed up files back and removes files that did not exist before.</summary>
    public bool Restore(UpdateJournalEntry entry, out string message)
    {
        try
        {
            string index = UpdateBackupIndex.PathFor(entry.BackupDirectory);
            if (!File.Exists(index))
            {
                entry.Phase = nameof(UpdateJournalPhase.Failed);
                entry.Message = "没有可用的备份索引，保留当前文件。";
                UpdateJournal.Write(UpdateJournal.PathFor(_installRoot), entry);
                message = entry.Message;
                return false;
            }

            var recorded = JsonConvert.DeserializeObject<UpdateBackupIndex>(File.ReadAllText(index))
                           ?? new UpdateBackupIndex();
            int restored = 0;
            foreach (var item in recorded.Files)
            {
                string? target = UpdatePaths.Combine(_installRoot, item.Path);
                if (target is null) continue;
                if (item.Existed)
                {
                    string backup = Path.Combine(entry.BackupDirectory, item.Path);
                    if (File.Exists(backup))
                    {
                        CopyFile(backup, target);
                        restored++;
                    }
                }
                else if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }

            entry.Phase = nameof(UpdateJournalPhase.RolledBack);
            entry.Message = $"已回滚 {restored} 个文件，仍可运行原版本。";
            UpdateJournal.Write(UpdateJournal.PathFor(_installRoot), entry);
            message = entry.Message;
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"Update rollback failed: {ex.GetType().Name}: {ex.Message}", "Update");
            message = $"回滚未完成（{ex.Message}），原文件仍保留在备份目录。";
            return false;
        }
    }

    private void WriteBackupIndex(
        string backupDirectory,
        IReadOnlyList<(UpdatePlanFileEntry File, string Target, string Staged, bool Existed)> plan,
        IReadOnlyList<(string Target, bool Existed)> deleted)
    {
        var index = new UpdateBackupIndex();
        foreach (var item in plan) index.Files.Add(new UpdateBackupIndex.Item { Path = item.File.Path, Existed = item.Existed });
        foreach (var item in deleted)
        {
            string relative = Path.GetRelativePath(_installRoot, item.Target);
            if (index.Files.Any(x => string.Equals(x.Path, relative, StringComparison.OrdinalIgnoreCase))) continue;
            index.Files.Add(new UpdateBackupIndex.Item { Path = relative, Existed = item.Existed });
        }
        File.WriteAllText(UpdateBackupIndex.PathFor(backupDirectory), JsonConvert.SerializeObject(index, Formatting.Indented));
    }

    private static void BackupFile(string target, string backupDirectory, string relativePath)
    {
        string? destination = UpdatePaths.Combine(backupDirectory, relativePath);
        if (destination is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(target, destination, true);
    }

    private static void CopyFile(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, true);
    }
}

public sealed record UpdateRecoveryReport(
    bool Handled,
    string Phase,
    string Message,
    bool RolledBack = false)
{
    public static readonly UpdateRecoveryReport None = new(false, "", "");
}

/// <summary>
/// Runs on every start. A journal left in <see cref="UpdateJournalPhase.Applying"/>
/// means the last switch was interrupted: the installation is verified first, and
/// only when it is inconsistent is the backup restored.
/// </summary>
public sealed class UpdateRecoveryService
{
    private readonly string _installRoot;
    private readonly string _userDataRoot;

    public UpdateRecoveryService(string installRoot, string userDataRoot)
    {
        _installRoot = Path.GetFullPath(installRoot);
        _userDataRoot = userDataRoot ?? "";
    }

    /// <summary>Recovery for the running installation; safe to call on every start.</summary>
    public static UpdateRecoveryReport RecoverDefault()
    {
        try
        {
            var service = new UpdateRecoveryService(AppContext.BaseDirectory, Shell.UserDataLocation.Resolve());
            return service.RecoverAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Update recovery skipped: {ex.GetType().Name}", "Update");
            return UpdateRecoveryReport.None;
        }
    }

    public async Task<UpdateRecoveryReport> RecoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string journalPath = UpdateJournal.PathFor(_installRoot);
        if (!File.Exists(journalPath)) return UpdateRecoveryReport.None;
        FileStream lease;
        try
        {
            lease = new FileStream(Path.Combine(Path.GetDirectoryName(journalPath)!, "prepare.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return new UpdateRecoveryReport(false, "Busy", "更新任务正在运行，暂不执行恢复清理。");
        }
        using (lease) return await RecoverCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<UpdateRecoveryReport> RecoverCoreAsync(CancellationToken cancellationToken)
    {
        string journalPath = UpdateJournal.PathFor(_installRoot);
        var entry = UpdateJournal.Read(journalPath);
        if (entry is null) return UpdateRecoveryReport.None;

        switch (entry.Phase)
        {
            case nameof(UpdateJournalPhase.Applied):
            case nameof(UpdateJournalPhase.RolledBack):
                Cleanup(entry);
                UpdateJournal.Clear(journalPath);
                return new UpdateRecoveryReport(true, entry.Phase,
                    entry.Phase == nameof(UpdateJournalPhase.Applied)
                        ? $"上次更新（{entry.Version}）已完成。"
                        : $"上次更新（{entry.Version}）已回滚，仍是可运行版本。",
                    entry.Phase == nameof(UpdateJournalPhase.RolledBack));

            case nameof(UpdateJournalPhase.Prepared):
                // Staging finished but the switch never started: the installation was
                // not touched at all, so the staging copy is simply discarded.
                Cleanup(entry);
                UpdateJournal.Clear(journalPath);
                return new UpdateRecoveryReport(true, entry.Phase,
                    "上次更新只完成了暂存，安装目录未改动，已清理暂存文件。");

            case nameof(UpdateJournalPhase.Applying):
            {
                bool consistent = await IsInstalledStateConsistentAsync(entry, cancellationToken).ConfigureAwait(false);
                if (consistent)
                {
                    UpdateJournal.Clear(journalPath);
                    Cleanup(entry);
                    return new UpdateRecoveryReport(true, nameof(UpdateJournalPhase.Applied),
                        "中断的更新在重启后确认已完成。");
                }

                var applier = new UpdateApplier(_installRoot, _userDataRoot);
                bool restored = applier.Restore(entry, out string message);
                return new UpdateRecoveryReport(true, nameof(UpdateJournalPhase.RolledBack), message, restored);
            }

            default:
                UpdateJournal.Clear(journalPath);
                return new UpdateRecoveryReport(true, entry.Phase, "上次更新未开始，已清理记录。");
        }
    }

    /// <summary>True when every planned file is present in the installation exactly as
    /// the release describes it; deleted files must be gone.</summary>
    public async Task<bool> IsInstalledStateConsistentAsync(UpdateJournalEntry entry, CancellationToken cancellationToken = default)
    {
        foreach (var file in entry.Files)
        {
            string? target = UpdatePaths.Combine(_installRoot, file.Path);
            if (target is null) return false;
            var (ok, _) = await UpdateHashes.VerifyFileAsync(target, file.Size, file.Hash, cancellationToken).ConfigureAwait(false);
            if (!ok) return false;
        }
        foreach (string relative in entry.Deletions)
        {
            if (UpdatePaths.IsProtectedRelativePath(relative, _userDataRoot)) continue;
            string? target = UpdatePaths.Combine(_installRoot, relative);
            if (target is not null && File.Exists(target)) return false;
        }
        return true;
    }

    private static void Cleanup(UpdateJournalEntry entry)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(entry.StagingDirectory) && Directory.Exists(entry.StagingDirectory))
                Directory.Delete(entry.StagingDirectory, true);
        }
        catch (Exception ex)
        {
            Logger.Debug($"Staging cleanup skipped: {ex.GetType().Name}", "Update");
        }
    }
}
