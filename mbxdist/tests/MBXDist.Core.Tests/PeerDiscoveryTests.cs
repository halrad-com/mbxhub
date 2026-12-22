using System.Net;
using System.Text.Json;
using MBXDist.Core.Net;
using SsdpCore;

namespace MBXDist.Core.Tests;

internal sealed class PeerHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        => Task.FromResult(respond(request));
}

public class PeerDiscoveryTests
{
    private static SsdpDevice Device(int port = 8080, string type = "urn:halrad-com:device:MBXHub:1") =>
        new() { Address = IPAddress.Parse("192.168.44.2"), DeviceType = type, Location = $"http://other.example:{port}/device.xml" };

    private static HubDiscovery Discovery(HttpClient http, params SsdpDevice[] ads) =>
        new(http, _ => Task.FromResult<IReadOnlyList<SsdpDevice>>(ads));

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    private static HttpResponseMessage Ping() => Json(new { data = new { service = "MBXHub" } });

    private static HttpResponseMessage Caps(string id, bool sharing = true, bool summary = false) => Json(new
    {
        name = "Desk", hubId = sharing ? id : null, node = "plugin", version = "1.2",
        capabilities = new[] { sharing ? "peer-distribution" : "rest", summary ? "store-scan-summary" : "player" },
        endpoints = new { distribution = "/distribution/v1/inventory", storeScan = "/autoq/mood-cache/status?view=scan" }
    });

    [Fact]
    public async Task Empty_or_unrelated_scan_contacts_nobody()
    {
        using var http = new HttpClient(new PeerHandler(_ => throw new InvalidOperationException("unexpected HTTP request")));
        Assert.Empty(await Discovery(http).DiscoverAsync(default));
        Assert.Empty(await Discovery(http, Device(type: "other")).DiscoverAsync(default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Discovery(http, Device()).DiscoverAsync(new CancellationToken(true)));
    }

    [Fact]
    public async Task A_new_scan_cancels_the_old_one_and_drops_late_results()
    {
        using var http = new HttpClient(new PeerHandler(_ => throw new InvalidOperationException("unexpected HTTP request")));
        var late = new TaskCompletionSource<IReadOnlyList<SsdpDevice>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var discovery = new HubDiscovery(http, _ => ++attempts == 1
            ? late.Task : Task.FromResult<IReadOnlyList<SsdpDevice>>(Array.Empty<SsdpDevice>()));
        var old = discovery.DiscoverAsync(default);
        Assert.Empty(await discovery.DiscoverAsync(default));
        late.SetResult(new[] { Device() });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
    }

    [Fact]
    public async Task A_restricted_summary_does_not_block_distribution()
    {
        using var http = new HttpClient(new PeerHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/ping" => Ping(),
            "/system/capabilities" => Caps("h", true, true),
            "/system/version" => new(HttpStatusCode.NotFound),
            "/autoq/mood-cache/status" => new(HttpStatusCode.Forbidden),
            _ => throw new InvalidOperationException()
        }));
        var row = Assert.Single(await Discovery(http, Device()).DiscoverAsync(default));
        Assert.True(row.Advertised);
        Assert.Equal("Access required", row.ScanStatus);
        Assert.Null(row.Scan);
    }

    [Fact]
    public async Task Sender_and_port_distinguish_duplicate_names_and_preserve_duplicate_id_conflicts()
    {
        int pings = 0;
        using var http = new HttpClient(new PeerHandler(req =>
        {
            Assert.Equal("192.168.44.2", req.RequestUri!.Host);
            switch (req.RequestUri.AbsolutePath)
            {
                case "/ping": Interlocked.Increment(ref pings); return Ping();
                case "/system/capabilities": return Caps(req.RequestUri.Port == 8082 ? "other" : "duplicate");
                case "/system/version": throw new TaskCanceledException("timed out");
                default: throw new InvalidOperationException("no inventory or summary during this scan");
            }
        }));
        var rows = await Discovery(http, Device(), Device(), Device(8081), Device(8082)).DiscoverAsync(default);
        Assert.Equal(3, pings);
        Assert.Equal(3, rows.Count);
        Assert.Equal(2, rows.Count(row => row.Conflict));
        Assert.All(rows, row =>
        {
            Assert.Equal("Advertised", row.Status);
            Assert.Equal("1.2", row.RunningVersion);
            Assert.True(row.Advertised);
            Assert.Equal(row.HubId == "duplicate", row.Conflict);
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect, "Unavailable")]
    [InlineData(HttpStatusCode.Forbidden, "Access required")]
    [InlineData(HttpStatusCode.Unauthorized, "Access required")]
    [InlineData(HttpStatusCode.NotFound, "Not advertised")]
    public async Task Blocked_or_old_hubs_are_still_listed(HttpStatusCode status, string message)
    {
        using var http = new HttpClient(new PeerHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/ping" => Ping(),
            "/system/capabilities" => new(status),
            "/system/version" => Json(new { data = new { displayVersion = "1.2-EV4", buildId = "1.2-12345678" } }),
            _ => throw new InvalidOperationException()
        }));
        var row = Assert.Single(await Discovery(http, Device()).DiscoverAsync(default));
        Assert.Equal(message, row.Status);
        Assert.Equal("1.2-EV4", row.RunningVersion);
        Assert.False(row.Advertised);
        Assert.Throws<InvalidOperationException>(() => new PeerSource(row));
    }

    [Fact]
    public async Task Unresponsive_device_is_visible_and_never_offers_a_source()
    {
        using var http = new HttpClient(new PeerHandler(_ => throw new TaskCanceledException("timed out")));
        var row = Assert.Single(await Discovery(http, Device()).DiscoverAsync(default));
        Assert.Equal("No response", row.Status);
        Assert.False(row.Advertised);
    }

    private sealed class InlineProgress(Action<DiscoveredHub> report) : IProgress<DiscoveredHub>
    {
        public void Report(DiscoveredHub value) => report(value);
    }

    [Fact]
    public async Task Non_sharing_hub_reports_scan_after_first_display_including_zero_results()
    {
        bool displayed = false;
        using var http = new HttpClient(new PeerHandler(req =>
        {
            switch (req.RequestUri!.PathAndQuery)
            {
                case "/ping": return Ping();
                case "/system/capabilities": return Caps("a", false, true);
                case "/system/version": return Json(new { data = new { version = "1.2.3" } });
                case "/autoq/mood-cache/status?view=scan":
                    Assert.True(displayed);
                    return Json(new { data = new { ready = true, source = "catalog", scannedTracks = 0, totalTracks = 49,
                        publishedGeneration = 17, latestGeneration = 19, scanState = "behind", scanKind = "scan-list", scanFinishedUtc = "2026-01-01T12:00:00Z" } });
                default: throw new InvalidOperationException();
            }
        }));
        var rows = await Discovery(http, Device()).DiscoverAsync(default, new InlineProgress(row => displayed |= row.ScanStatus == "Loading"));
        var row = Assert.Single(rows);
        Assert.Equal("Not advertised", row.Status);
        Assert.Equal("Available", row.ScanStatus);
        Assert.Equal(0L, row.Scan!.ScannedTracks);
        Assert.Equal("Behind", row.Scan.Freshness);
        Assert.Equal("scan-list", row.Scan.ScanKind);
        Assert.NotNull(row.Scan.ScanFinishedUtc);
    }

    [Theory]
    [InlineData(41, 40, "2026-01-01T00:00:00Z")]
    [InlineData(-1, 0, "2026-01-01T00:00:00Z")]
    [InlineData(1, 40, "yesterday")]
    public async Task Invalid_summary_cannot_hide_a_valid_offer(int scannedTracks, int totalTracks, string scanFinishedUtc)
    {
        using var http = new HttpClient(new PeerHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/ping" => Ping(),
            "/system/capabilities" => Caps("h", true, true),
            "/system/version" => new(HttpStatusCode.NotFound),
            "/autoq/mood-cache/status" => Json(new { data = new { ready = true, source = "store", scannedTracks, totalTracks, scanFinishedUtc, scanKind = "scan" } }),
            _ => throw new InvalidOperationException()
        }));
        var row = Assert.Single(await Discovery(http, Device()).DiscoverAsync(default));
        Assert.True(row.Advertised);
        Assert.Null(row.Scan);
        Assert.Equal("Unavailable", row.ScanStatus);
    }
}
