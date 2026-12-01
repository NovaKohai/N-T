using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NT.Core;

namespace NT.Tests;

public static class ExpandedHostResolverTests
{
    private sealed class MockHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(fn(request));
    }

    public static async Task RunAsync()
    {
        // 1. Registry coverage across all supported hosts
        string[] supportedUrls =
        [
            "https://datanodes.to/abc/archive.rar",
            "https://fuckingfast.co/xyz",
            "https://www.mediafire.com/file/abc123/game.zip/file",
            "https://gofile.io/d/XyZ123",
            "https://pixeldrain.com/u/AbCdEf",
            "https://krakenfiles.com/view/abc123/file.html",
            "https://buzzheavier.com/f/abc123",
            "https://vikingfile.com/f/abc123",
            "https://cyberfile.me/abc123",
            "https://1fichier.com/?abc123",
            "https://drive.google.com/file/d/1234567890abcdef/view",
            "https://www.dropbox.com/s/abcdef12345/archive.7z?dl=0",
            "https://github.com/owner/repo/releases/tag/v1.0.0",
            "https://mega.nz/file/AbC123#abcdefghijklmnopqrstuvwxyz0123456789abcdefg"
        ];
        foreach (var u in supportedUrls)
            Check(HostLinkResolver.CanResolve(u), $"Expected CanResolve=true for {u}");
        Check(!HostLinkResolver.CanResolve("https://example.org/plain.bin"), "Expected CanResolve=false for unknown host");

        // 2. MediaFire extraction + human size + Turnstile NeedsVerification
        using (var mfHttp = new HttpClient(new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""<html><div class="dl-btn-label" title="bundle.7z">bundle.7z</div><a id="downloadButton" href="https://download123.mediafire.com/tok/bundle.7z">Download (2.5 MB)</a></html>""", Encoding.UTF8, "text/html")
        })))
        {
            var res = await HostLinkResolver.ProbeAsync("https://www.mediafire.com/file/id1/bundle.7z/file", mfHttp);
            Check(res.Status == LinkStatus.Online, "MediaFire online");
            Check(res.DirectUrl == "https://download123.mediafire.com/tok/bundle.7z", "MediaFire direct url");
            Check(res.FileName == "bundle.7z", "MediaFire filename");
            Check(res.SizeBytes == (long)(2.5 * 1024 * 1024), "MediaFire human size");
        }
        using (var challengeHttp = new HttpClient(new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<div class=\"cf-turnstile\" data-sitekey=\"x\"></div>", Encoding.UTF8, "text/html")
        })))
        {
            var res = await HostLinkResolver.ProbeAsync("https://www.mediafire.com/file/id2/x/file", challengeHttp);
            Check(res.Status == LinkStatus.NeedsVerification, "Anti-bot challenge yields NeedsVerification without bypass");
        }

        // 3. GoFile guest account + folder expansion + Cookie header
        using (var gfHttp = new HttpClient(new MockHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/accounts")
                return JsonResp(new { status = "ok", data = new { token = "guestTok123" } });
            return JsonResp(new
            {
                status = "ok",
                data = new
                {
                    name = "ReleaseFolder",
                    children = new
                    {
                        f1 = new { type = "file", name = "part1.rar", size = 1000L, link = "https://store1.gofile.io/download/web/part1.rar" },
                        f2 = new { type = "file", name = "part2.rar", size = 500L, link = "https://store1.gofile.io/download/web/part2.rar" }
                    }
                }
            });
        })))
        {
            var res = await HostLinkResolver.ProbeAsync("https://gofile.io/d/FolderId9", gfHttp);
            Check(res.Status == LinkStatus.Online && res.FolderChildren is { Count: 2 }, "GoFile expanded 2 children");
            Check(res.FolderChildren![0].ExtraHeaders?["Cookie"] == "accountToken=guestTok123", "GoFile passed guest account cookie");
        }

        // 4. Pixeldrain file & album + Buzzheavier hx-redirect + Dropbox dl=1 + GitHub release assets + 1fichier cooldown
        using (var multiHttp = new HttpClient(new MockHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/api/list/"))
                return JsonResp(new { title = "AlbumX", files = new[] { new { id = "aa1", name = "a.zip", size = 100L }, new { id = "bb2", name = "b.zip", size = 200L } } });
            if (url.Contains("buzzheavier.com"))
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK);
                r.Headers.TryAddWithoutValidation("hx-redirect", "https://dl.buzzheavier.com/direct/tok");
                return r;
            }
            if (url.Contains("dropbox.com"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) { Headers = { ContentLength = 4096 } } };
            if (url.Contains("api.github.com"))
                return JsonResp(new { tag_name = "v2.0", assets = new[] { new { name = "app.zip", size = 12345L, browser_download_url = "https://github.com/o/r/releases/download/v2.0/app.zip" } } });
            if (url.Contains("1fichier.com"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<td>Filename :</td><td>cool.bin</td><p>You must wait 2 minutes</p>", Encoding.UTF8, "text/html") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })))
        {
            var pd = await HostLinkResolver.ProbeAsync("https://pixeldrain.com/l/Album9", multiHttp);
            Check(pd.FolderChildren is { Count: 2 }, "Pixeldrain album expanded");
            var bh = await HostLinkResolver.ProbeAsync("https://buzzheavier.com/f/abc123", multiHttp);
            Check(bh.Status == LinkStatus.Online && bh.DirectUrl == "https://dl.buzzheavier.com/direct/tok", "Buzzheavier hx-redirect extracted");
            var db = await HostLinkResolver.ProbeAsync("https://www.dropbox.com/s/12345/pack.zip?dl=0", multiHttp);
            Check(db.Status == LinkStatus.Online && db.DirectUrl!.Contains("dl=1") && db.SizeBytes == 4096, "Dropbox coerced dl=1");
            var gh = await HostLinkResolver.ProbeAsync("https://github.com/o/r/releases/tag/v2.0", multiHttp);
            Check(gh.FolderChildren is { Count: 1 } && gh.FolderChildren[0].FileName == "app.zip", "GitHub Release asset extracted");
            var of = await HostLinkResolver.ProbeAsync("https://1fichier.com/?xyz", multiHttp);
            Check(of.Status == LinkStatus.Cooldown && of.RetryAfter is not null, "1fichier cooldown detected");
        }

        // 5. DebridClient (Real-Debrid, AllDebrid, TorBox + secret scrubbing)
        using (var rdHttp = new HttpClient(new MockHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/user"))
                return JsonResp(new { username = "rd_user", expiration = "2030-01-01T00:00:00Z" });
            if (req.RequestUri.AbsoluteUri.Contains("/unrestrict/link"))
                return JsonResp(new { download = "https://rd-cdn.example/file.iso", filename = "file.iso", filesize = 987654L });
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        })))
        {
            var cred = new DebridCredential(DebridProvider.RealDebrid, "SECRET_RD_TOKEN_XYZ");
            var st = await DebridClient.VerifyAccountAsync(cred, rdHttp);
            Check(st.Ok && st.Username == "rd_user", "Real-Debrid verified");
            var un = await DebridClient.TryUnlockAnyAsync("https://1fichier.com/?test", [cred], rdHttp);
            Check(un.Success && un.DirectUrl == "https://rd-cdn.example/file.iso" && un.SizeBytes == 987654, "Real-Debrid unrestricted");
        }
        using (var errHttp = new HttpClient(new MockHandler(_ => throw new HttpRequestException("Leak SUPER_SECRET_99 in msg"))))
        {
            var st = await DebridClient.VerifyAccountAsync(new DebridCredential(DebridProvider.AllDebrid, "SUPER_SECRET_99"), errHttp);
            Check(!st.Ok && !st.Error!.Contains("SUPER_SECRET_99"), "Debrid redacted token from error");
        }

        // 6. Mega.nz crypto + chunk decryption + Meta-MAC + folder/file resolver
        await VerifyMegaCryptoAndResolverAsync();
    }

    private static async Task VerifyMegaCryptoAndResolverAsync()
    {
        // Construct authentic 300 KiB payload (> 2 chunks: 128 KiB + 172 KiB)
        byte[] plain = new byte[300 * 1024 + 17];
        new Random(1234).NextBytes(plain);
        byte[] aesKey = new byte[16];
        byte[] nonce = new byte[8];
        RandomNumberGenerator.Fill(aesKey);
        RandomNumberGenerator.Fill(nonce);

        var chunks = MegaCryptoHelper.ComputeChunks(plain.Length);
        Check(chunks.Count == 2 && chunks[0].Length == 131072, "Mega chunk sizes follow 128K, 256K schedule");

        var cipher = EncryptMegaChunks(plain, chunks, aesKey, nonce, out var expectedChunkMacs);
        var metaMac = MegaCryptoHelper.ComputeFinalMetaMac(expectedChunkMacs, aesKey);

        // Assemble unfolded 32-byte URL key: [aes^nm0..15 | nonce8 | metaMac8]
        byte[] nm = [.. nonce, .. metaMac];
        byte[] rawKey32 = new byte[32];
        for (int i = 0; i < 16; i++) rawKey32[i] = (byte)(aesKey[i] ^ nm[i]);
        nm.CopyTo(rawKey32, 16);

        var (uAes, uNonce, uMeta) = MegaCryptoHelper.UnfoldFileKey(rawKey32);
        Check(uAes.SequenceEqual(aesKey) && uNonce.SequenceEqual(nonce) && uMeta.SequenceEqual(metaMac), "Mega key folding roundtrip");

        byte[] decrypted = new byte[plain.Length];
        var decMacs = new List<byte[]>();
        foreach (var (off, len) in chunks)
        {
            var chunkPlain = new byte[len];
            var cmac = MegaCryptoHelper.DecryptChunk(cipher.AsSpan((int)off, len), off, uAes, uNonce, chunkPlain);
            chunkPlain.CopyTo(decrypted, off);
            decMacs.Add(cmac);
        }
        Check(decrypted.SequenceEqual(plain), "Mega multi-chunk CTR decryption exact match");
        Check(MegaCryptoHelper.VerifyMetaMac(decMacs, uAes, uMeta), "Mega Meta-MAC verification succeeds on valid stream");

        // Flip 1 bit and confirm Meta-MAC detects tampering
        decrypted[100] ^= 0x01;
        decMacs[0][0] ^= 0x01;
        Check(!MegaCryptoHelper.VerifyMetaMac(decMacs, uAes, uMeta), "Mega Meta-MAC rejects 1-bit tamper");

        // Encrypt MEGA{"n":"mega-demo.mkv"} attribute with AES-128-CBC zero IV
        byte[] attrRaw = Encoding.UTF8.GetBytes("MEGA{\"n\":\"mega-demo.mkv\"}");
        int paddedLen = ((attrRaw.Length + 15) / 16) * 16;
        byte[] attrPadded = new byte[paddedLen];
        attrRaw.CopyTo(attrPadded, 0);
        byte[] encAttr;
        using (var aes = Aes.Create())
        {
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = aesKey;
            aes.IV = new byte[16];
            encAttr = aes.CreateEncryptor().TransformFinalBlock(attrPadded, 0, attrPadded.Length);
        }
        string encAttrB64 = ToBase64Url(encAttr);
        Check(MegaCryptoHelper.TryDecryptAttributeName(encAttr, aesKey) == "mega-demo.mkv", "Mega attribute decryption exact match");

        string keyB64Url = ToBase64Url(rawKey32);
        string megaFileUrl = $"https://mega.nz/file/FilE1234#{keyB64Url}";
        using var megaHttp = new HttpClient(new MockHandler(_ =>
            JsonResp(new[] { new { s = (long)plain.Length, at = encAttrB64, g = "https://cdn.mega.test/dl" } })));
        var fileProbe = await HostLinkResolver.ProbeAsync(megaFileUrl, megaHttp);
        Check(fileProbe.Status == LinkStatus.Online && fileProbe.FileName == "mega-demo.mkv" && fileProbe.SizeBytes == plain.Length, "Mega single file probe decrypted name");

        // Folder ECB node key decryption test
        byte[] folderMaster = new byte[16];
        RandomNumberGenerator.Fill(folderMaster);
        byte[] encNodeKey;
        using (var aes = Aes.Create())
        {
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            aes.Key = folderMaster;
            encNodeKey = aes.CreateEncryptor().TransformFinalBlock(rawKey32, 0, 32);
        }
        string folderUrl = $"https://mega.nz/folder/FolD999#{ToBase64Url(folderMaster)}";
        using var folderHttp = new HttpClient(new MockHandler(_ =>
            JsonResp(new[] { new { f = new object[] { new { h = "n1", p = "root", t = 0, s = 555L, a = encAttrB64, k = $"root:{ToBase64Url(encNodeKey)}" } } } })));
        var folderProbe = await HostLinkResolver.ProbeAsync(folderUrl, folderHttp);
        Check(folderProbe.Status == LinkStatus.Online && folderProbe.FolderChildren is { Count: 1 } && folderProbe.FolderChildren[0].FileName == "mega-demo.mkv", "Mega folder probe decrypted child");
    }

    private static byte[] EncryptMegaChunks(byte[] plain, List<(long Offset, int Length)> chunks, byte[] aesKey, byte[] nonce8, out List<byte[]> chunkMacs)
    {
        byte[] cipher = new byte[plain.Length];
        chunkMacs = new List<byte[]>(chunks.Count);
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = aesKey;
        using var ecb = aes.CreateEncryptor();

        Span<byte> ctrBlock = stackalloc byte[16];
        nonce8.CopyTo(ctrBlock[..8]);
        foreach (var (offset, len) in chunks)
        {
            ulong counter = (ulong)(offset / 16);
            var cBuf = new byte[16];
            var ks = new byte[16];
            for (int pos = 0; pos < len; pos += 16)
            {
                ctrBlock.CopyTo(cBuf);
                BinaryPrimitives.WriteUInt64BigEndian(cBuf.AsSpan(8, 8), counter++);
                ecb.TransformBlock(cBuf, 0, 16, ks, 0);
                int take = Math.Min(16, len - pos);
                for (int i = 0; i < take; i++)
                    cipher[offset + pos + i] = (byte)(plain[offset + pos + i] ^ ks[i]);
            }
            var dummyOut = new byte[len];
            chunkMacs.Add(MegaCryptoHelper.DecryptChunk(cipher.AsSpan((int)offset, len), offset, aesKey, nonce8, dummyOut));
        }
        return cipher;
    }

    private static string ToBase64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static HttpResponseMessage JsonResp(object payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    private static void Check(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ExpandedHostResolverTests failed: " + msg);
    }
}
