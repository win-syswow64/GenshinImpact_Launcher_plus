using System.Collections.Generic;
using System.Linq;
using Google.Protobuf;

namespace GenShin_Launcher_Plus.Models.Sophon;

// Field numbers follow Starward.GameInstall/Sophon.proto. Unknown fields
// are skipped, so additive protocol changes do not break older launchers.
internal sealed class PatchManifest
{
    public List<PatchTarget> Files { get; } = new();
    public Dictionary<string, List<PatchTarget>> Deletes { get; } = new();
    public long PatchMode { get; private init; }

    public static PatchManifest Parse(byte[] data)
    {
        var root = new WireMessage(data);
        var result = new PatchManifest { PatchMode = root.Number(3) };
        foreach (var message in root.Messages(1))
        {
            var file = new PatchTarget(message.Text(1), message.Number(2), message.Text(3));
            foreach (var version in message.Messages(4))
            {
                var patch = version.Messages(2).FirstOrDefault();
                if (patch == null) continue;
                file.Patches.TryAdd(version.Text(1), new PatchResource
                {
                    Id = patch.Text(1), Size = patch.Number(4), MD5 = patch.Text(5),
                    Offset = patch.Number(6), Length = patch.Number(7),
                    OriginalName = patch.Text(8), OriginalSize = patch.Number(9), OriginalMD5 = patch.Text(10),
                });
            }
            result.Files.Add(file);
        }
        foreach (var tag in root.Messages(2))
        {
            result.Deletes[tag.Text(1)] = tag.Messages(2).SelectMany(collection => collection.Messages(1))
                .Select(m => new PatchTarget(m.Text(1), m.Number(2), m.Text(3))).ToList();
        }
        return result;
    }

    private sealed class WireMessage
    {
        private readonly Dictionary<int, List<ByteString>> _bytes = new();
        private readonly Dictionary<int, long> _numbers = new();
        public WireMessage(byte[] data)
        {
            using var input = new CodedInputStream(data);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                switch (WireFormat.GetTagWireType(tag))
                {
                    case WireFormat.WireType.Varint: _numbers[field] = input.ReadInt64(); break;
                    case WireFormat.WireType.LengthDelimited:
                        if (!_bytes.TryGetValue(field, out var list)) _bytes[field] = list = new();
                        list.Add(input.ReadBytes());
                        break;
                    default: input.SkipLastField(); break;
                }
            }
        }
        public string Text(int field) => _bytes.TryGetValue(field, out var list) ? list[0].ToStringUtf8() : "";
        public long Number(int field) => _numbers.GetValueOrDefault(field);
        public IEnumerable<WireMessage> Messages(int field) => _bytes.TryGetValue(field, out var list)
            ? list.Select(value => new WireMessage(value.ToByteArray())) : Enumerable.Empty<WireMessage>();
    }
}

internal sealed record PatchTarget(string Name, long Size, string MD5)
{
    public Dictionary<string, PatchResource> Patches { get; } = new();
}

internal sealed class PatchResource
{
    public string Id { get; init; } = "";
    public long Size { get; init; }
    public string MD5 { get; init; } = "";
    public long Offset { get; init; }
    public long Length { get; init; }
    public string OriginalName { get; init; } = "";
    public long OriginalSize { get; init; }
    public string OriginalMD5 { get; init; } = "";
}
