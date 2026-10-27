using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

public sealed record LibraryMigrationResult(
    int PreviousVersion,
    int CurrentVersion,
    bool Migrated,
    IReadOnlyList<string> PreservedFiles);

public sealed record LibraryBackupFile(string RelativePath, long Length, string Sha256);

public sealed record LibraryBackupManifest(
    int SchemaVersion,
    DateTimeOffset CreatedAt,
    IReadOnlyList<LibraryBackupFile> Files);

public sealed record LibraryBackupResult(string Path, int FileCount, long Bytes);

/// <summary>
/// Owns the small version marker and the backup/restore transaction for the
/// launcher library.  The gacha and playtime formats remain independently
/// readable; this service only adds a versioned envelope around the local
/// files, so a migration never rewrites an original record speculatively.
/// </summary>
public sealed class LibraryDataMaintenance
{
    public const int CurrentSchemaVersion = 1;
    private const string ManifestName = "library-manifest.json";
    private const string BackupManifestName = "backup-manifest.json";
    private readonly string _root;
    private readonly object _gate = new();

    public LibraryDataMaintenance(string? root = null)
    {
        _root = Path.GetFullPath(root ?? AtomicJsonFile.Root);
    }

    public string Root => _root;
    public string ManifestPath => Path.Combine(_root, ManifestName);

    public LibraryMigrationResult EnsureMigrated()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_root);
            int previous = 0;
            if (File.Exists(ManifestPath))
            {
                previous = ReadVersion(ManifestPath);
                if (previous > CurrentSchemaVersion)
                    throw new InvalidDataException($"Library data version {previous} is newer than this launcher.");
            }

            var files = EnumerateDataFiles().OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

            // A migration is deliberately metadata-only.  Existing gacha and
            // playtime files are validated when they are consumed and are kept
            // byte-for-byte until a successful business operation replaces them.
            if (!File.Exists(ManifestPath) || previous < CurrentSchemaVersion)
            {
                WriteManifest(CurrentSchemaVersion, files);
                return new LibraryMigrationResult(previous, CurrentSchemaVersion, true, files);
            }

            return new LibraryMigrationResult(previous, previous, false, files);
        }
    }

    public LibraryBackupResult CreateBackup(string destination)
    {
        lock (_gate)
        {
            EnsureReady();
            string target = Path.GetFullPath(destination);
            if (IsSameOrChild(_root, target))
                throw new InvalidOperationException("A library backup must be outside the live library directory.");
            if (Directory.Exists(target) || File.Exists(target))
                throw new IOException("The backup destination already exists.");

            string? parent = Path.GetDirectoryName(target);
            if (string.IsNullOrWhiteSpace(parent)) throw new IOException("The backup destination has no parent directory.");
            Directory.CreateDirectory(parent);
            string staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var entries = new List<LibraryBackupFile>();
            long bytes = 0;
            try
            {
                Directory.CreateDirectory(staging);
                foreach (string relative in EnumerateDataFiles())
                {
                    string source = Path.Combine(_root, relative);
                    string copy = Path.Combine(staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(source, copy, false);
                    var info = new FileInfo(source);
                    string hash = ComputeSha256(source);
                    entries.Add(new LibraryBackupFile(relative, info.Length, hash));
                    bytes += info.Length;
                }

                var manifest = new LibraryBackupManifest(CurrentSchemaVersion, DateTimeOffset.UtcNow, entries);
                File.WriteAllText(Path.Combine(staging, BackupManifestName), JsonConvert.SerializeObject(manifest, Formatting.Indented));
                Directory.Move(staging, target);
                return new LibraryBackupResult(target, entries.Count, bytes);
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }
    }

    public void Restore(string backupDirectory)
    {
        lock (_gate)
        {
            EnsureReady();
            string source = Path.GetFullPath(backupDirectory);
            var manifest = ReadBackupManifest(source);
            string staging = Path.Combine(Path.GetDirectoryName(_root)!, ".library-restore-" + Guid.NewGuid().ToString("N"));
            string rollback = Path.Combine(Path.GetDirectoryName(_root)!, ".library-rollback-" + Guid.NewGuid().ToString("N"));
            var expected = manifest.Files.ToDictionary(x => NormalizeRelative(x.RelativePath), StringComparer.OrdinalIgnoreCase);
            try
            {
                Directory.CreateDirectory(staging);
                foreach (var item in expected.Values)
                {
                    string relative = NormalizeRelative(item.RelativePath);
                    string from = Path.Combine(source, relative);
                    if (!File.Exists(from)) throw new InvalidDataException($"Backup file is missing: {relative}");
                    var info = new FileInfo(from);
                    if (info.Length != item.Length || !string.Equals(ComputeSha256(from), item.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Backup file checksum mismatch: {relative}");
                    string staged = Path.Combine(staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                    File.Copy(from, staged, false);
                }

                // Copy the live tree to a rollback area before touching it.
                Directory.CreateDirectory(rollback);
                foreach (string relative in EnumerateDataFiles())
                {
                    string live = Path.Combine(_root, relative);
                    string copy = Path.Combine(rollback, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(live, copy, false);
                }

                var liveFiles = EnumerateDataFiles().ToList();
                foreach (string relative in expected.Keys)
                {
                    string target = Path.Combine(_root, relative);
                    string staged = Path.Combine(staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(staged, target, true);
                }
                foreach (string relative in liveFiles.Where(x => !expected.ContainsKey(x)))
                    File.Delete(Path.Combine(_root, relative));
            }
            catch
            {
                if (Directory.Exists(rollback))
                {
                    foreach (string relative in EnumerateDataFiles().ToList())
                    {
                        try { File.Delete(Path.Combine(_root, relative)); } catch { }
                    }
                    foreach (string relative in Directory.EnumerateFiles(rollback, "*", SearchOption.AllDirectories)
                                 .Select(x => Path.GetRelativePath(rollback, x)))
                    {
                        string target = Path.Combine(_root, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(Path.Combine(rollback, relative), target, true);
                    }
                }
                throw;
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                if (Directory.Exists(rollback)) Directory.Delete(rollback, true);
            }
        }
    }

    private void EnsureReady() => _ = EnsureMigrated();

    private int ReadVersion(string path)
    {
        var root = JObject.Parse(File.ReadAllText(path));
        return root["schema_version"]?.Value<int>() ?? root["schemaVersion"]?.Value<int>() ?? 0;
    }

    private void WriteManifest(int version, IReadOnlyList<string> files)
    {
        var manifest = new JObject
        {
            ["schema_version"] = version,
            ["updated_at"] = DateTimeOffset.UtcNow,
            ["files"] = new JArray(files),
        };
        AtomicJsonFile.Write(ManifestPath, manifest);
    }

    private LibraryBackupManifest ReadBackupManifest(string source)
    {
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("Backup directory does not exist.");
        string path = Path.Combine(source, BackupManifestName);
        if (!File.Exists(path)) throw new InvalidDataException("Backup manifest is missing.");
        var manifest = JsonConvert.DeserializeObject<LibraryBackupManifest>(File.ReadAllText(path));
        if (manifest is null || manifest.SchemaVersion != CurrentSchemaVersion || manifest.Files is null)
            throw new InvalidDataException("Backup manifest version is not supported.");
        return manifest;
    }

    private IEnumerable<string> EnumerateDataFiles()
    {
        if (!Directory.Exists(_root)) yield break;
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            string relative = NormalizeRelative(Path.GetRelativePath(_root, file));
            if (relative.Equals(BackupManifestName, StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) continue;
            yield return relative;
        }
    }

    private static string NormalizeRelative(string path)
    {
        string normalized = path.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(normalized) || normalized == "." || normalized.StartsWith("../", StringComparison.Ordinal) ||
            normalized.Contains("/../", StringComparison.Ordinal) || Path.IsPathRooted(normalized))
            throw new InvalidDataException("Invalid library relative path.");
        return normalized;
    }

    private static bool IsSameOrChild(string root, string path)
    {
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
