#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using AbyssMod.Services;
using Xunit;

namespace AbyssMod
{
    internal static class Logger
    {
        public static void Info(string _) { }
        public static void Warn(string _) { }
        public static void Error(string _) { }
    }
}

namespace AbyssMod.Tests
{
[CollectionDefinition("SafeToastSerial", DisableParallelization = true)]
public sealed class SafeToastSerialCollection { }

[Collection("SafeToastSerial")]
public sealed class TranslationCacheBehavioralTests : IDisposable
{
    private readonly string _tempDir;

    public TranslationCacheBehavioralTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "abyssmod-cache-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        DrainSafeToast();
    }

    public void Dispose()
    {
        DrainSafeToast();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task Blank_cdn_with_purged_cache_performs_zero_http_requests_and_emits_no_toasts()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var client = new HttpClient(handler);
        var cache = new TranslationCache("   ", _tempDir, "zh_Hans", client);

        Assert.False(cache.IsRemoteConfigured);
        Assert.False(cache.IsRemoteAvailable);

        await cache.FetchManifestAsync();
        var bundle = await cache.LoadStaticBundleAsync();
        var uiTexts = await cache.LoadUiTextsAsync();
        var names = await cache.LoadAsync(TranslationPaths.Names);
        var novel = await cache.LoadAsync(TranslationPaths.Novels, "mas_1001010101");

        Assert.Empty(handler.RequestedUrls);
        Assert.False(SafeToast.TryDequeue(out _));
        Assert.NotNull(bundle);
        Assert.Empty(bundle);
        Assert.NotNull(uiTexts);
        Assert.Empty(uiTexts);
        Assert.NotNull(names);
        Assert.Empty(names);
        Assert.NotNull(novel);
        Assert.Empty(novel);
    }

    [Fact]
    public async Task Dead_cdn_with_purged_cache_opens_circuit_on_manifest_404_and_skips_followup_http()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);
        var cache = new TranslationCache("https://dead.example.com/translations", _tempDir, "zh_Hans", client);

        await cache.FetchManifestAsync();
        Assert.False(cache.IsRemoteAvailable);

        Assert.Null(await cache.LoadStaticBundleAsync());
        Assert.Null(await cache.LoadUiTextsAsync());
        Assert.Null(await cache.LoadAsync(TranslationPaths.Names));
        Assert.Null(await cache.LoadAsync(TranslationPaths.Novels, "hmr_11120100021"));

        Assert.Single(handler.RequestedUrls);
        Assert.EndsWith("/manifest/zh_Hans.json", handler.RequestedUrls.Single(), StringComparison.Ordinal);
        Assert.True(SafeToast.TryDequeue(out var toast));
        Assert.Equal("翻译服务", toast.Title);
        Assert.False(SafeToast.TryDequeue(out _));
    }

    [Fact]
    public async Task Dead_cdn_with_stale_local_cache_loads_stale_and_unlisted_local_files_without_extra_http()
    {
        string langDir = Path.Combine(_tempDir, "zh_Hans");
        string novelsDir = Path.Combine(langDir, "novels");
        Directory.CreateDirectory(novelsDir);

        File.WriteAllText(
            Path.Combine(langDir, "manifest.json"),
            """{"hash":"m1","names":"stale-hash","static":"stale-bundle","ui_texts":"stale-ui","novels":{"listed":"stale-novel-hash"}}""",
            Encoding.UTF8
        );
        File.WriteAllText(
            Path.Combine(langDir, "names.json"),
            """{"ヘンリエッタ":"亨丽埃塔"}""",
            Encoding.UTF8
        );
        File.WriteAllText(
            Path.Combine(langDir, "static.json"),
            """{"m_items":{"name":{"薬草":"药草"}}}""",
            Encoding.UTF8
        );
        File.WriteAllText(
            Path.Combine(langDir, "ui_texts.json"),
            """{"Canvas/Button/Text":{"決定":"确定"}}""",
            Encoding.UTF8
        );
        File.WriteAllText(
            Path.Combine(novelsDir, "listed.json"),
            """{"こんにちは":"你好"}""",
            Encoding.UTF8
        );
        File.WriteAllText(
            Path.Combine(novelsDir, "unlisted.json"),
            """{"秘密の台詞":"秘密台词"}""",
            Encoding.UTF8
        );

        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);
        var cache = new TranslationCache("https://dead.example.com/translations", _tempDir, "zh_Hans", client);

        await cache.FetchManifestAsync();
        var bundle = await cache.LoadStaticBundleAsync();
        var uiTexts = await cache.LoadUiTextsAsync();
        var names = await cache.LoadAsync(TranslationPaths.Names);
        var listedNovel = await cache.LoadAsync(TranslationPaths.Novels, "listed");
        var unlistedNovel = await cache.LoadAsync(TranslationPaths.Novels, "unlisted");
        var syncLocal = cache.TryLoadLocalOnly(TranslationPaths.Novels, "listed");

        Assert.Single(handler.RequestedUrls);
        Assert.Equal("药草", bundle["m_items"]["name"]["薬草"]);
        Assert.Equal("确定", uiTexts["Canvas/Button/Text"]["決定"]);
        Assert.Equal("亨丽埃塔", names["ヘンリエッタ"]);
        Assert.Equal("你好", listedNovel["こんにちは"]);
        Assert.Equal("秘密台词", unlistedNovel["秘密の台詞"]);
        Assert.Equal("你好", syncLocal["こんにちは"]);
        Assert.True(cache.IsLocalCacheCurrent(TranslationPaths.Novels, "listed"));
    }

    [Fact]
    public async Task Hanging_cdn_times_out_manifest_probe_and_prevents_followup_stalls()
    {
        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var cache = new TranslationCache(
            "https://blackhole.example.com/translations",
            _tempDir,
            "zh_Hans",
            client,
            unavailableCooldown: TimeSpan.FromMinutes(5),
            manifestProbeTimeout: TimeSpan.FromMilliseconds(80)
        );

        var sw = Stopwatch.StartNew();
        await cache.FetchManifestAsync();
        Assert.False(cache.IsRemoteAvailable);

        var followupSw = Stopwatch.StartNew();
        Assert.Null(await cache.LoadAsync(TranslationPaths.Novels, "mas_1001010101"));
        followupSw.Stop();
        sw.Stop();

        Assert.Single(handler.RequestedUrls);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        Assert.True(followupSw.Elapsed < TimeSpan.FromMilliseconds(200));
    }

    private static void DrainSafeToast()
    {
        while (SafeToast.TryDequeue(out _)) { }
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public ConcurrentQueue<string> RequestedUrls { get; } = new();

        public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this((req, _) => Task.FromResult(responder(req))) { }

        public FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            RequestedUrls.Enqueue(request.RequestUri?.ToString() ?? string.Empty);
            return _responder(request, cancellationToken);
        }
    }
}
}
