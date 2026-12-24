namespace MBXDist.Core.Net;

/// <summary>Fetches feed documents/binaries relative to a base URL.</summary>
public interface IFeedClient
{
    Task<string> GetTextAsync(string relativeUrl, CancellationToken ct = default);
    Task DownloadToAsync(string relativeUrl, string destPath, CancellationToken ct = default);

    /// <summary>Download a body of at most <paramref name="maxBytes"/> bytes. A longer body fails and leaves no file.
    /// A client that cannot limit the body downloads it whole.</summary>
    Task DownloadToAsync(string relativeUrl, string destPath, long maxBytes, CancellationToken ct = default)
        => DownloadToAsync(relativeUrl, destPath, ct);
}
