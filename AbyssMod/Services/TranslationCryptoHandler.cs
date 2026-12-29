#nullable enable
using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AbyssMod.Services;

/// <summary>
/// Bounded HTTP response reader with optional prefix-tagged Base64+XOR decryption.
/// </summary>
public sealed class TranslationCryptoHandler : DelegatingHandler
{
    public const int MaxResponseBytes = 64 * 1024 * 1024;

    private readonly Func<string?> _tagProvider;
    private readonly Func<string?> _keyProvider;

    public TranslationCryptoHandler(
        HttpMessageHandler innerHandler,
        Func<string?> tagProvider,
        Func<string?> keyProvider
    )
        : base(innerHandler)
    {
        _tagProvider = tagProvider ?? throw new ArgumentNullException(nameof(tagProvider));
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
    }

    public TranslationCryptoHandler(HttpMessageHandler innerHandler, string? tag, string? key)
        : this(innerHandler, () => tag, () => key) { }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content == null)
            return response;

        var originalContent = response.Content;
        try
        {
            byte[] data = await BoundedHttpContentReader
                .ReadAsync(originalContent, MaxResponseBytes, cancellationToken)
                .ConfigureAwait(false);

            byte[] decrypted = Decrypt(data, out bool wasEncrypted);
            var replacement = new ByteArrayContent(decrypted);
            if (wasEncrypted)
            {
                replacement.Headers.ContentType = new MediaTypeHeaderValue("application/json")
                {
                    CharSet = "utf-8",
                };
            }
            else
            {
                foreach (var header in originalContent.Headers)
                {
                    if (
                        string.Equals(
                            header.Key,
                            "Content-Length",
                            StringComparison.OrdinalIgnoreCase
                        )
                        || string.Equals(
                            header.Key,
                            "Content-Encoding",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        continue;

                    replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            response.Content = replacement;
            originalContent.Dispose();
            return response;
        }
        catch
        {
            originalContent.Dispose();
            response.Dispose();
            throw;
        }
    }

    private byte[] Decrypt(byte[] data, out bool wasEncrypted)
    {
        wasEncrypted = false;
        string? tag = _tagProvider();
        if (string.IsNullOrEmpty(tag))
            return data;

        byte[] tagBytes = Encoding.UTF8.GetBytes(tag);
        if (
            data.Length < tagBytes.Length
            || !data.AsSpan(0, tagBytes.Length).SequenceEqual(tagBytes)
        )
            return data;

        string? key = _keyProvider();
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException("Translation crypto key cannot be empty.");

        byte[] decrypted = Convert.FromBase64String(
            Encoding.UTF8.GetString(data, tagBytes.Length, data.Length - tagBytes.Length)
        );
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        for (int i = 0; i < decrypted.Length; i++)
            decrypted[i] ^= keyBytes[i % keyBytes.Length];

        wasEncrypted = true;
        return decrypted;
    }
}
