using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AbyssMod.Services;
using Xunit;

namespace AbyssMod.Tests;

public class TranslationCryptoHandlerTests
{
    [Fact]
    public async Task BoundedHttpContentReader_reads_payload_within_limit()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"ok\":true}");
        using var content = new ByteArrayContent(payload);

        byte[] result = await BoundedHttpContentReader.ReadAsync(content, maxBytes: payload.Length);

        Assert.Equal(payload, result);
    }

    [Fact]
    public async Task BoundedHttpContentReader_rejects_content_length_exceeding_limit()
    {
        byte[] payload = new byte[1024];
        using var content = new ByteArrayContent(payload);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => BoundedHttpContentReader.ReadAsync(content, maxBytes: 512)
        );
    }

    [Fact]
    public async Task BoundedHttpContentReader_rejects_chunked_stream_exceeding_limit_without_content_length()
    {
        byte[] payload = new byte[100_000];
        using var content = new StreamContent(new MemoryStream(payload));
        content.Headers.ContentLength = null;

        await Assert.ThrowsAsync<InvalidDataException>(
            () => BoundedHttpContentReader.ReadAsync(content, maxBytes: 90_000)
        );
    }

    [Fact]
    public async Task Plaintext_response_passes_through_preserves_headers_and_strips_stale_content_length_and_encoding()
    {
        const string json = "{\"hello\":\"world\"}";
        var originalContent = new TrackingStringContent(json, Encoding.UTF8, "application/json");
        originalContent.Headers.ContentEncoding.Add("gzip");
        originalContent.Headers.ContentLength = 9999;
        originalContent.Headers.TryAddWithoutValidation("X-Custom-Header", "abc");

        var inner = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = originalContent,
        });

        using var client = new HttpClient(new TranslationCryptoHandler(inner, "ENC:", "secret"));
        using var response = await client.GetAsync("https://example.test/static.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(json, await response.Content.ReadAsStringAsync());
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(Encoding.UTF8.GetByteCount(json), response.Content.Headers.ContentLength);
        Assert.True(response.Content.Headers.TryGetValues("X-Custom-Header", out var values));
        Assert.Equal("abc", Assert.Single(values));
        Assert.True(originalContent.Disposed);
    }

    [Fact]
    public async Task Encrypted_response_round_trips_base64_xor_and_sets_json_utf8_content_type()
    {
        const string tag = "ENC:";
        const string key = "woshitonghuadawang";
        const string plaintext = "{\"name\":\"深淵\"}";

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        byte[] xored = new byte[plainBytes.Length];
        for (int i = 0; i < plainBytes.Length; i++)
            xored[i] = (byte)(plainBytes[i] ^ keyBytes[i % keyBytes.Length]);

        string wireBody = tag + Convert.ToBase64String(xored);
        var originalContent = new TrackingStringContent(wireBody, Encoding.UTF8, "text/plain");
        var inner = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = originalContent,
        });

        using var client = new HttpClient(new TranslationCryptoHandler(inner, tag, key));
        using var response = await client.GetAsync("https://example.test/names.json");

        Assert.Equal(plaintext, await response.Content.ReadAsStringAsync());
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.True(originalContent.Disposed);
    }

    [Fact]
    public async Task Encrypted_response_with_empty_key_throws_and_disposes_response()
    {
        var originalContent = new TrackingStringContent("ENC:AAAA", Encoding.UTF8, "text/plain");
        var trackingResponse = new TrackingResponseMessage(HttpStatusCode.OK)
        {
            Content = originalContent,
        };
        var inner = new StubHandler(_ => trackingResponse);

        using var client = new HttpClient(new TranslationCryptoHandler(inner, "ENC:", ""));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetAsync("https://example.test/names.json")
        );
        Assert.True(originalContent.Disposed);
        Assert.True(trackingResponse.Disposed);
    }

    [Fact]
    public async Task Non_success_response_is_returned_untouched()
    {
        var originalContent = new TrackingStringContent("Not Found", Encoding.UTF8, "text/plain");
        var inner = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = originalContent,
        });

        using var client = new HttpClient(new TranslationCryptoHandler(inner, "ENC:", "secret"));
        using var response = await client.GetAsync("https://example.test/missing.json");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(originalContent.Disposed);
        Assert.Equal("Not Found", await response.Content.ReadAsStringAsync());
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
            _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(_responder(request));
    }

    private sealed class TrackingStringContent : StringContent
    {
        public TrackingStringContent(string content, Encoding encoding, string mediaType)
            : base(content, encoding, mediaType) { }

        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingResponseMessage : HttpResponseMessage
    {
        public TrackingResponseMessage(HttpStatusCode statusCode)
            : base(statusCode) { }

        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
