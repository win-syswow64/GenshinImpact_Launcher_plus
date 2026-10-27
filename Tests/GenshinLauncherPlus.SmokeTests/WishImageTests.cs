using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json.Linq;
using SkiaSharp;

internal static class WishImageTests
{
    private sealed class ImageHandler : HttpMessageHandler
    {
        public int Requests;
        public byte[] Bytes = Array.Empty<byte>();
        public bool Offline;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(Offline ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes) });
        }
    }
    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-wish-images-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var bitmap = new SKBitmap(2, 2); bitmap.Erase(SKColors.CornflowerBlue);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var handler = new ImageHandler { Bytes = png.ToArray() };
            using var http = new HttpClient(handler);
            var cache = new WishImageCache(root, http);
            check("Wish image null and invalid URLs do not request or convert images", await cache.GetAsync(null) == null && await cache.GetAsync("") == null && await cache.GetAsync("invalid") == null && handler.Requests == 0);
            var images = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetAsync("https://example.com/avatar.png")));
            check("Wish images deduplicate concurrent avatar downloads", handler.Requests == 1 && images.All(x => x is { IsFrozen: true, PixelWidth: 2 }));
            handler.Offline = true;
            var offline = await new WishImageCache(root, http).GetAsync("https://example.com/avatar.png");
            check("Wish avatars load from disk while offline", offline is { PixelHeight: 2 } && handler.Requests == 1);
            var path = Directory.GetFiles(root, "*.img").Single();
            File.WriteAllText(path, "corrupt cached image"); handler.Offline = false;
            var recovered = await new WishImageCache(root, http).GetAsync("https://example.com/avatar.png");
            check("Wish avatar corrupt cache is re-downloaded", recovered is { PixelWidth: 2 } && handler.Requests == 2);
            handler.Bytes = System.Text.Encoding.UTF8.GetBytes("<html>not an image</html>");
            check("Wish invalid remote image remains a placeholder", await cache.GetAsync("https://example.com/broken.png") == null && Directory.GetFiles(root, "*.img").Length == 1);
            string local = Path.Combine(root, "local.png"); File.WriteAllBytes(local, png.ToArray());
            check("Wish local avatars decode without network access", await cache.GetAsync(new Uri(local).AbsoluteUri) is { PixelWidth: 2 } && handler.Requests == 3);
            var data = JObject.Parse("{\"all_avatar\":[{\"id\":1,\"name\":\"Avatar\",\"head_icon\":\"https://example.com/head.png\",\"icon\":\"https://example.com/body.png\"},{\"id\":2,\"name\":\"Fallback\",\"head_icon\":\"\",\"icon\":\"https://example.com/normal.png\"}]}");
            var parsed = WishItemMetadataClient.Parse("hk4e", data);
            check("Starward head portrait preference and empty-head fallback are preserved", parsed[0].Icon!.EndsWith("head.png") && parsed[1].Icon!.EndsWith("normal.png"));
            parsed = WishItemMetadataClient.Parse("hkrpg", JObject.Parse("{\"avatar\":[{\"item_id\":1,\"item_name\":\"Avatar\",\"icon_url\":\"\",\"item_url\":\"https://example.com/avatar.png\"}]}"));
            check("Starward StarRail item URL fallback is preserved", parsed.Single().Icon!.EndsWith("avatar.png"));
            string metadataFile = Path.Combine(root, "metadata.json"); File.WriteAllText(metadataFile, "broken JSON");
            var metadata = new GachaMetadataService(metadataFile);
            check("Invalid public metadata does not break archive viewing", metadata.Read().Count == 0 && metadata.Read().Count == 0);
            metadata.Replace("hkrpg", "zh-cn", parsed);
            check("Public metadata can recover after a corrupt cache", metadata.Read().Count == 1 && metadata.HasPortraitMetadata);
            metadata.Replace("hk4e", "zh-cn", WishItemMetadataClient.Parse("hk4e", data));
            var archive = new GachaArchiveService(Path.Combine(root, "gacha.json"));
            archive.Merge(new[] { "Avatar", "Fallback" }.Select((name, i) => new GachaRow("hk4e", "10001", 8,
                new JObject { ["id"] = (i + 1).ToString(), ["uid"] = "10001", ["gacha_type"] = "301", ["rank_type"] = "5", ["item_id"] = "0", ["name"] = name, ["time"] = "2026-10-01 00:00:00" })));
            var vm = new GenShin_Launcher_Plus.ViewModels.GachaPlusViewModel(() => new GenShin_Launcher_Plus.Models.GameBiz("genshin_cn"), archive, metadata);
            await vm.LoadAsync();
            check("Legacy records without item IDs resolve portraits by game and name", vm.Cards.Single().HighestHistory.Any(x => x.Icon!.EndsWith("head.png")) && vm.ItemSummary.Count == 2);

        }
        finally { Directory.Delete(root, true); }
    }
}
