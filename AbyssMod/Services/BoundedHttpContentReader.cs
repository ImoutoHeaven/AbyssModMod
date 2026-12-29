#nullable enable
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AbyssMod.Services;

/// <summary>
/// Reads an HTTP response body while enforcing a strict maximum byte limit,
/// including for chunked responses that omit Content-Length.
/// </summary>
public static class BoundedHttpContentReader
{
    private const int BufferSize = 81920;

    public static async Task<byte[]> ReadAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken = default
    )
    {
        if (content == null)
            throw new ArgumentNullException(nameof(content));
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be positive.");

        if (content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException($"Response body exceeds {maxBytes} bytes.");

        using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var body = new MemoryStream();
        byte[] buffer = new byte[BufferSize];
        long totalBytes = 0;
        int read;
        while (
            (read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false))
            > 0
        )
        {
            totalBytes += read;
            if (totalBytes > maxBytes)
                throw new InvalidDataException($"Response body exceeds {maxBytes} bytes.");
            body.Write(buffer, 0, read);
        }

        return body.ToArray();
    }
}
