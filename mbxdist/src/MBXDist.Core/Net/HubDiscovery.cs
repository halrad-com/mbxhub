using System.Diagnostics;
using System.Net;
using System.Text.Json;
using MBXDist.Core.Model;
using SsdpCore;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MBXDist.Core.Tests")]

namespace MBXDist.Core.Net;

public sealed record StoreScanSummary(bool Ready, string? Source, long? ScannedTracks, long? TotalTracks,
    long? PublishedGeneration, long? LatestGeneration, string? ScanState, string? ScanKind, DateTimeOffset? ScanFinishedUtc)
{
    public string Freshness => ScanState == "scanning" ? "Scanning"
        : !Ready || PublishedGeneration is null || LatestGeneration is null || PublishedGeneration > LatestGeneration
            ? "Unknown" : PublishedGeneration == LatestGeneration ? "Current" : "Behind";
}

public sealed record DiscoveredHub(Uri Endpoint, string Name, string? HubId, string RunningVersion, string? BuildId,
    string Status, bool Advertised, string ScanStatus, StoreScanSummary? Scan, bool Conflict = false)
{
    /// <summary>The host and port this Hub answered from.</summary>
    public string Address => $"{Endpoint.Host}:{Endpoint.Port}";
}

/// <summary>One bounded M-SEARCH, then independent capability, version and optional scan probes.</summary>
public sealed class HubDiscovery
{
    private const string DeviceType = "urn:halrad-com:device:MBXHub:1";
    private const int MaxHubs = 32;
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<IReadOnlyList<SsdpDevice>>> _search;
    private readonly object _gate = new();
    private CancellationTokenSource? _active;

    public HubDiscovery() : this(PeerHttp.Client, SearchAsync) { }

    internal HubDiscovery(HttpClient http, Func<CancellationToken, Task<IReadOnlyList<SsdpDevice>>> search)
    {
        _http = http;
        _search = search;
    }

    private static Uri? Endpoint(SsdpDevice device)
    {
        if (device.DeviceType != DeviceType || device.Address is null || !PeerHttp.IsLocalAddress(device.Address)
            || !Uri.TryCreate(device.Location, UriKind.Absolute, out var location)
            || location.Scheme != Uri.UriSchemeHttp || location.UserInfo.Length != 0 || location.Port <= 0)
            return null;
        return new UriBuilder(Uri.UriSchemeHttp, device.Address.ToString(), location.Port).Uri;
    }

    private static async Task<IReadOnlyList<SsdpDevice>> SearchAsync(CancellationToken ct)
    {
        var devices = new Dictionary<Uri, SsdpDevice>();
        using var scanner = new SsdpClient(localAddress: SsdpClient.GetPreferredLocalAddress());
        scanner.DeviceFound += (_, device) =>
        {
            if (Endpoint(device) is not Uri endpoint) return;
            lock (devices)
                if (devices.Count < MaxHubs) devices.TryAdd(endpoint, device);
        };
        scanner.StartListening();
        scanner.SendSearch(DeviceType, mx: 3);
        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        lock (devices) return devices.Values.ToArray();
    }

    public async Task<IReadOnlyList<DiscoveredHub>> DiscoverAsync(CancellationToken ct, IProgress<DiscoveredHub>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            _active?.Cancel();
            _active = scan;
        }
        try
        {
            Trace.TraceInformation("Searching for MBXHub peers.");
            var devices = await _search(scan.Token).ConfigureAwait(false);
            scan.Token.ThrowIfCancellationRequested();
            var endpoints = devices.Select(Endpoint).OfType<Uri>().Distinct().Take(MaxHubs).ToArray();
            var results = new DiscoveredHub[endpoints.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, endpoints.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = scan.Token },
                async (index, token) =>
                {
                    results[index] = await ProbeAsync(endpoints[index], progress, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    progress?.Report(results[index]);
                }).ConfigureAwait(false);

            // Preserve every endpoint with a copied Hub ID. Only the operator can disambiguate them.
            var duplicateIds = results.Where(row => row.HubId is not null).GroupBy(row => row.HubId, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < results.Length; i++)
            {
                scan.Token.ThrowIfCancellationRequested();
                if (duplicateIds.Contains(results[i].HubId))
                {
                    results[i] = results[i] with { Conflict = true };
                    progress?.Report(results[i]);
                }
            }
            scan.Token.ThrowIfCancellationRequested();
            Trace.TraceInformation("Hub search found {0} endpoints, {1} sharing and {2} conflicting IDs.",
                results.Length, results.Count(row => row.Advertised), duplicateIds.Count);
            return results;
        }
        finally
        {
            lock (_gate) if (_active == scan) _active = null;
        }
    }

    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) ? field : default;

    private static string? Text(JsonElement element, string name)
    {
        var field = Field(element, name);
        return field.ValueKind == JsonValueKind.String && SourceInventory.IsLabel(field.GetString()) ? field.GetString() : null;
    }

    private static bool Offers(JsonElement capabilities, string name) =>
        capabilities.ValueKind == JsonValueKind.Array &&
        capabilities.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.ValueEquals(name));

    private async Task<(JsonElement Body, string? Error)> ProbeJsonAsync(Uri endpoint, string path, CancellationToken ct)
    {
        try
        {
            var (body, _) = await PeerHttp.ReadJsonAsync(_http, new Uri(endpoint, path), ct).ConfigureAwait(false);
            return (body, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (default, "No response"); }
        catch (HttpRequestException ex)
        {
            return (default, ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Access required",
                null or HttpStatusCode.RequestTimeout => "No response",
                HttpStatusCode.NotFound => "Not advertised",
                _ => "Unavailable"
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        { return (default, "Unavailable"); }
    }

    private async Task<DiscoveredHub> ProbeAsync(Uri endpoint, IProgress<DiscoveredHub>? progress, CancellationToken ct)
    {
        var pingTask = ProbeJsonAsync(endpoint, "/ping", ct);
        var capsTask = ProbeJsonAsync(endpoint, "/system/capabilities", ct);
        var versionTask = ProbeJsonAsync(endpoint, "/system/version", ct);
        await Task.WhenAll(pingTask, capsTask, versionTask).ConfigureAwait(false);
        var (ping, pingError) = await pingTask.ConfigureAwait(false);
        var (caps, capsError) = await capsTask.ConfigureAwait(false);
        var version = Field((await versionTask.ConfigureAwait(false)).Body, "data");
        var running = Text(version, "displayVersion") ?? Text(version, "version") ?? Text(caps, "version") ?? "Unknown";
        var name = Text(caps, "name") ?? endpoint.Host;
        var hubId = Text(caps, "hubId");
        var endpoints = Field(caps, "endpoints");
        var capabilities = Field(caps, "capabilities");
        bool identity = Text(Field(ping, "data"), "service") == "MBXHub" && Text(caps, "node") == "plugin";
        bool sharing = Offers(capabilities, "peer-distribution");
        bool advertised = identity && sharing && hubId is not null && Text(endpoints, "distribution") == PeerHttp.InventoryPath;
        bool summary = identity && Offers(capabilities, "store-scan-summary") && Text(endpoints, "storeScan") == PeerHttp.ScanPath;
        string? error = pingError ?? capsError;
        string status = error ?? (!identity || (sharing && !advertised) ? "Unavailable" : advertised ? "Advertised" : "Not advertised");
        var row = new DiscoveredHub(endpoint, name, identity ? hubId : null, running, Text(version, "buildId"), status, advertised,
            summary ? "Loading" : error ?? "Not advertised", null);
        if (!summary) return row;

        ct.ThrowIfCancellationRequested();
        progress?.Report(row);
        var (response, scanError) = await ProbeJsonAsync(endpoint, PeerHttp.ScanPath, ct).ConfigureAwait(false);
        if (scanError is not null) return row with { ScanStatus = scanError };
        var scan = ParseSummary(Field(response, "data"));
        return row with { ScanStatus = scan is null ? "Unavailable" : "Available", Scan = scan };
    }

    private static readonly JsonSerializerOptions SummaryJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static StoreScanSummary? ParseSummary(JsonElement data)
    {
        if (Field(data, "ready").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        try
        {
            var summary = data.Deserialize<StoreScanSummary>(SummaryJson);
            if (summary is null || summary.Source is not (null or "store" or "catalog")
                || summary.ScanState is not (null or "scanning" or "current" or "behind" or "unknown")
                || summary.ScanKind is not (null or "scan" or "scan-list")
                || summary.ScannedTracks < 0 || summary.TotalTracks < 0 || summary.ScannedTracks > summary.TotalTracks
                || summary.PublishedGeneration < 0 || summary.LatestGeneration < 0
                || (summary.Ready && (summary.Source is null || summary.TotalTracks is null || summary.ScannedTracks is null))
                || summary.ScanFinishedUtc > DateTimeOffset.UtcNow.AddMinutes(5))
                return null;
            return summary with
            {
                ScannedTracks = summary.Ready ? summary.ScannedTracks : null,
                TotalTracks = summary.Ready ? summary.TotalTracks : null,
                ScanFinishedUtc = summary.Ready && summary.ScanKind is not null && summary.PublishedGeneration is not null
                    ? summary.ScanFinishedUtc : null
            };
        }
        catch (JsonException) { return null; }
    }
}
