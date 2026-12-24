using System.Net;
using MBXDist.Core.Net;

namespace MBXDist.Core.Tests.Net;

public class HttpFeedClientTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbxdist-feed-" + Guid.NewGuid().ToString("N"));

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode, string)> _map;
        public StubHandler(Dictionary<string, (HttpStatusCode, string)> map) => _map = map;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.RequestUri!.AbsoluteUri;
            if (_map.TryGetValue(key, out var v))
                return Task.FromResult(new HttpResponseMessage(v.Item1) { Content = new StringContent(v.Item2) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static HttpFeedClient Client(Dictionary<string, (HttpStatusCode, string)> map)
        => new("http://feed.test/base", new HttpClient(new StubHandler(map)));

    [Fact]
    public async Task GetTextAsync_resolves_relative_and_trims()
    {
        var c = Client(new() { ["http://feed.test/base/latest.txt"] = (HttpStatusCode.OK, "0.5.4.6\n") });
        Assert.Equal("0.5.4.6", await c.GetTextAsync("latest.txt"));
    }

    [Fact]
    public async Task DownloadToAsync_writes_body_to_file()
    {
        var dest = Path.Combine(_dir, "sub", "mb.dll");
        var c = Client(new() { ["http://feed.test/base/core/0.5.4.6/mb.dll"] = (HttpStatusCode.OK, "BINARYBYTES") });
        await c.DownloadToAsync("core/0.5.4.6/mb.dll", dest);
        Assert.Equal("BINARYBYTES", await File.ReadAllTextAsync(dest));
    }

    [Fact]
    public async Task GetTextAsync_throws_on_404()
    {
        var c = Client(new());
        await Assert.ThrowsAsync<HttpRequestException>(() => c.GetTextAsync("missing.txt"));
    }

    [Fact]
    public async Task A_download_stops_at_the_stated_size_and_one_byte_over_fails()
    {
        var dest = Path.Combine(_dir, "mb.dll");
        var c = Client(new() { ["http://feed.test/base/mb.dll"] = (HttpStatusCode.OK, "BINARYBYTES") });
        await c.DownloadToAsync("mb.dll", dest, 11);
        Assert.Equal("BINARYBYTES", await File.ReadAllTextAsync(dest));

        await Assert.ThrowsAsync<InvalidDataException>(() => c.DownloadToAsync("mb.dll", dest, 10));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task A_body_without_a_stated_length_is_cut_off_at_the_limit()
    {
        var dest = Path.Combine(_dir, "mb.dll");
        var c = Body(() => new Drip(1_000_000, TimeSpan.Zero));
        await Assert.ThrowsAsync<InvalidDataException>(() => c.DownloadToAsync("mb.dll", dest, 4096));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task The_marker_read_is_limited()
    {
        var c = Client(new()
        {
            ["http://feed.test/base/latest.txt"] = (HttpStatusCode.OK, new string('1', HttpFeedClient.MaxTextBytes)),
            ["http://feed.test/base/endless.txt"] = (HttpStatusCode.OK, new string('1', HttpFeedClient.MaxTextBytes + 1))
        });
        Assert.Equal(HttpFeedClient.MaxTextBytes, (await c.GetTextAsync("latest.txt")).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => c.GetTextAsync("endless.txt"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Body(() => new Drip(1_000_000, TimeSpan.Zero)).GetTextAsync("latest.txt"));
    }

    [Fact]
    public async Task A_download_that_receives_nothing_is_ended_and_a_slow_one_finishes()
    {
        var dest = Path.Combine(_dir, "mb.dll");
        var silent = Body(() => new Drip(1, Timeout.InfiniteTimeSpan), TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<IOException>(() => silent.DownloadToAsync("mb.dll", dest, 64));
        Assert.False(File.Exists(dest));
        await Assert.ThrowsAsync<IOException>(() => silent.GetTextAsync("latest.txt"));

        // Twelve bytes, each within the limit, take longer in all than the limit.
        var slow = Body(() => new Drip(12, TimeSpan.FromMilliseconds(100)), TimeSpan.FromSeconds(1));
        await slow.DownloadToAsync("mb.dll", dest, 64);
        Assert.Equal(12, new FileInfo(dest).Length);
    }

    [Fact]
    public async Task A_canceled_download_ends_and_leaves_no_file()
    {
        var dest = Path.Combine(_dir, "mb.dll");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var c = Body(() => new Drip(1, Timeout.InfiniteTimeSpan));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.DownloadToAsync("mb.dll", dest, 64, cancel.Token));
        Assert.False(File.Exists(dest));
    }

    private static HttpFeedClient Body(Func<Stream> body, TimeSpan? stall = null)
    {
        var http = new HttpClient(new StreamHandler(body));
        return stall is { } limit
            ? new HttpFeedClient("http://feed.test/base", http) { StallLimit = limit }
            : new HttpFeedClient("http://feed.test/base", http);
    }

    private sealed class StreamHandler(Func<Stream> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body()) });
    }

    // A response body of a set number of bytes with a pause before each one.
    private sealed class Drip(int bytes, TimeSpan gap) : Stream
    {
        private int _left = bytes;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (gap != TimeSpan.Zero) await Task.Delay(gap, cancellationToken);
            if (_left == 0) return 0;
            int count = gap == TimeSpan.Zero ? Math.Min(_left, buffer.Length) : 1;
            buffer.Span[..count].Fill((byte)'x');
            _left -= count;
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
