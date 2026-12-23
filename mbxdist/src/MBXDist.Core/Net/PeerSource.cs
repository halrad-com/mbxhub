using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MBXDist.Core.Model;

namespace MBXDist.Core.Net;

public interface IReplicationSource
{
    Task<SourceInventory> ReadInventoryAsync(CancellationToken ct);
    Task StageAsync(string componentId, string snapshotId, string destination, CancellationToken ct);
    /// <summary>The source file's modified date, or null when the source does not report one.</summary>
    DateTime? ModifiedUtc(string componentId) => null;
}

/// <summary>Both sources write only a new private staging file. The installer separately checks the signed image and role.</summary>
internal static class SourceTransfer
{
    internal static async Task CopyAsync(Stream input, string destination, SourceComponent component, CancellationToken ct)
    {
        bool created = false;
        try
        {
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            created = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long remaining = component.Size;
            while (remaining > 0)
            {
                int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
                if (read == 0) throw new InvalidDataException("Incomplete component download.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                remaining -= read;
            }
            if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0
                || Convert.ToHexStringLower(hash.GetHashAndReset()) != component.Sha256)
                throw new InvalidDataException("The file differs from the reviewed inventory. Refresh the source.");
            output.Flush(true);
            Trace.TraceInformation("Staged {0} ({1} bytes).", component.FileName, component.Size);
        }
        catch
        {
            Trace.TraceWarning("Staging interrupted for {0}.", component.FileName);
            if (created) File.Delete(destination);
            throw;
        }
    }
}

internal static class PeerHttp
{
    public const string InventoryPath = "/distribution/v1/inventory";
    public const string ScanPath = "/autoq/mood-cache/status?view=scan";
    public static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, Credentials = null,
        ConnectTimeout = TimeSpan.FromSeconds(2), MaxConnectionsPerServer = 4,
        MaxResponseHeadersLength = 16, PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    });

    // A discovered URL contributes only its port. Never follow a peer-supplied host, scheme or path.
    public static bool IsLocalAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && (bytes[0] is 10 or 127 || (bytes[0] == 192 && bytes[1] == 168)
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 169 && bytes[1] == 254));
    }

    public static async Task<(JsonElement Body, string? ETag)> ReadJsonAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        const int limit = 64 * 1024;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        Trace.WriteLine($"GET {url}", "MBXDist");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"Hub returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Hub response is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        byte[] buffer = new byte[limit + 1];
        int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false,
            cancellationToken: timeout.Token).ConfigureAwait(false);
        if (read > limit) throw new InvalidDataException("Hub response is too large.");
        try
        {
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, read),
                new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid Hub response.");
            return (doc.RootElement.Clone(), response.Headers.ETag?.ToString());
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid Hub JSON.", ex); }
    }
}

public sealed class PeerSource : IReplicationSource
{
    private static readonly JsonSerializerOptions InventoryJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    private readonly HttpClient _http;
    private SourceInventory? _inventory;
    public DiscoveredHub Hub { get; }

    public PeerSource(DiscoveredHub hub) : this(hub, PeerHttp.Client) { }

    internal PeerSource(DiscoveredHub hub, HttpClient http)
    {
        if (!hub.Advertised || !SourceInventory.IsLabel(hub.HubId)
            || !hub.Endpoint.IsAbsoluteUri || hub.Endpoint.Scheme != Uri.UriSchemeHttp
            || hub.Endpoint.Port <= 0 || hub.Endpoint.UserInfo.Length != 0
            || !IPAddress.TryParse(hub.Endpoint.Host, out var address) || !PeerHttp.IsLocalAddress(address))
            throw new InvalidOperationException("Select a Hub advertising Peer Distribution.");
        Hub = hub;
        _http = http;
    }

    public async Task<SourceInventory> ReadInventoryAsync(CancellationToken ct)
    {
        _inventory = null;
        var (body, tag) = await PeerHttp.ReadJsonAsync(_http, new Uri(Hub.Endpoint, PeerHttp.InventoryPath), ct).ConfigureAwait(false);
        // Reject fields that could be silently ignored by JSON binding (including computed local names).
        if (body.TryGetProperty("components", out var records) && records.ValueKind == JsonValueKind.Array)
            foreach (var item in records.EnumerateArray())
                if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Any(p =>
                    p.Name is not ("id" or "version" or "productVersion" or "size" or "sha256")))
                    throw new InvalidDataException("Unexpected component field.");
        SourceInventory inventory;
        try
        {
            inventory = body.Deserialize<SourceInventory>(InventoryJson) ?? throw new InvalidDataException("No inventory returned.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid distribution inventory.", ex); }
        inventory.Validate();
        if (inventory.HubId != Hub.HubId || !SourceInventory.IsLabel(inventory.Name)
            || tag != $"\"{inventory.SnapshotId}\"")
            throw new InvalidDataException("Hub identity or inventory tag changed. Scan again.");
        return _inventory = inventory with { Components = Array.AsReadOnly(inventory.Components.ToArray()) };
    }

    public async Task StageAsync(string componentId, string snapshotId, string destination, CancellationToken ct)
    {
        var component = SourceInventory.Require(_inventory, componentId, snapshotId);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Hub.Endpoint, "/distribution/v1/files/" + component.Id));
        request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{snapshotId}\""));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        Trace.WriteLine($"GET {request.RequestUri}", "MBXDist");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException($"The Hub declined the transfer (HTTP {(int)response.StatusCode}). Refresh the source.");
        if (response.Content.Headers.ContentLength is long length && length != component.Size)
            throw new InvalidDataException("The file size has changed. Refresh the source.");
        await using var incoming = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await SourceTransfer.CopyAsync(incoming, destination, component, timeout.Token).ConfigureAwait(false);
    }
}
