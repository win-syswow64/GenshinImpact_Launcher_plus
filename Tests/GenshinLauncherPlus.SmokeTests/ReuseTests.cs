using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Models.Sophon;
using GenShin_Launcher_Plus.Service;
using Microsoft.Win32.SafeHandles;

internal static class ReuseTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "glp-reuse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cn = Path.Combine(root, "cn");
            var global = Path.Combine(root, "global");
            var bilibili = Path.Combine(root, "bilibili");
            Directory.CreateDirectory(cn); Directory.CreateDirectory(global); Directory.CreateDirectory(bilibili);
            var bytes = new byte[] { 1, 2, 3, 4, 5 };
            var hash = Convert.ToHexString(MD5.HashData(bytes));
            var source = Path.Combine(cn, "renamed-new-resource.bin");
            await File.WriteAllBytesAsync(source, bytes);
            var oldSource = Path.Combine(bilibili, "resource.bin");
            await File.WriteAllBytesAsync(oldSource, new byte[] { 9, 9, 9, 9, 9 });
            var target = new ChunkDownloadFile
            {
                RelativePath = "resource.bin", FullPath = Path.Combine(global, "resource.bin"),
                Size = bytes.Length, MD5 = hash,
                Chunks = { new ChunkInfo { CompressedSize = 100 } },
            };
            check("Fixture establishes original hard link", CreateHardLink(target.FullPath, oldSource, IntPtr.Zero));
            var plan = new ChunkDownloadPlan { InstallPath = global, Files = new() { target } };
            var result = await CrossServerReuseService.ReuseAsync(plan, new[] { bilibili, cn }, null, CancellationToken.None);
            check("Update searches beyond mismatching first server", result.LinkedFiles == 1);
            check("Update skips network bytes for reused file", result.SavedDownloadBytes == 100 && target.IsFinished);
            check("Reused target has same physical file identity", Identity(target.FullPath) == Identity(source));
            check("Replacing old link leaves third server unchanged", File.ReadAllBytes(oldSource).All(value => value == 9));
            check("New content matches target manifest", File.ReadAllBytes(target.FullPath).SequenceEqual(bytes));

            var completed = new ChunkDownloadFile { RelativePath = "copy.bin", FullPath = Path.Combine(global, "copy.bin"), Size = bytes.Length, MD5 = hash, IsFinished = true };
            await File.WriteAllBytesAsync(completed.FullPath, bytes);
            check("Equal copies initially have distinct file identities", Identity(completed.FullPath) != Identity(source));
            plan.Files = new() { completed };
            result = await CrossServerReuseService.ReuseAsync(plan, new[] { cn }, null, CancellationToken.None);
            check("Already downloaded copies are relinked", Identity(completed.FullPath) == Identity(source) && result.SavedDownloadBytes == 0);

            var missingHash = new ChunkDownloadFile { RelativePath = "unknown.bin", FullPath = Path.Combine(global, "unknown.bin"), Size = bytes.Length, MD5 = "" };
            plan.Files = new() { missingHash };
            result = await CrossServerReuseService.ReuseAsync(plan, new[] { cn }, null, CancellationToken.None);
            check("Missing MD5 cannot authorize reuse", result.LinkedFiles == 0 && !missingHash.IsFinished && !File.Exists(missingHash.FullPath));
            var invalid = new ChunkDownloadFile { RelativePath = "wrong.bin", FullPath = Path.Combine(global, "wrong.bin"), Size = bytes.Length, MD5 = new string('0', 32) };
            plan.Files = new() { invalid };
            result = await CrossServerReuseService.ReuseAsync(plan, new[] { cn }, null, CancellationToken.None);
            check("Same size with different checksum falls back to download", !invalid.IsFinished && result.LinkedFiles == 0);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            try { await CrossServerReuseService.ReuseAsync(plan, new[] { cn }, null, cancellation.Token); check("Reuse cancellation propagates", false); }
            catch (OperationCanceledException) { check("Reuse cancellation propagates", true); }

            var obsolete = Path.Combine(global, "obsolete.bin");
            check("Cleanup fixture links source", CreateHardLink(obsolete, source, IntPtr.Zero));
            File.WriteAllText(Path.Combine(global, "config.ini"), "keep=true");
            File.WriteAllText(Path.Combine(root, "outside.bin"), "keep");
            plan.Files = new() { target };
            var removed = await GameResourceCleanup.ApplyAsync(plan, new[]
            {
                new DeprecatedFile { Name = "obsolete.bin" }, new DeprecatedFile { Name = "../outside.bin" },
                new DeprecatedFile { Name = "config.ini" }, new DeprecatedFile { Name = "resource.bin" },
            }, null, CancellationToken.None);
            check("Cleanup deletes only deprecated target entry", removed == 1 && !File.Exists(obsolete) && File.Exists(source));
            check("Cleanup preserves current files and configuration", File.Exists(target.FullPath) && File.Exists(Path.Combine(global, "config.ini")));
            check("Cleanup rejects paths outside game", File.Exists(Path.Combine(root, "outside.bin")));

            var patchTarget = new ChunkDownloadFile { RelativePath = "patch.bin", FullPath = Path.Combine(global, "patch.bin"), Size = bytes.Length, MD5 = hash };
            File.WriteAllBytes(patchTarget.FullPath, new byte[] { 9 });
            var cache = Path.Combine(root, "patch-cache");
            File.WriteAllBytes(cache, bytes);
            var patch = new PatchResource { Id = "fixture", Size = bytes.Length, MD5 = hash, Offset = 0, Length = bytes.Length };
            check("Uncompressed new-file patch applies", await SophonPatchService.ApplyAsync(global, patchTarget, patch, false, cache, CancellationToken.None));
            check("Patch result validated", File.ReadAllBytes(patchTarget.FullPath).SequenceEqual(bytes));
            File.WriteAllBytes(cache, new byte[] { 9, 9, 9, 9, 9 });
            check("Corrupt patch rejected", !await SophonPatchService.ApplyAsync(global, patchTarget, patch, false, cache, CancellationToken.None));
            check("Corrupt patch preserves target", File.ReadAllBytes(patchTarget.FullPath).SequenceEqual(bytes));
            check("Patch offset overflow rejected", !SophonPatchService.ValidPatch(new PatchResource { Size = 10, MD5 = hash, Offset = long.MaxValue, Length = 5 }));
            using var badDiff = new MemoryStream(new byte[] { 0, 1, 2 });
            using var patched = new MemoryStream();
            check("Native patch library loads and rejects malformed patch",
                !GenShin_Launcher_Plus.ThirdParty.SnapHPatch.HPatch.PatchZstandard(null, badDiff, patched, 5));

            // HDIFF13 fixture: one cover reuses all five old bytes; RLE adds
            // six to byte 3. Format: sisong/HDiffPatch, HDiff/diff.cpp.
            var delta = System.Text.Encoding.ASCII.GetBytes("HDIFF13&\0")
                .Concat(new byte[] { 5, 5, 1, 3, 0, 3, 0, 1, 0, 0, 0, 0, 0, 5, 1, 192, 1, 6 }).ToArray();
            var expected = new byte[] { 1, 2, 9, 4, 5 };
            using (var old = new MemoryStream(bytes))
            using (var diff = new MemoryStream(delta))
            using (var output = new MemoryStream())
            {
                check("Native HDIFF13 applies a real delta",
                    GenShin_Launcher_Plus.ThirdParty.SnapHPatch.HPatch.PatchZstandard(old, diff, output, 5));
                check("Native delta output is exact", output.ToArray().SequenceEqual(expected));
            }
            var container = new byte[] { 7, 7, 7 }.Concat(delta).Concat(new byte[] { 8 }).ToArray();
            using (var zstd = new ZstdSharp.Compressor())
            {
                var compressedCover = zstd.Wrap(new byte[] { 0, 0, 5 }).ToArray();
                var compressedDelta = System.Text.Encoding.ASCII.GetBytes("HDIFF13&zstd\0")
                    .Concat(new byte[] { 5, 5, 1, 3, (byte)compressedCover.Length, 3, 0, 1, 0, 0, 0 })
                    .Concat(compressedCover).Concat(new byte[] { 1, 192, 1, 6 }).ToArray();
                using var old = new MemoryStream(bytes);
                using var diff = new MemoryStream(compressedDelta);
                using var output = new MemoryStream();
                check("Native delta supports zstd-compressed sections",
                    GenShin_Launcher_Plus.ThirdParty.SnapHPatch.HPatch.PatchZstandard(old, diff, output, 5) &&
                    output.ToArray().SequenceEqual(expected));
            }
            File.WriteAllBytes(cache, container);
            File.WriteAllBytes(patchTarget.FullPath, bytes);
            var otherLink = Path.Combine(cn, "old-shared-patch.bin");
            check("Delta fixture establishes shared old resource", CreateHardLink(otherLink, patchTarget.FullPath, IntPtr.Zero));
            patchTarget.MD5 = Convert.ToHexString(MD5.HashData(expected));
            var deltaResource = new PatchResource
            {
                Size = container.Length, MD5 = Convert.ToHexString(MD5.HashData(container)),
                Offset = 3, Length = delta.Length, OriginalName = "patch.bin",
                OriginalSize = bytes.Length, OriginalMD5 = hash,
            };
            check("Delta applies a slice from shared container",
                await SophonPatchService.ApplyAsync(global, patchTarget, deltaResource, true, cache, CancellationToken.None));
            check("Delta only replaces target installation", File.ReadAllBytes(patchTarget.FullPath).SequenceEqual(expected) &&
                File.ReadAllBytes(otherLink).SequenceEqual(bytes));

            var scan = new GameScanInfo { Executables = new() { new GameScanExe { MD5 = hash, Version = "1.0.0" } } };
            check("Official executable fingerprint recovers version", GameStateService.GetFingerprintVersion(scan, hash) == new Version("1.0.0"));
            scan.Executables.Add(new GameScanExe { MD5 = hash, Version = "2.0.0" });
            check("Ambiguous fingerprint cannot invent version", GameStateService.GetFingerprintVersion(scan, hash) == null);

            using var zipBytes = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(zipBytes, System.IO.Compression.ZipArchiveMode.Create, true))
            using (var entry = zip.CreateEntry("resource.bin").Open())
                entry.Write(expected);
            var archiveBytes = zipBytes.ToArray();
            var firstPart = Path.Combine(root, "game.zip.001");
            var secondPart = Path.Combine(root, "game.zip.002");
            File.WriteAllBytes(firstPart, archiveBytes[..(archiveBytes.Length / 2)]);
            File.WriteAllBytes(secondPart, archiveBytes[(archiveBytes.Length / 2)..]);
            await ArchiveInstallService.ExtractAsync(new[] { secondPart, firstPart }, global, CancellationToken.None);
            check("Split ZIP installation extracts complete resource", File.ReadAllBytes(target.FullPath).SequenceEqual(expected));
            check("Archive extraction does not truncate another server's hard link", File.ReadAllBytes(source).SequenceEqual(bytes));
            var badZip = Path.Combine(root, "bad.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(badZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                zip.CreateEntry("safe-but-must-not-extract.bin");
                zip.CreateEntry("../escape.bin");
            }
            try { await ArchiveInstallService.ExtractAsync(new[] { badZip }, global, CancellationToken.None); check("Unsafe archive rejected", false); }
            catch (InvalidDataException) { check("Unsafe archive rejected before extraction", !File.Exists(Path.Combine(global, "safe-but-must-not-extract.bin"))); }
        }
        finally
        {
            // This unique fixture root is generated under the test temp directory.
            if (CrossServerReuseService.IsChild(Path.GetTempPath(), root)) Directory.Delete(root, true);
        }
    }

    private static string Identity(string path)
    {
        using var file = File.OpenRead(path);
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var info)) throw new IOException("Cannot query file identity.");
        return $"{info.VolumeSerial}:{info.IndexHigh}:{info.IndexLow}";
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInfoNative
    {
        public uint Attributes; public long Creation; public long Access; public long Write;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string target, string source, IntPtr security);
}
