using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Google.Protobuf;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Models.Sophon;

internal static class InstallProtocolTests
{
    public static void Run(Action<string, bool> check)
    {
        byte[] Message(Action<CodedOutputStream> write)
        {
            using var memory = new MemoryStream();
            using (var writer = new CodedOutputStream(memory, true)) { write(writer); writer.Flush(); }
            return memory.ToArray();
        }
        void Text(CodedOutputStream writer, int field, string value) { writer.WriteTag(field, WireFormat.WireType.LengthDelimited); writer.WriteString(value); }
        void Number(CodedOutputStream writer, int field, long value) { writer.WriteTag(field, WireFormat.WireType.Varint); writer.WriteInt64(value); }
        void Nested(CodedOutputStream writer, int field, byte[] value) { writer.WriteTag(field, WireFormat.WireType.LengthDelimited); writer.WriteBytes(ByteString.CopyFrom(value)); }
        var patch = Message(w =>
        {
            Text(w, 1, "container"); Number(w, 4, 100); Text(w, 5, new string('a', 32));
            Number(w, 6, 17); Number(w, 7, 30); Text(w, 8, "old.bin");
            Number(w, 9, 1024); Text(w, 10, new string('b', 32)); Text(w, 99, "future field");
        });
        var version = Message(w => { Text(w, 1, "1.0.0"); Nested(w, 2, patch); });
        var target = Message(w => { Text(w, 1, "new.bin"); Number(w, 2, 2048); Text(w, 3, new string('c', 32)); Nested(w, 4, version); });
        var delete = Message(w => { Text(w, 1, "obsolete.bin"); Number(w, 2, 12); Text(w, 3, new string('d', 32)); });
        var collection = Message(w => Nested(w, 1, delete));
        var deleteTag = Message(w => { Text(w, 1, "1.0.0"); Nested(w, 2, collection); });
        var manifest = PatchManifest.Parse(Message(w => { Nested(w, 1, target); Nested(w, 2, deleteTag); Number(w, 3, 1); }));
        check("Patch protobuf reads target and source version", manifest.Files.Single().Name == "new.bin" && manifest.Files[0].Patches.ContainsKey("1.0.0"));
        var resource = manifest.Files[0].Patches["1.0.0"];
        check("Patch protobuf preserves container offsets", resource.Offset == 17 && resource.Length == 30 && resource.Size == 100);
        check("Patch protobuf preserves original checksums", resource.OriginalName == "old.bin" && resource.OriginalSize == 1024 && resource.OriginalMD5 == new string('b', 32));
        check("Patch protobuf reads version-specific deletes", manifest.Deletes["1.0.0"].Single().Name == "obsolete.bin");
        var plugins = JsonSerializer.Deserialize<GamePluginRelease>(
            """{"game":{"id":"a"},"plugins":[{"plugin_id":"p","release_id":"r","version":"1","plugin_pkg":{"url":"https://example.com/p.zip","md5":"abcd","size":"12","decompressed_size":"30","command":"setup","validation":"check"}}]}""")!;
        check("Plugin API parses metadata and numeric strings", plugins.Plugins[0].Package?.Size == 12 && plugins.Plugins[0].Package?.Validation == "check");
        var files = JsonSerializer.Deserialize<DeprecatedFileConfig>(
            """{"game":{"id":"a"},"deprecated_files":[{"name":"old.bin"}]}""")!;
        check("Deprecated API parses file list", files.Files.Single().Name == "old.bin");
    }
}
