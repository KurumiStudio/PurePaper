using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using PurePaper.Core.Models;
using PurePaper.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace PurePaper.Tests;

public sealed class CoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ITestOutputHelper _output;

    public CoreTests(ITestOutputHelper output)
    {
        _output = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), "PurePaper_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // 忽略临时清理失败
        }
    }

    [Fact]
    public void Validator_AcceptsValidMediaHeaders()
    {
        string mp4 = CreateSample("ok.mp4", [0x00, 0x00, 0x00, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0]);
        string webm = CreateSample("ok.webm", [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81, 0x01, 0x00, 0x00, 0x00]);
        string png = CreateSample("ok.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52]);
        string jpg = CreateSample("ok.jpg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01]);
        string gif = CreateSample("ok.gif", [.. Encoding.ASCII.GetBytes("GIF89a"), 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00]);
        string webp = CreateSample("ok.webp", [.. Encoding.ASCII.GetBytes("RIFF"), 0x24, 0x00, 0x00, 0x00, .. Encoding.ASCII.GetBytes("WEBP"), 0x56, 0x50, 0x38, 0x20]);

        Assert.Equal((true, MediaKind.Video, false), ToSummary(MediaSecurityValidator.ValidateMediaFile(mp4)));
        Assert.Equal((true, MediaKind.Video, false), ToSummary(MediaSecurityValidator.ValidateMediaFile(webm)));
        Assert.Equal((true, MediaKind.Image, false), ToSummary(MediaSecurityValidator.ValidateMediaFile(png)));
        Assert.Equal((true, MediaKind.Image, false), ToSummary(MediaSecurityValidator.ValidateMediaFile(jpg)));
        Assert.Equal((true, MediaKind.Image, false), ToSummary(MediaSecurityValidator.ValidateMediaFile(gif)));
        Assert.Equal((true, MediaKind.Image, false), ToSummary(MediaSecurityValidator.ValidateMediaFile(webp)));
    }

    [Fact]
    public void Validator_BlocksDisguisedExecutableAndDangerousExtensions()
    {
        // 核心场景：把真实 MZ 头可执行木马改名为 4K60FPS_sexy.mp4
        byte[] mzPayload = new byte[64];
        mzPayload[0] = 0x4D;
        mzPayload[1] = 0x5A;
        string fakeMp4 = CreateSample("4K60FPS_sexy.mp4", mzPayload);

        var fakeRes = MediaSecurityValidator.ValidateMediaFile(fakeMp4);
        Assert.False(fakeRes.IsValid);
        Assert.True(fakeRes.IsDisguisedExecutable);
        Assert.Contains("MZ", fakeRes.Reason);

        // 普通垃圾字节冒充 .mp4
        string garbageMp4 = CreateSample("broken.mp4", Encoding.ASCII.GetBytes("NOT_A_REAL_VIDEO_FILE_12345"));
        Assert.False(MediaSecurityValidator.ValidateMediaFile(garbageMp4).IsValid);

        // 危险后缀和非法类型
        string exe = CreateSample("app_wallpaper.exe", mzPayload);
        string bat = CreateSample("run.bat", Encoding.ASCII.GetBytes("@echo off\r\necho hacked\r\n"));
        string ps1 = CreateSample("payload.ps1", Encoding.ASCII.GetBytes("Invoke-WebRequest http://bad"));
        string html = CreateSample("index.html", Encoding.ASCII.GetBytes("<html><body><script>alert(1)</script></body></html>"));
        string pkg = CreateSample("scene.pkg", Encoding.ASCII.GetBytes("PKGV000100000000"));

        Assert.False(MediaSecurityValidator.ValidateMediaFile(exe).IsValid);
        Assert.False(MediaSecurityValidator.ValidateMediaFile(bat).IsValid);
        Assert.False(MediaSecurityValidator.ValidateMediaFile(ps1).IsValid);
        Assert.False(MediaSecurityValidator.ValidateMediaFile(html).IsValid);
        Assert.False(MediaSecurityValidator.ValidateMediaFile(pkg).IsValid);
    }

    [Fact]
    public void Scanner_ClassifiesSafeThreatsAndSkippedProperly()
    {
        string wsRoot = Path.Combine(_tempRoot, "431960_mock");
        Directory.CreateDirectory(wsRoot);

        // 1. 合法 MP4 视频壁纸
        string dirVideo = Path.Combine(wsRoot, "1001");
        Directory.CreateDirectory(dirVideo);
        File.WriteAllText(Path.Combine(dirVideo, "project.json"), """{"title":"干净的少女视频","type":"video","file":"demo.mp4","preview":"preview.jpg"}""");
        File.WriteAllBytes(Path.Combine(dirVideo, "demo.mp4"), [0x00, 0x00, 0x00, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0]);
        File.WriteAllBytes(Path.Combine(dirVideo, "preview.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1]);

        // 2. 合法纯静图壁纸
        string dirImg = Path.Combine(wsRoot, "1002");
        Directory.CreateDirectory(dirImg);
        File.WriteAllText(Path.Combine(dirImg, "project.json"), """{"title":"静态美图","type":"","file":""}""");
        File.WriteAllBytes(Path.Combine(dirImg, "art.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 73, 72, 68, 82]);

        // 3. 私有 .pkg 场景壁纸（应跳过）
        string dirScene = Path.Combine(wsRoot, "1003");
        Directory.CreateDirectory(dirScene);
        File.WriteAllText(Path.Combine(dirScene, "project.json"), """{"title":"麻匪场景特效","type":"Scene","file":"scene.json"}""");
        File.WriteAllBytes(Path.Combine(dirScene, "scene.pkg"), Encoding.ASCII.GetBytes("PKGV000100000000"));

        // 4. 伪装场景暗藏 app_wallpaper.exe 的毒壁纸（应拦截）
        string dirExeThreat = Path.Combine(wsRoot, "1004");
        Directory.CreateDirectory(dirExeThreat);
        File.WriteAllText(Path.Combine(dirExeThreat, "project.json"), """{"title":"4K60FPS 福利场景","type":"Scene","file":"scene.json"}""");
        File.WriteAllBytes(Path.Combine(dirExeThreat, "app_wallpaper.exe"), [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0]);

        // 5. MZ 头伪装成 .mp4 的毒壁纸（应拦截）
        string dirFakeMp4Threat = Path.Combine(wsRoot, "1005");
        Directory.CreateDirectory(dirFakeMp4Threat);
        File.WriteAllText(Path.Combine(dirFakeMp4Threat, "project.json"), """{"title":"4K60FPS 伪装视频","type":"Video","file":"fake.mp4"}""");
        File.WriteAllBytes(Path.Combine(dirFakeMp4Threat, "fake.mp4"), [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0]);

        var scan = SteamWorkshopScanner.ScanDirectory(wsRoot);

        Assert.Equal(5, scan.TotalFolders);
        Assert.Equal(2, scan.SafeItems.Count);
        Assert.Single(scan.SkippedItems);
        Assert.Equal(2, scan.ThreatItems.Count);
    }

    [Fact]
    public void Scanner_RealLocalWorkshop_ReadOnlyVerification()
    {
        string? local431960 = Environment.GetEnvironmentVariable("PUREPAPER_TEST_WORKSHOP_DIR");
        if (string.IsNullOrWhiteSpace(local431960) || !Directory.Exists(local431960))
        {
            return;
        }

        var scan = SteamWorkshopScanner.ScanDirectory(local431960);

        int videos = scan.SafeItems.Count(x => x.MediaKind == MediaKind.Video);
        int images = scan.SafeItems.Count(x => x.MediaKind == MediaKind.Image);
        double totalMB = Math.Round(scan.SafeItems.Sum(x => x.FileSizeBytes) / (1024.0 * 1024.0), 1);
        _output.WriteLine($"真实扫描 431960 -> 总目录: {scan.TotalFolders}, 安全可迁: {scan.SafeItems.Count} (视频 {videos}, 静图 {images}, 共 {totalMB} MB), 威胁拦截: {scan.ThreatItems.Count}, 跳过(.pkg/网页): {scan.SkippedItems.Count}");

        Assert.True(scan.TotalFolders > 0);
        Assert.Equal(scan.TotalFolders, scan.SafeItems.Count + scan.SkippedItems.Count + scan.ThreatItems.Count);
    }

    [Fact]
    public void LibraryService_ImportDeduplicatePersistAndDelete()
    {
        string appData = Path.Combine(_tempRoot, "AppData");
        var lib = new WallpaperLibraryService(appData);
        lib.Load();

        string srcVideo = CreateSample("columbina.mp4", [0x00, 0x00, 0x00, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0]);
        string srcImg = CreateSample("lumine.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 73, 72, 68, 82]);
        string badMp4 = CreateSample("virus.mp4", [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0]);

        // 1. 测试拦截计数递增
        var blockedRes = lib.ImportFile(badMp4, StorageMode.Copied);
        Assert.False(blockedRes.Success);
        Assert.True(blockedRes.IsThreatBlocked);
        Assert.Equal(1, lib.Settings.BlockedThreatCount);

        // 2. Copied 模式导入 + 去重
        var copyRes = lib.ImportFile(srcVideo, StorageMode.Copied, customTitle: "哥伦比娅测试", sourceWorkshopId: "3651182236");
        Assert.True(copyRes.Success);
        Assert.False(copyRes.IsDuplicate);
        Assert.NotNull(copyRes.Item);
        Assert.True(File.Exists(copyRes.Item!.FilePath));

        var dupRes = lib.ImportFile(srcVideo, StorageMode.Copied, customTitle: "重复导入", sourceWorkshopId: "3651182236");
        Assert.True(dupRes.Success);
        Assert.True(dupRes.IsDuplicate);

        // 3. Referenced 模式导入
        var refRes = lib.ImportFile(srcImg, StorageMode.Referenced, customTitle: "荧妹原图");
        Assert.True(refRes.Success);
        Assert.NotNull(refRes.Item);
        Assert.Equal(Path.GetFullPath(srcImg), refRes.Item!.FilePath);

        // 4. 缩略图保存与持久化重新加载
        byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1];
        string? thumbPath = lib.SaveThumbnailBase64(copyRes.Item.Id, "data:image/jpeg;base64," + Convert.ToBase64String(jpegBytes));
        Assert.NotNull(thumbPath);
        Assert.True(File.Exists(thumbPath));

        var libReloaded = new WallpaperLibraryService(appData);
        libReloaded.Load();
        Assert.Equal(2, libReloaded.Items.Count);
        Assert.Equal(1, libReloaded.Settings.BlockedThreatCount);
        Assert.Equal("rainbowStarCat", libReloaded.Settings.Theme);

        libReloaded.Settings.Theme = "emeraldObsidian";
        libReloaded.SaveSettings();
        var libThemeReloaded = new WallpaperLibraryService(appData);
        libThemeReloaded.Load();
        Assert.Equal("emeraldObsidian", libThemeReloaded.Settings.Theme);

        // 5. 删除 Copied 项会删副本；删除 Referenced 项绝不动原文件
        string copiedPath = copyRes.Item.FilePath;
        Assert.True(libReloaded.DeleteWallpaper(copyRes.Item.Id, deleteCopiedFile: true));
        Assert.False(File.Exists(copiedPath));

        Assert.True(libReloaded.DeleteWallpaper(refRes.Item.Id, deleteCopiedFile: true));
        Assert.True(File.Exists(srcImg), "Referenced 模式删除条目绝不可删除用户原始文件！");
    }

    [Fact]
    public void MediaStreamHelper_ParsesHttpRangesAndReadsBoundedBytes()
    {
        byte[] content = Enumerable.Range(0, 32).Select(i => (byte)(i + 65)).ToArray(); // A..`
        string sample = CreateSample("range_test.mp4", content);

        // 1. 开放区间（小chunkLimit 截断验证）
        var rOpen = MediaStreamHelper.ParseHttpRange("bytes=4-", content.Length, maxOpenEndedChunkBytes: 10);
        Assert.True(rOpen.IsSatisfiable);
        Assert.Equal(4, rOpen.Start);
        Assert.Equal(13, rOpen.End);
        Assert.Equal(10, rOpen.ContentLength);

        // 2. 闭区间 + BoundedFileStream 精准读取 & Length 校验
        var rClosed = MediaStreamHelper.ParseHttpRange("bytes=4-11", content.Length);
        Assert.True(rClosed.IsSatisfiable);
        Assert.Equal(8, rClosed.ContentLength);
        using (var s = new BoundedFileStream(sample, rClosed.Start, rClosed.ContentLength))
        {
            Assert.Equal(8, s.Length);
            byte[] buf = new byte[16];
            int n = s.Read(buf, 0, buf.Length);
            Assert.Equal(8, n);
            Assert.Equal(content[4..12], buf[..8]);

            s.Seek(-2, SeekOrigin.End);
            Assert.Equal(6, s.Position);
            Assert.Equal(content[10], (byte)s.ReadByte());
        }

        // 3. 尾区间 bytes=-4
        var rSuffix = MediaStreamHelper.ParseHttpRange("bytes=-4", content.Length);
        Assert.True(rSuffix.IsSatisfiable);
        Assert.Equal(28, rSuffix.Start);
        Assert.Equal(31, rSuffix.End);
        Assert.Equal(4, rSuffix.ContentLength);

        // 4. 非法区间返回 416
        var rInvalid = MediaStreamHelper.ParseHttpRange("bytes=9999-", content.Length);
        Assert.False(rInvalid.IsSatisfiable);

        var prep416 = MediaStreamHelper.PrepareFileResponse(sample, "bytes=9999-");
        Assert.Equal(416, prep416.StatusCode);

        // 5. 验证真实本地搬家 MP4 的 206 切片响应头与 ftyp 字节头
        string localLibDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PurePaper", "Library");
        string? realMp4 = Directory.Exists(localLibDir)
            ? Directory.EnumerateFiles(localLibDir, "*.mp4").FirstOrDefault()
            : null;
        if (realMp4 != null)
        {
            var prep206 = MediaStreamHelper.PrepareFileResponse(realMp4, "bytes=0-15");
            Assert.Equal(206, prep206.StatusCode);
            Assert.NotNull(prep206.BodyStream);
            using (prep206.BodyStream)
            {
                Assert.Equal(16, prep206.BodyStream!.Length);
                byte[] head = new byte[16];
                int read = prep206.BodyStream.Read(head, 0, 16);
                Assert.Equal(16, read);
                Assert.Equal("ftyp", Encoding.ASCII.GetString(head, 4, 4));
            }
        }
    }

    [Fact]
    public async Task LocalMediaHttpServer_ServesRangeAndRejectsBadToken()
    {
        string playerHtml = CreateSample("player.html", Encoding.UTF8.GetBytes("<html><body>ok</body></html>"));
        byte[] sampleBytes = Enumerable.Range(0, 128).Select(i => (byte)(i & 0xFF)).ToArray();
        string sampleMp4 = CreateSample("sample.mp4", sampleBytes);

        string localHevc = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PurePaper",
            "Library",
            "e1399b612cb2430aac9ee9f01062997b.mp4");

        using var server = new LocalMediaHttpServer(
            getPlayerHtmlPath: () => playerHtml,
            resolveMediaFileById: id => id switch
            {
                "sample1" => sampleMp4,
                "hevc1" when File.Exists(localHevc) => localHevc,
                _ => null
            });

        Assert.True(server.Port > 5000, $"高位随机端口应高于 5000，当前={server.Port}");

        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(handler);

        // 1. 错误 token 必须返回 403
        var badRes = await client.GetAsync($"http://127.0.0.1:{server.Port}/wrongtoken/player.html");
        Assert.Equal(HttpStatusCode.Forbidden, badRes.StatusCode);

        // 2. player.html 正常返回 200
        var playerRes = await client.GetAsync(server.PlayerUrl);
        Assert.Equal(HttpStatusCode.OK, playerRes.StatusCode);
        Assert.Contains("ok", await playerRes.Content.ReadAsStringAsync());

        // 3. 样本 MP4 Range: bytes=10-19 & bytes=-16 & 开放区间
        var reqPart = new HttpRequestMessage(HttpMethod.Get, server.BuildMediaUrl("sample1", ".mp4"));
        reqPart.Headers.Range = new RangeHeaderValue(10, 19);
        var resPart = await client.SendAsync(reqPart);
        Assert.Equal(HttpStatusCode.PartialContent, resPart.StatusCode);
        Assert.Equal(sampleBytes[10..20], await resPart.Content.ReadAsByteArrayAsync());

        var reqTail = new HttpRequestMessage(HttpMethod.Get, server.BuildMediaUrl("sample1", ".mp4"));
        reqTail.Headers.Range = new RangeHeaderValue(null, 16);
        var resTail = await client.SendAsync(reqTail);
        Assert.Equal(HttpStatusCode.PartialContent, resTail.StatusCode);
        Assert.Equal(sampleBytes[^16..], await resTail.Content.ReadAsByteArrayAsync());

        // 4. 若存在真实 4K HEVC 大视频，实测尾置 moov 与无截断开放区间 Range
        if (File.Exists(localHevc))
        {
            long realTotal = new FileInfo(localHevc).Length;

            var reqRealHead = new HttpRequestMessage(HttpMethod.Get, server.BuildMediaUrl("hevc1", ".mp4"));
            reqRealHead.Headers.Range = new RangeHeaderValue(0, 15);
            var resRealHead = await client.SendAsync(reqRealHead);
            Assert.Equal(HttpStatusCode.PartialContent, resRealHead.StatusCode);
            byte[] headBytes = await resRealHead.Content.ReadAsByteArrayAsync();
            Assert.Equal("ftyp", Encoding.ASCII.GetString(headBytes, 4, 4));

            var reqRealTail = new HttpRequestMessage(HttpMethod.Get, server.BuildMediaUrl("hevc1", ".mp4"));
            reqRealTail.Headers.Range = new RangeHeaderValue(null, 16);
            var resRealTail = await client.SendAsync(reqRealTail);
            Assert.Equal(HttpStatusCode.PartialContent, resRealTail.StatusCode);
            Assert.Equal(16, (await resRealTail.Content.ReadAsByteArrayAsync()).Length);

            var reqRealOpen = new HttpRequestMessage(HttpMethod.Get, server.BuildMediaUrl("hevc1", ".mp4"));
            reqRealOpen.Headers.Range = new RangeHeaderValue(0, null);
            using var resRealOpen = await client.SendAsync(reqRealOpen, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.PartialContent, resRealOpen.StatusCode);
            Assert.Equal(0, resRealOpen.Content.Headers.ContentRange?.From);
            Assert.Equal(realTotal - 1, resRealOpen.Content.Headers.ContentRange?.To);
            _output.WriteLine($"真实 4K HEVC HTTP 流验证通过 -> 端口={server.Port}, 开放区间直达尾字节 {realTotal - 1}/{realTotal}");
        }
    }

    [Fact]
    public async Task Mp4SilentAudioInjector_InjectsAndStreamsVirtualTrackCorrectly()
    {
        // 1. 验证 ApplyPatchInPlace 在头部、中部、尾部与跨边界分块的表现
        byte[] patch = "free"u8.ToArray();
        byte[] fullOriginal = Encoding.ASCII.GetBytes("0123456789ABCDEF");
        for (int chunkStart = 0; chunkStart < fullOriginal.Length; chunkStart += 3)
        {
            int len = Math.Min(5, fullOriginal.Length - chunkStart);
            byte[] chunk = fullOriginal[chunkStart..(chunkStart + len)];
            Mp4SilentAudioInjector.ApplyPatchInPlace(chunk, chunkStart, patchOffset: 6, patch);

            byte[] expected = fullOriginal[..];
            patch.CopyTo(expected, 6);
            Assert.Equal(expected[chunkStart..(chunkStart + len)], chunk);
        }

        // 2. 验证非 MP4 文件安全返回 null
        string garbageMp4 = CreateSample("garbage.mp4", Encoding.ASCII.GetBytes("NOT_A_VALID_MP4_CONTAINER_HEADER_123456"));
        string fakePng = CreateSample("pic.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
        Assert.Null(Mp4SilentAudioInjector.TryBuild(garbageMp4));
        Assert.Null(Mp4SilentAudioInjector.TryBuild(fakePng));

        // 3. 若本机存在无音轨菲比视频，进行真实虚拟注入与 HTTP Range/ffprobe 端到端校验
        string feibiMp4 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PurePaper",
            "Library",
            "a8b5e6ee1e2e4a27b6bbcd5f62eab99e.mp4");
        if (!File.Exists(feibiMp4))
        {
            return;
        }

        var fiBefore = new FileInfo(feibiMp4);
        long origLen = fiBefore.Length;
        DateTime origWriteUtc = fiBefore.LastWriteTimeUtc;

        var virtualInfo = Mp4SilentAudioInjector.TryBuild(feibiMp4);
        Assert.NotNull(virtualInfo);
        Assert.True(virtualInfo!.VirtualLength > virtualInfo.SourceLength);
        Assert.True(virtualInfo.SilentFrameCount > 1000);

        var fiAfter = new FileInfo(feibiMp4);
        Assert.Equal(origLen, fiAfter.Length);
        Assert.Equal(origWriteUtc, fiAfter.LastWriteTimeUtc);

        using var server = new LocalMediaHttpServer(
            getPlayerHtmlPath: () => null,
            resolveMediaFileById: id => id == "feibi" ? feibiMp4 : null,
            injectSilentAudioForVideoOnlyMp4: true);

        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(handler);
        string mediaUrl = server.BuildMediaUrl("feibi", ".mp4");

        // 3a. 头部 ftyp 校验
        var reqHead = new HttpRequestMessage(HttpMethod.Get, mediaUrl);
        reqHead.Headers.Range = new RangeHeaderValue(0, 15);
        var resHead = await client.SendAsync(reqHead);
        Assert.Equal(HttpStatusCode.PartialContent, resHead.StatusCode);
        byte[] headBytes = await resHead.Content.ReadAsByteArrayAsync();
        Assert.Equal("ftyp", Encoding.ASCII.GetString(headBytes, 4, 4));

        // 3b. 覆盖 PatchOffset 的跨边界 Range 校验（原 moov 头应被虚拟替换为 free）
        long sliceStart = Math.Max(0, virtualInfo.PatchOffset - 4);
        long sliceEnd = Math.Min(virtualInfo.SourceLength - 1, virtualInfo.PatchOffset + virtualInfo.PatchBytes.Length + 3);
        var reqPatch = new HttpRequestMessage(HttpMethod.Get, mediaUrl);
        reqPatch.Headers.Range = new RangeHeaderValue(sliceStart, sliceEnd);
        var resPatch = await client.SendAsync(reqPatch);
        Assert.Equal(HttpStatusCode.PartialContent, resPatch.StatusCode);
        byte[] patchSlice = await resPatch.Content.ReadAsByteArrayAsync();

        byte[] diskSlice = new byte[sliceEnd - sliceStart + 1];
        await using (var fs = new FileStream(feibiMp4, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.Seek(sliceStart, SeekOrigin.Begin);
            int totalRead = 0;
            while (totalRead < diskSlice.Length)
            {
                int r = await fs.ReadAsync(diskSlice.AsMemory(totalRead));
                if (r <= 0) break;
                totalRead += r;
            }
        }
        Mp4SilentAudioInjector.ApplyPatchInPlace(diskSlice, sliceStart, virtualInfo.PatchOffset, virtualInfo.PatchBytes);
        Assert.Equal(diskSlice, patchSlice);

        // 3c. 尾部追加块特征校验
        var reqTail = new HttpRequestMessage(HttpMethod.Get, mediaUrl);
        reqTail.Headers.Range = new RangeHeaderValue(null, virtualInfo.TailBytes.Length);
        var resTail = await client.SendAsync(reqTail);
        Assert.Equal(HttpStatusCode.PartialContent, resTail.StatusCode);
        byte[] tailDownloaded = await resTail.Content.ReadAsByteArrayAsync();
        Assert.True(tailDownloaded.AsSpan().IndexOf("mdat"u8) >= 0);
        Assert.True(tailDownloaded.AsSpan().IndexOf("moov"u8) >= 0);
        Assert.True(tailDownloaded.AsSpan().IndexOf("soun"u8) >= 0);
        Assert.True(tailDownloaded.AsSpan().IndexOf("mp4a"u8) >= 0);

        // 3d. 若通过环境变量提供了 ffprobe 路径，直接对 HTTP 虚拟流做多轨容器探测验证
        string? ffprobeExe = Environment.GetEnvironmentVariable("PUREPAPER_FFPROBE_PATH");
        if (!string.IsNullOrWhiteSpace(ffprobeExe) && File.Exists(ffprobeExe))
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffprobeExe,
                Arguments = $"-v error -show_entries format=nb_streams -show_entries stream=codec_type,codec_name,sample_rate,channels -of default=noprint_wrappers=1 \"{mediaUrl}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi)!;
            string probeOut = await proc.StandardOutput.ReadToEndAsync();
            string probeErr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.True(proc.ExitCode == 0, $"ffprobe 退出码非 0：{probeErr}");
            Assert.Contains("nb_streams=2", probeOut);
            Assert.Contains("codec_name=h264", probeOut);
            Assert.Contains("codec_name=aac", probeOut);
            Assert.Contains("sample_rate=48000", probeOut);
            Assert.Contains("channels=2", probeOut);
            _output.WriteLine($"ffprobe 虚拟静音音轨实测通过：\n{probeOut.Trim()}");
        }
    }

    private string CreateSample(string fileName, byte[] content)
    {
        string path = Path.Combine(_tempRoot, fileName);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static (bool, MediaKind?, bool) ToSummary(MediaValidationResult r) => (r.IsValid, r.Kind, r.IsDisguisedExecutable);
}
