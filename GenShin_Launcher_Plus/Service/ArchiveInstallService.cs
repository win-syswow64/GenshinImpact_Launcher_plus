using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.ThirdParty.SnapHPatch;
using GenShin_Launcher_Plus.Service.Runtime;
using SharpCompress.Archives;

namespace GenShin_Launcher_Plus.Service;

internal static class ArchiveInstallService
{
    public static async Task ExtractAsync(IEnumerable<string> packages, string root, CancellationToken ct, bool applyDiff = true)
    {
        var groups = packages.GroupBy(path => Regex.Replace(path, @"(?i)(\.zip|\.7z)\.\d+$", "$1"));
        foreach (var group in groups)
        {
            await ResourceWork.WaitAsync(ct).ConfigureAwait(false);
            var ordered = group.OrderBy(GetSegmentNumber).ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            var first = ordered[0];
            if (IsTarPackage(first))
            {
                await ExtractTarAsync(first, root, ct);
                continue;
            }
            if (IsSevenZipPackage(first))
            {
                await ExtractSevenZipAsync(ordered, root, ct);
                continue;
            }
            using var input = new SegmentedReadStream(ordered);
            using var gatedInput = new ResourceWorkStream(input, ct);
            using var archive = new ZipArchive(gatedInput, ZipArchiveMode.Read);
            // Validate every destination before changing any file in this archive.
            var entries = archive.Entries.Select(entry =>
            {
                var destination = HoYoPlayApiService.ResolveSafeChildPath(root, entry.FullName);
                if (destination == null || !CrossServerReuseService.IsSafePath(root, destination) ||
                    ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidDataException($"Unsafe archive path: {entry.FullName}");
                return (entry, destination);
            }).ToList();
            foreach (var (entry, destination) in entries)
            {
                await ResourceWork.WaitAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(destination); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".extract";
                try
                {
                    await using (var output = File.Create(temporary))
                    await using (var source = entry.Open())
                    {
                        await ResourceWork.CopyAsync(source, output, ct).ConfigureAwait(false);
                        if (output.Length != entry.Length) throw new InvalidDataException("Incomplete archive entry.");
                    }
                    File.Move(temporary, destination, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
        if (applyDiff) await ApplyCompressedPackageDiffFilesAsync(root, ct).ConfigureAwait(false);
    }

    private static bool IsSevenZipPackage(string path)
        => Path.GetExtension(path).Equals(".7z", StringComparison.OrdinalIgnoreCase)
           || Regex.IsMatch(path, @"(?i)\.7z\.\d+$");

    private static int GetSegmentNumber(string path)
    {
        var match = Regex.Match(path, @"(?i)\.(?:zip|7z)\.(\d+)$");
        return match.Success && int.TryParse(match.Groups[1].Value, out var number) ? number : 0;
    }

    private static async Task ExtractSevenZipAsync(string[] packages, string root, CancellationToken ct)
    {
        using var input = new SegmentedReadStream(packages);
        using var gatedInput = new ResourceWorkStream(input, ct);
        using var archive = ArchiveFactory.OpenArchive(gatedInput);
        var entries = archive.Entries.ToList();
        var destinations = entries.Select(entry =>
        {
            var destination = HoYoPlayApiService.ResolveSafeChildPath(root, entry.Key);
            if (destination == null || !CrossServerReuseService.IsSafePath(root, destination))
                throw new InvalidDataException($"Unsafe 7z archive path: {entry.Key}");
            return (entry, destination);
        }).ToList();

        foreach (var (entry, destination) in destinations)
        {
            await ResourceWork.WaitAsync(ct).ConfigureAwait(false);
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".extract";
            try
            {
                await using (var output = File.Create(temporary))
                await using (var source = entry.OpenEntryStream())
                {
                    await ResourceWork.CopyAsync(source, output, ct).ConfigureAwait(false);
                    await output.FlushAsync(ct);
                }
                File.Move(temporary, destination, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static bool IsTarPackage(string path)
        => path.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);

    private static async Task ExtractTarAsync(string package, string root, CancellationToken ct)
    {
        await using var file = File.OpenRead(package);
        await using Stream input = package.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(file, CompressionMode.Decompress)
            : file;
        using var gatedInput = new ResourceWorkStream(input, ct);
        using var reader = new TarReader(gatedInput, leaveOpen: true);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) is not null)
        {
            await ResourceWork.WaitAsync(ct).ConfigureAwait(false);
            var destination = HoYoPlayApiService.ResolveSafeChildPath(root, entry.Name);
            if (destination == null || !CrossServerReuseService.IsSafePath(root, destination)
                || entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                throw new InvalidDataException($"Unsafe tar path: {entry.Name}");
            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(destination);
                continue;
            }
            if (entry.EntryType != TarEntryType.RegularFile)
                throw new InvalidDataException($"Unsupported tar entry: {entry.Name}");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".extract";
            try
            {
                await using (var output = File.Create(temporary))
                {
                    if (entry.DataStream != null)
                        await ResourceWork.CopyAsync(entry.DataStream, output, ct).ConfigureAwait(false);
                    await output.FlushAsync(ct);
                    output.Flush(true);
                }
                File.Move(temporary, destination, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static async Task ApplyCompressedPackageDiffFilesAsync(string root, CancellationToken ct)
    {
        var mapPath = Path.Combine(root, "hdiffmap.json");
        if (File.Exists(mapPath))
        {
            var map = JsonSerializer.Deserialize<DiffMap>(await File.ReadAllTextAsync(mapPath, ct), JsonOptions);
            if (map?.DiffMapItems is not { Count: > 0 })
                throw new InvalidDataException("hdiffmap.json 不包含有效的 diff_map。");
            foreach (var item in map.DiffMapItems)
            {
                ValidateDiffMapItem(item);
                await ApplyDiffAsync(root, item, ct);
            }
            File.Delete(mapPath);
        }

        var filesPath = Path.Combine(root, "hdifffiles.txt");
        if (File.Exists(filesPath))
        {
            foreach (var line in await File.ReadAllLinesAsync(filesPath, ct))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var item = JsonSerializer.Deserialize<HDiffFile>(line, JsonOptions);
                if (item == null || string.IsNullOrWhiteSpace(item.RemoteName))
                    throw new InvalidDataException("hdifffiles.txt 包含无效条目。");
                await ApplyDiffAsync(root, new DiffMapItem
                {
                    SourceFileName = item.RemoteName,
                    TargetFileName = item.RemoteName,
                    PatchFileName = item.RemoteName + ".hdiff",
                }, ct);
            }
            File.Delete(filesPath);
        }

        var deletePath = Path.Combine(root, "deletefiles.txt");
        if (File.Exists(deletePath))
        {
            foreach (var line in await File.ReadAllLinesAsync(deletePath, ct))
            {
                var path = HoYoPlayApiService.ResolveSafeChildPath(root, line.Trim());
                if (path == null) throw new InvalidDataException($"deletefiles.txt 包含越界路径：{line}");
                if (File.Exists(path)) File.Delete(path);
            }
            File.Delete(deletePath);
        }
    }

    private static void ValidateDiffMapItem(DiffMapItem item)
    {
        if (string.IsNullOrWhiteSpace(item.SourceFileName) ||
            string.IsNullOrWhiteSpace(item.TargetFileName) ||
            string.IsNullOrWhiteSpace(item.PatchFileName))
            throw new InvalidDataException("hdiffmap.json 包含不完整的文件映射。");
        if (item.SourceFileSize is < 0 || item.TargetFileSize is < 0 || item.PatchFileSize is < 0)
            throw new InvalidDataException("hdiffmap.json 包含负的文件大小。");
        if (item.SourceFileMd5 is not null && !string.IsNullOrWhiteSpace(item.SourceFileMd5) &&
            !FileHashing.IsMd5(item.SourceFileMd5))
            throw new InvalidDataException("hdiffmap.json 包含无效的源文件 MD5。");
        if (item.TargetFileMd5 is not null && !string.IsNullOrWhiteSpace(item.TargetFileMd5) &&
            !FileHashing.IsMd5(item.TargetFileMd5))
            throw new InvalidDataException("hdiffmap.json 包含无效的目标文件 MD5。");
        if (item.PatchFileMd5 is not null && !string.IsNullOrWhiteSpace(item.PatchFileMd5) &&
            !FileHashing.IsMd5(item.PatchFileMd5))
            throw new InvalidDataException("hdiffmap.json 包含无效的补丁 MD5。");
    }

    private static async Task ApplyDiffAsync(string root, DiffMapItem item, CancellationToken ct)
    {
        var source = HoYoPlayApiService.ResolveSafeChildPath(root, item.SourceFileName);
        var target = HoYoPlayApiService.ResolveSafeChildPath(root, item.TargetFileName);
        var patch = HoYoPlayApiService.ResolveSafeChildPath(root, item.PatchFileName);
        if (source == null || target == null || patch == null ||
            !CrossServerReuseService.IsSafePath(root, source) || !CrossServerReuseService.IsSafePath(root, target) ||
            !CrossServerReuseService.IsSafePath(root, patch))
            throw new InvalidDataException("Compressed package diff path is invalid.");
        if (item.TargetFileSize is long size && FileHashing.IsMd5(item.TargetFileMd5)
            && await FileHashing.MatchesAsync(target, size, item.TargetFileMd5, ct).ConfigureAwait(false))
            return;
        if (!File.Exists(source) || !File.Exists(patch))
            throw new FileNotFoundException($"Compressed package diff input is missing: {item.SourceFileName}");
        if (item.SourceFileSize.HasValue &&
            !await FileHashing.MatchesAsync(source, item.SourceFileSize.Value, item.SourceFileMd5, ct))
            throw new InvalidDataException($"Compressed package diff source validation failed: {item.SourceFileName}");
        if (item.PatchFileSize.HasValue &&
            !await FileHashing.MatchesAsync(patch, item.PatchFileSize.Value, item.PatchFileMd5, ct))
            throw new InvalidDataException($"Compressed package diff patch validation failed: {item.PatchFileName}");

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".patch";
        try
        {
            using (var sourceStream = File.OpenRead(source))
            using (var patchStream = File.OpenRead(patch))
            using (var targetStream = File.Create(temporary))
            {
                using var gatedSource = new ResourceWorkStream(sourceStream, ct);
                using var gatedPatch = new ResourceWorkStream(patchStream, ct);
                using var gatedTarget = new ResourceWorkStream(targetStream, ct);
                bool patched = await Task.Run(() => HPatch.PatchZstandard(gatedSource, gatedPatch, gatedTarget, item.TargetFileSize), ct)
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!patched)
                    throw new InvalidDataException($"Failed to apply compressed package diff: {item.TargetFileName}");
                targetStream.Flush(true);
            }
            if (item.TargetFileSize.HasValue &&
                !await FileHashing.MatchesAsync(temporary, item.TargetFileSize.Value, item.TargetFileMd5, ct))
                throw new InvalidDataException($"Compressed package diff target validation failed: {item.TargetFileName}");
            File.Move(temporary, target, true);
            if (!string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) TryDelete(source);
            TryDelete(patch);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private sealed class DiffMap
    {
        [JsonPropertyName("diff_map")]
        public List<DiffMapItem> DiffMapItems { get; set; } = new();
    }

    private sealed class DiffMapItem
    {
        [JsonPropertyName("source_file_name")]
        public string SourceFileName { get; set; } = "";
        [JsonPropertyName("source_file_md5")]
        public string? SourceFileMd5 { get; set; }
        [JsonPropertyName("source_file_size")]
        public long? SourceFileSize { get; set; }
        [JsonPropertyName("target_file_name")]
        public string TargetFileName { get; set; } = "";
        [JsonPropertyName("target_file_md5")]
        public string? TargetFileMd5 { get; set; }
        [JsonPropertyName("target_file_size")]
        public long? TargetFileSize { get; set; }
        [JsonPropertyName("patch_file_name")]
        public string PatchFileName { get; set; } = "";
        [JsonPropertyName("patch_file_md5")]
        public string? PatchFileMd5 { get; set; }
        [JsonPropertyName("patch_file_size")]
        public long? PatchFileSize { get; set; }
    }

    private sealed class HDiffFile
    {
        [JsonPropertyName("remoteName")]
        public string RemoteName { get; set; } = "";
    }

    // ZIP.001/002 packages are slices of one seekable ZIP, not independent ZIPs.
    private sealed class SegmentedReadStream : Stream
    {
        private readonly FileStream[] _files;
        private readonly long[] _starts;
        private long _position;
        public SegmentedReadStream(string[] paths)
        {
            var files = new List<FileStream>();
            try
            {
                foreach (var path in paths) files.Add(File.OpenRead(path));
                _files = files.ToArray();
                _starts = new long[_files.Length + 1];
                for (int i = 0; i < _files.Length; i++) _starts[i + 1] = checked(_starts[i] + _files[i].Length);
            }
            catch { foreach (var file in files) file.Dispose(); throw; }
        }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _starts[^1];
        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int total = 0;
            while (buffer.Length > 0 && _position < Length)
            {
                int index = Array.BinarySearch(_starts, _position);
                if (index < 0) index = ~index - 1;
                var file = _files[index];
                file.Position = _position - _starts[index];
                var read = file.Read(buffer[..(int)Math.Min(buffer.Length, file.Length - file.Position)]);
                if (read == 0) throw new EndOfStreamException();
                total += read; _position += read; buffer = buffer[read..];
            }
            return total;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            var next = checked(origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, SeekOrigin.End => Length + offset, _ => throw new ArgumentOutOfRangeException(nameof(origin)) });
            if (next < 0 || next > Length) throw new IOException("Invalid archive seek.");
            return _position = next;
        }
        protected override void Dispose(bool disposing) { if (disposing) foreach (var file in _files) file.Dispose(); base.Dispose(disposing); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
