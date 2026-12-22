using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using MBXDist.Core.Model;
using MBXDist.Core.Net;

namespace MBXDist.Core.Tests;

public class SourceInventoryTests : IDisposable
{
    private static readonly string Snapshot = new('a', 64);
    private static readonly string Digest = Convert.ToHexStringLower(SHA256.HashData("abc"u8));
    private static readonly DiscoveredHub Hub = new(new Uri("http://192.168.12.30:8080"), "Office", "hub-id",
        "1.2", null, "Advertised", true, "Not advertised", null);

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("mbxdist-source-");
    private string At(string name) => Path.Combine(_temp.FullName, name);

    [Fact]
    public void Selection_accepts_the_build_root_or_its_publish_folder_without_mixing_the_two()
    {
        var publish = Directory.CreateDirectory(At("publish")).FullName;
        File.WriteAllText(Path.Combine(publish, "mb_MBXHub.dll"), "hub");
        File.WriteAllText(Path.Combine(publish, "MBXHub.exe"), "shell");
        Assert.Equal(publish, FolderSource.FromSelection(_temp.FullName).Root);
        Assert.Equal(publish, FolderSource.FromSelection(publish).Root);
        Assert.Equal(_temp.FullName, new FolderSource(_temp.FullName).Root);
        File.WriteAllText(At("MBXHub.exe.pending"), "pending");
        Assert.Equal(_temp.FullName, FolderSource.FromSelection(_temp.FullName).Root);
        File.WriteAllText(At("mb_MBXHub.dll"), "incomplete");
        Assert.Equal(_temp.FullName, FolderSource.FromSelection(_temp.FullName).Root);
    }

    [Fact]
    public void Missing_source_or_unrelated_directory_explains_what_to_choose()
    {
        Assert.Throws<DirectoryNotFoundException>(() => FolderSource.FromSelection(At("offline")));
        Directory.CreateDirectory(At("other"));
        File.WriteAllText(At("other/mb_MBXHub.dll"), "hub");
        var error = Assert.Throws<InvalidDataException>(() => FolderSource.FromSelection(_temp.FullName));
        Assert.Contains("publish", error.Message);
        Assert.Contains("MBXHub.exe", error.Message);
    }

    private static string Offer() => JsonSerializer.Serialize(new
    {
        schemaVersion = 1, hubId = Hub.HubId, name = Hub.Name, snapshotId = Snapshot,
        components = new[] { "hub", "shell" }.Select(id => new { id, version = "2.0", productVersion = "2.0-EV1", size = 3, sha256 = Digest })
    });

    private static HttpResponseMessage Inventory(string body, string? tag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        response.Headers.ETag = new EntityTagHeaderValue($"\"{tag ?? Snapshot}\"");
        return response;
    }

    [Fact]
    public async Task Rejects_untrusted_paths_roles_hashes_duplicate_ids_oversize_mixed_builds_and_wrong_hub()
    {
        foreach (var invalid in new[]
        {
            Offer().Replace("\"shell\"", "\"hub\""),
            Offer().Replace("\"shell\"", "\"util\""),
            Offer().Replace("\"shell\"", "\"shell\",\"path\":\"other\""),
            Offer().Replace("\"shell\"", "\"shell\",\"authenticode\":false"),
            Offer().Replace("\"shell\"", "\"shell\",\"id\":\"shell\""),
            Offer().Replace("\"size\":3", "\"size\":9223372036854775807"),
            Offer().Replace("\"size\":3", "\"size\":0"),
            Offer().Replace(Digest, "123"),
            Offer().Replace("hub-id", "another"),
            Offer().Replace("\"schemaVersion\":1,", ""),
            Offer().Replace("\"id\":\"shell\",\"version\":\"2.0\",\"productVersion\":\"2.0-EV1\"", "\"id\":\"shell\",\"version\":\"2.0\",\"productVersion\":\"2.0-EV2\"")
        })
        {
            Assert.NotEqual(Offer(), invalid);
            using var http = new HttpClient(new PeerHandler(_ => Inventory(invalid)));
            await Assert.ThrowsAsync<InvalidDataException>(() => new PeerSource(Hub, http).ReadInventoryAsync(default));
        }
    }

    [Fact]
    public async Task Etag_identifies_the_reviewed_snapshot()
    {
        using var wrong = new HttpClient(new PeerHandler(_ => Inventory(Offer(), new string('b', 64))));
        await Assert.ThrowsAsync<InvalidDataException>(() => new PeerSource(Hub, wrong).ReadInventoryAsync(default));
        using var http = new HttpClient(new PeerHandler(req =>
        {
            Assert.Equal("192.168.12.30", req.RequestUri!.Host);
            if (req.RequestUri.AbsolutePath == "/distribution/v1/inventory") return Inventory(Offer());
            Assert.Equal("/distribution/v1/files/hub", req.RequestUri.AbsolutePath);
            Assert.Equal($"\"{Snapshot}\"", Assert.Single(req.Headers.IfMatch).Tag);
            return new(HttpStatusCode.OK) { Content = new StringContent("abc") };
        }));
        var source = new PeerSource(Hub, http);
        var offer = await source.ReadInventoryAsync(default);
        await source.StageAsync("hub", offer.SnapshotId, At("received"), default);
        Assert.Equal("abc", File.ReadAllText(At("received")));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.StageAsync("go", Snapshot, At("other"), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.StageAsync("hub", "old", At("other"), default));
    }

    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed, "abc")]
    [InlineData(HttpStatusCode.Redirect, "abc")]
    [InlineData(HttpStatusCode.OK, "abcd")]
    [InlineData(HttpStatusCode.OK, "ab")]
    [InlineData(HttpStatusCode.OK, "bad")]
    public async Task Invalid_or_stale_transfers_leave_no_file(HttpStatusCode status, string payload)
    {
        using var http = new HttpClient(new PeerHandler(req => req.RequestUri!.AbsolutePath.EndsWith("inventory")
            ? Inventory(Offer()) : new(status) { Content = new StringContent(payload) }));
        var source = new PeerSource(Hub, http);
        await source.ReadInventoryAsync(default);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.StageAsync("shell", Snapshot, At("received"), default));
        Assert.False(File.Exists(At("received")));
    }

    [Fact]
    public async Task Folder_uses_only_explicit_fixed_files_and_refuses_source_changes()
    {
        Assert.Throws<ArgumentException>(() => new FolderSource("relative"));
        File.WriteAllText(At("unrelated.txt"), "untouched");
        File.Copy(typeof(SourceInventoryTests).Assembly.Location, At("mb_MBXHub.dll"));
        var source = new FolderSource(_temp.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadInventoryAsync(default));
        File.Copy(typeof(SourceInventoryTests).Assembly.Location, At("MBXHub.exe"));
        var offer = await source.ReadInventoryAsync(default);
        Assert.Equal(2, offer.Components.Count);
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(At("mb_MBXHub.dll"));
        var numeric = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        Assert.All(offer.Components, file => Assert.Equal(numeric.ToString(), file.Version));
        await source.StageAsync("hub", offer.SnapshotId, At("received"), default);
        Assert.Equal(File.ReadAllBytes(At("mb_MBXHub.dll")), File.ReadAllBytes(At("received")));
        File.AppendAllText(At("MBXHub.exe"), "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => source.StageAsync("shell", offer.SnapshotId, At("changed"), default));
        Assert.False(File.Exists(At("changed")));
    }

    public void Dispose() => _temp.Delete(true);
}
