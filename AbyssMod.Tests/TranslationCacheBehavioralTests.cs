#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
    public sealed class TranslationCacheBehavioralTests : IDisposable
    {
        private const string ManifestRoot = "https://yaku.ntr.best/api/projects/dotabyss/manifest";
        private const string DictCdn = "https://translation.ntr.best/dotabyss";
        private readonly string _tempDir;

        public TranslationCacheBehavioralTests()
        {
            _tempDir = Path.Combine(
                Path.GetTempPath(),
                "abyssmod-cache-tests-" + Guid.NewGuid().ToString("N")
            );
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        [Fact]
        public async Task Downloads_on_miss_hits_disk_on_matching_md5_and_redownloads_on_md5_change()
        {
            string namesHash = "hash-v1";
            string namesBody = """{"アリス":"爱丽丝"}""";

            var handler = new FakeHttpHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.EndsWith("/manifest/zh-Hans", StringComparison.Ordinal))
                {
                    return JsonResponse(
                        $$"""{"names":"{{namesHash}}","ui_texts":"ui-v1","static":"st-v1"}"""
                    );
                }
                if (url.EndsWith("/zh-Hans/names.json", StringComparison.Ordinal))
                    return JsonResponse(namesBody);

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var client = new HttpClient(handler);
            var now = DateTimeOffset.UtcNow;
            var cache = new TranslationCache(
                ManifestRoot,
                DictCdn,
                _tempDir,
                "zh_Hans",
                client,
                TimeSpan.FromSeconds(60),
                () => now
            );

            var first = await cache.LoadDictionaryAsync(TranslationPaths.Names);
            Assert.NotNull(first);
            Assert.Equal("爱丽丝", first!["アリス"]);
            Assert.Equal(2, handler.RequestedUrls.Count);

            // Second instance with same manifest MD5 should hit disk with zero dictionary fetch.
            var handler2 = new FakeHttpHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.EndsWith("/manifest/zh-Hans", StringComparison.Ordinal))
                    return JsonResponse("""{"names":"hash-v1"}""");
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            });
            using var client2 = new HttpClient(handler2);
            var cache2 = new TranslationCache(
                ManifestRoot,
                DictCdn,
                _tempDir,
                "zh_Hans",
                client2,
                TimeSpan.FromSeconds(60),
                () => now
            );
            var cached = await cache2.LoadDictionaryAsync(TranslationPaths.Names);
            Assert.NotNull(cached);
            Assert.Equal("爱丽丝", cached!["アリス"]);
            Assert.Single(handler2.RequestedUrls);

            // Changing remote MD5 triggers re-download and updates manifest.index.json atomically.
            namesHash = "hash-v2";
            namesBody = """{"アリス":"爱丽丝2"}""";
            var cache3 = new TranslationCache(
                ManifestRoot,
                DictCdn,
                _tempDir,
                "zh_Hans",
                client,
                TimeSpan.FromSeconds(60),
                () => now
            );
            var updated = await cache3.LoadDictionaryAsync(TranslationPaths.Names);
            Assert.NotNull(updated);
            Assert.Equal("爱丽丝2", updated!["アリス"]);
        }

        [Fact]
        public async Task ShouldRevalidate_respects_60s_cooldown_for_unlisted_novels()
        {
            var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
            bool includeNovel = false;

            var handler = new FakeHttpHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.EndsWith("/manifest/zh-Hans", StringComparison.Ordinal))
                {
                    return includeNovel
                        ? JsonResponse("""{"names":"n1","novels/new_story":"s1"}""")
                        : JsonResponse("""{"names":"n1"}""");
                }
                if (url.EndsWith("/zh-Hans/novels/new_story.json", StringComparison.Ordinal))
                    return JsonResponse("""{"こんにちは":"你好"}""");

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var client = new HttpClient(handler);
            var cache = new TranslationCache(
                ManifestRoot,
                DictCdn,
                _tempDir,
                "zh_Hans",
                client,
                TimeSpan.FromSeconds(60),
                () => now
            );

            await cache.EnsureManifestLoadedAsync();
            Assert.True(cache.HasManifest);
            Assert.False(cache.IsListedInManifest("novels/new_story"));
            Assert.False(cache.ShouldRevalidate("novels/new_story"));

            now = now.AddSeconds(59);
            Assert.False(cache.ShouldRevalidate("novels/new_story"));

            now = now.AddSeconds(1);
            Assert.True(cache.ShouldRevalidate("novels/new_story"));

            includeNovel = true;
            await cache.RevalidateManifestAsync();
            Assert.True(cache.IsListedInManifest("novels/new_story"));
            Assert.False(cache.ShouldRevalidate("novels/new_story"));

            var novel = await cache.LoadDictionaryAsync("novels/new_story");
            Assert.NotNull(novel);
            Assert.Equal("你好", novel!["こんにちは"]);
        }

        [Fact]
        public async Task Offline_manifest_failure_falls_back_to_existing_local_json()
        {
            string localPath = TranslationPaths.BuildResourceCachePath(
                _tempDir,
                "zh_Hans",
                TranslationPaths.Names
            );
            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            File.WriteAllText(localPath, """{"ヘンリエッタ":"亨丽埃塔"}""", Encoding.UTF8);

            var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
            using var client = new HttpClient(handler);
            var cache = new TranslationCache(ManifestRoot, DictCdn, _tempDir, "zh_Hans", client);

            var names = await cache.LoadDictionaryAsync(TranslationPaths.Names);
            Assert.NotNull(names);
            Assert.Equal("亨丽埃塔", names!["ヘンリエッタ"]);
            Assert.Single(handler.RequestedUrls);
            Assert.Equal(
                "https://yaku.ntr.best/api/projects/dotabyss/manifest/zh-Hans",
                handler.RequestedUrls.Single()
            );
        }

        private static HttpResponseMessage JsonResponse(string json) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };

        private sealed class FakeHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public ConcurrentQueue<string> RequestedUrls { get; } = new();

            public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken
            )
            {
                RequestedUrls.Enqueue(request.RequestUri?.ToString() ?? string.Empty);
                return Task.FromResult(_responder(request));
            }
        }
    }
}
