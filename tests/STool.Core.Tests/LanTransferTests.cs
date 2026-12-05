using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using STool.Core.Lan;
using Xunit;

namespace STool.Core.Tests;

public sealed class LanTransferTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "STool_LanTests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void IsVirtualAdapter_FiltersVpnWslDockerHyperV()
    {
        Assert.True(LanNetworkHelper.IsVirtualAdapter("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter"));
        Assert.True(LanNetworkHelper.IsVirtualAdapter("Tailscale", "Tailscale Tunnel"));
        Assert.True(LanNetworkHelper.IsVirtualAdapter("Clash", "Wintun Userspace Tunnel"));
        Assert.True(LanNetworkHelper.IsVirtualAdapter("docker0", "Docker NAT"));
        Assert.False(LanNetworkHelper.IsVirtualAdapter("WLAN", "Intel(R) Wi-Fi 6E AX211 160MHz"));
        Assert.False(LanNetworkHelper.IsVirtualAdapter("以太网", "Realtek PCIe GbE Family Controller"));
    }

    [Fact]
    public void ResolveSafeReceivePath_BlocksPathTraversalAndDeduplicatesCollisions()
    {
        var root = Path.Combine(_tempRoot, "recv");
        Directory.CreateDirectory(root);

        Assert.False(LanPathSecurity.ResolveSafeReceivePath(root, "../escape.txt").Ok);
        Assert.False(LanPathSecurity.ResolveSafeReceivePath(root, "sub/../../escape.txt").Ok);
        Assert.False(LanPathSecurity.ResolveSafeReceivePath(root, "/etc/passwd").Ok);
        Assert.False(LanPathSecurity.ResolveSafeReceivePath(root, @"C:\Windows\win.ini").Ok);

        var ok1 = LanPathSecurity.ResolveSafeReceivePath(root, "folder/测试文档.txt");
        Assert.True(ok1.Ok);
        Directory.CreateDirectory(Path.GetDirectoryName(ok1.FullPath!)!);
        File.WriteAllText(ok1.FullPath!, "first");

        var ok2 = LanPathSecurity.ResolveSafeReceivePath(root, "folder/测试文档.txt");
        Assert.True(ok2.Ok);
        Assert.EndsWith("测试文档 (1).txt", ok2.FullPath!, StringComparison.Ordinal);

        var reserved = LanPathSecurity.ResolveSafeReceivePath(root, "CON.txt");
        Assert.True(reserved.Ok);
        Assert.EndsWith("_CON.txt", reserved.FullPath!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamingZipWriter_WritesValidStoreModeZipWithUtf8NamesZeroTempFiles()
    {
        var srcDir = Path.Combine(_tempRoot, "zipsrc");
        Directory.CreateDirectory(srcDir);
        var f1 = Path.Combine(srcDir, "hello.txt");
        var f2 = Path.Combine(srcDir, "中文报告.md");
        await File.WriteAllTextAsync(f1, "Hello Store-Mode ZIP!");
        await File.WriteAllTextAsync(f2, "零临时盘流式免压缩打包验证");

        var entries = LanPathSecurity.EnumerateSafeSendEntries([srcDir]);
        Assert.Equal(2, entries.Count);

        using var ms = new MemoryStream();
        long reportedBytes = 0;
        await StreamingZipWriter.WriteStoreZipAsync(ms, entries, b => reportedBytes += b);
        Assert.Equal(entries.Sum(e => e.SizeBytes), reportedBytes);

        ms.Position = 0;
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.Equal(2, archive.Entries.Count);

        var zhEntry = archive.Entries.Single(e => e.FullName.EndsWith("中文报告.md", StringComparison.Ordinal));
        using var reader = new StreamReader(zhEntry.Open(), Encoding.UTF8);
        Assert.Equal("零临时盘流式免压缩打包验证", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task KestrelServer_EnforcesAuthCsrfRangeDownloadStreamingZipAndRevoke()
    {
        var paths = new PortablePaths(_tempRoot);
        var logger = new DiagnosticLogger(paths);
        var store = new ConfigStore(paths);
        var recvDir = Path.Combine(_tempRoot, "Receive");
        var cfg = AppConfig.CreateDefault();
        cfg.Lan.ReceiveDirectory = recvDir;
        var port = LanNetworkHelper.FindAvailablePort(28000);
        cfg.Lan.PreferredPort = port;
        store.Save(cfg);

        await using var server = new LanTransferServer(paths, store, logger);
        Assert.True(await server.StartAsync(port));

        var baseUri = new Uri($"http://127.0.0.1:{port}");
        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler { CookieContainer = cookies };
        using var http = new HttpClient(handler) { BaseAddress = baseUri };

        // 1. Host header spoofing must be blocked (403)
        using (var spoofReq = new HttpRequestMessage(HttpMethod.Get, "/api/status"))
        {
            spoofReq.Headers.Host = "evil.attacker.local";
            using var spoofResp = await http.SendAsync(spoofReq);
            Assert.Equal(HttpStatusCode.Forbidden, spoofResp.StatusCode);
        }

        // 2. Unauthenticated state request returns 401
        using (var unauth = await http.GetAsync("/api/state"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        }

        // 3. Pair using 6-digit pair code with remember=true
        var snap = server.GetSnapshot();
        var pairBody = new StringContent(
            JsonSerializer.Serialize(new { code = snap.PairCode, remember = true }),
            Encoding.UTF8,
            "application/json");
        using var pairResp = await http.PostAsync("/api/pair/code", pairBody);
        Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
        using var pairDoc = JsonDocument.Parse(await pairResp.Content.ReadAsStringAsync());
        var csrf = pairDoc.RootElement.GetProperty("csrfToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(csrf));
        Assert.Equal(1, server.GetSnapshot().RememberedDevices);

        // 4. Upload without CSRF must fail (401); upload with CSRF must succeed and save safely
        using (var noCsrf = await http.PostAsync("/api/upload?path=note.txt", new ByteArrayContent("abc"u8.ToArray())))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, noCsrf.StatusCode);
        }

        using (var upReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload?path=phone/photo.txt"))
        {
            upReq.Headers.Add(LanSecurityManager.CsrfHeaderName, csrf);
            upReq.Content = new ByteArrayContent("from-phone-12345"u8.ToArray());
            using var upResp = await http.SendAsync(upReq);
            Assert.Equal(HttpStatusCode.OK, upResp.StatusCode);
        }

        var savedPath = Path.Combine(recvDir, "phone", "photo.txt");
        Assert.True(File.Exists(savedPath));
        Assert.Equal("from-phone-12345", await File.ReadAllTextAsync(savedPath));

        // 5. Enqueue single file and verify HTTP Range 206 download
        var sendFile = Path.Combine(_tempRoot, "sample.bin");
        await File.WriteAllBytesAsync(sendFile, Encoding.ASCII.GetBytes("0123456789ABCDEFGHIJ"));
        Assert.True(server.EnqueueSendPaths([sendFile]).Added);
        var singleId = server.GetSnapshot().WaitingTransfers[0].Id;

        using (var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/files/{singleId}/download"))
        {
            rangeReq.Headers.Range = new RangeHeaderValue(4, 9);
            using var rangeResp = await http.SendAsync(rangeReq);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            Assert.Equal("456789", await rangeResp.Content.ReadAsStringAsync());
        }

        // 6. Enqueue multi-file bundle and verify Store-mode streaming ZIP download
        var fA = Path.Combine(_tempRoot, "a.txt");
        var fB = Path.Combine(_tempRoot, "b.txt");
        await File.WriteAllTextAsync(fA, "AAA");
        await File.WriteAllTextAsync(fB, "BBB");
        Assert.True(server.EnqueueSendPaths([fA, fB]).Added);
        var bundleId = server.GetSnapshot().WaitingTransfers.First(t => t.IsBundle).Id;

        using (var zipResp = await http.GetAsync($"/api/files/{bundleId}/download"))
        {
            Assert.Equal(HttpStatusCode.OK, zipResp.StatusCode);
            var zipBytes = await zipResp.Content.ReadAsByteArrayAsync();
            using var ms = new MemoryStream(zipBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            Assert.Equal(2, zip.Entries.Count);
        }

        // 7. Revoke remembered devices invalidates active sessions immediately
        server.RevokeRememberedDevices();
        Assert.Equal(0, server.GetSnapshot().RememberedDevices);
        using var afterRevoke = await http.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }
}
