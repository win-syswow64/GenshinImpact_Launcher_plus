using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GenShin_Launcher_Plus.Service;

internal static class ArchiveInstallService
{
    public static async Task ExtractAsync(IEnumerable<string> packages, string root, CancellationToken ct)
    {
        var groups = packages.GroupBy(path => Regex.Replace(path, @"(?i)(\.zip)\.\d+$", "$1"));
        foreach (var group in groups)
        {
            using var input = new SegmentedReadStream(group.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray());
            using var archive = new ZipArchive(input, ZipArchiveMode.Read);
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
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(destination); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".extract";
                try
                {
                    await using (var output = File.Create(temporary))
                    await using (var source = entry.Open())
                    {
                        await source.CopyToAsync(output, ct);
                        if (output.Length != entry.Length) throw new InvalidDataException("Incomplete archive entry.");
                    }
                    File.Move(temporary, destination, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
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
