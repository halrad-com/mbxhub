using System.Diagnostics;
using System.Text;

namespace MBXDist.Core.Net;

/// <summary>HTTP feed client. Resolves relative URLs against a base and streams downloads to disk.</summary>
public sealed class HttpFeedClient : IFeedClient
{
    /// <summary>The most text read from the feed. The only text it serves is a version marker of a few characters.</summary>
    public const int MaxTextBytes = 1024;

    private readonly HttpClient _http;
    private readonly Uri _base;

    // A response that delivers nothing for this long is ended. It limits the wait between reads,
    // not the whole transfer, so a slow link still finishes.
    internal TimeSpan StallLimit { get; init; } = TimeSpan.FromSeconds(30);

    public HttpFeedClient(string baseUrl, HttpClient? http = null)
    {
        _base = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
        _http = http ?? new HttpClient();
    }

    public async Task<string> GetTextAsync(string relativeUrl, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(new Uri(_base, relativeUrl), HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        using var text = new MemoryStream();
        await CopyAsync(src, text, MaxTextBytes, ct);
        text.Position = 0;
        using var reader = new StreamReader(text, Encoding.UTF8);
        return reader.ReadToEnd().Trim();
    }

    public Task DownloadToAsync(string relativeUrl, string destPath, CancellationToken ct = default)
        => DownloadToAsync(relativeUrl, destPath, long.MaxValue, ct);

    public async Task DownloadToAsync(string relativeUrl, string destPath, long maxBytes, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var resp = await _http.GetAsync(new Uri(_base, relativeUrl), HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        try
        {
            if (resp.Content.Headers.ContentLength > maxBytes) throw TooLarge(maxBytes);
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(destPath);
            await CopyAsync(src, dst, maxBytes, ct);
        }
        catch
        {
            // A refused or interrupted body leaves no file, partial or from an earlier attempt.
            File.Delete(destPath);
            throw;
        }
    }

    private static InvalidDataException TooLarge(long maxBytes)
    {
        Trace.TraceWarning("Feed response is larger than {0} bytes.", maxBytes);
        return new InvalidDataException("feed response is too large");
    }

    // Stop one byte past the limit, and stop waiting when the feed sends nothing.
    private async Task CopyAsync(Stream source, Stream destination, long maxBytes, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int read;
            stall.CancelAfter(StallLimit);
            try { read = await source.ReadAsync(buffer, stall.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException
                && stall.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                Trace.TraceWarning("Feed sent nothing for {0} after {1} bytes.", StallLimit, total);
                throw new IOException("feed stopped sending data");
            }
            // Time spent writing to disk is not the feed's.
            stall.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) return;
            total += read;
            if (total > maxBytes) throw TooLarge(maxBytes);
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }
}
