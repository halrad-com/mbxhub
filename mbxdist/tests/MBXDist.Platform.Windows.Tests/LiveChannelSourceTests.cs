using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MBXDist.App;
using MBXDist.Core.Model;

namespace MBXDist.Platform.Windows.Tests;

public sealed class LiveChannelSourceTests
{
    private const string HubVersion = "0.5.5.5";
    private const string HubStamp = "0.5.5.5-EV5.1+src-60c14fd3.build-6B2E9B30";
    private static readonly DateTime Published = new(2026, 12, 25, 20, 15, 0, DateTimeKind.Utc);
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static SourceComponent FileFor(string id)
    {
        var bytes = Encoding.UTF8.GetBytes(id);
        var (version, stamp) = id switch
        {
            "cast" => ("0.5.4.8", "0.5.4.8+4588880928bd402ce317b80388e286415de55d7e"),
            "go" => ("0.5.5.6", "0.5.5.6-EV1+src-baced123.build-6B300010"),
            _ => (HubVersion, HubStamp)
        };
        return new(id, version, stamp, bytes.Length, Hash(bytes));
    }

    internal static byte[] Bundle(params string[] companions)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var id in new[] { "hub", "shell" }.Concat(companions))
            {
                var entry = zip.CreateEntry(SourceComponent.FileNameFor(id));
                entry.LastWriteTime = new DateTimeOffset(Published);
                using var output = entry.Open();
                output.Write(Encoding.UTF8.GetBytes(id));
            }
        }
        return stream.ToArray();
    }

    internal static JsonObject Channel(byte[] bytes, params string[] companions)
    {
        var components = new JsonObject();
        foreach (var id in companions)
        {
            var file = FileFor(id);
            components[id] = new JsonObject
            {
                ["version"] = file.Version, ["productVersion"] = file.ProductVersion,
                ["size"] = file.Size, ["sha256"] = file.Sha256, ["modifiedUtc"] = Published
            };
        }
        return new JsonObject
        {
            ["version"] = HubVersion, ["stage"] = "EV5.1", ["build"] = "6b2e9b30",
            ["bundle"] = new JsonObject
            {
                ["url"] = "https://mbxhub.com/downloads/rc/Preview.zip",
                ["sha256"] = Hash(bytes), ["size"] = bytes.Length
            },
            ["components"] = components
        };
    }

    internal static LiveRelease Parse(JsonObject channel) => LiveChannelSource.Parse(
        JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, channels = new { preview = channel } }))[ReleaseChannel.Preview];

    // Exercise the real ZIP reader with a substitute for the Windows signature and PE reader.
    internal static SourceComponent ReadSigned(string id, string path)
    {
        Assert.Equal(id, File.ReadAllText(path));
        return FileFor(id);
    }

    [Fact]
    public async Task Signed_companions_can_have_their_own_versions_and_published_times()
    {
        var bytes = Bundle("cast", "go");
        var release = Parse(Channel(bytes, "cast", "go"));
        Assert.True(release.HasCompanions);
        Assert.Null(release.Companion("hub"));
        var source = await LiveChannelSource.FromBundleAsync(release, bytes, ReadSigned, default);
        foreach (var id in new[] { "cast", "go" })
        {
            Assert.Equal(FileFor(id), release.Companion(id));
            Assert.Equal(Published, release.ModifiedUtc(id));
            Assert.Equal(Published, source.ModifiedUtc(id));
            Assert.Contains(FileFor(id), source.Inventory.Components);
        }
    }

    [Fact]
    public async Task Missing_components_node_keeps_the_legacy_version_rules()
    {
        var bytes = Bundle("cast", "go");
        var channel = Channel(bytes);
        channel.Remove("components");
        var release = Parse(channel);
        Assert.False(release.HasCompanions);
        Assert.Null(release.Companion("cast"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LiveChannelSource.FromBundleAsync(release, bytes, ReadSigned, default));
        var source = await LiveChannelSource.FromBundleAsync(release, bytes, (id, path) =>
            ReadSigned(id, path) with { Version = HubVersion, ProductVersion = HubStamp }, default);
        Assert.Equal(4, source.Inventory.Components.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_explicit_inventory_can_omit_unbundled_companions(bool hasCast)
    {
        string[] roles = hasCast ? ["cast"] : [];
        var bytes = Bundle(roles);
        var release = Parse(Channel(bytes, roles));
        Assert.True(release.HasCompanions);
        Assert.Null(release.Companion("go"));
        var source = await LiveChannelSource.FromBundleAsync(release, bytes, ReadSigned, default);
        Assert.Equal(2 + roles.Length, source.Inventory.Components.Count);
    }

    [Theory]
    [InlineData("version", "1.2.3")]
    [InlineData("version", "0.5.05.1")]
    [InlineData("productVersion", "")]
    [InlineData("productVersion", "x\ny")]
    [InlineData("sha256", "bad")]
    [InlineData("sha256", "0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("sha256", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("modifiedUtc", "2026-12-25T20:15:00")]
    [InlineData("modifiedUtc", "1970-01-01T00:00:00Z")]
    [InlineData("url", "https://example.invalid/a.exe")]
    public void Invalid_file_descriptions_cannot_be_offered(string key, string value)
    {
        var channel = Channel(Bundle("go"), "go");
        channel["components"]!["go"]![key] = value;
        Assert.Throws<InvalidDataException>(() => Parse(channel));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"go\":null}")]
    [InlineData("{\"hub\":{}}")]
    [InlineData("{\"Cast\":{}}")]
    [InlineData("{\"cast\":{}}")]
    public void Invalid_inventory_cannot_fall_back_to_legacy(string payload)
    {
        var channel = Channel(Bundle());
        channel["components"] = JsonNode.Parse(payload);
        Assert.Throws<InvalidDataException>(() => Parse(channel));
    }

    [Fact]
    public async Task Advertised_roles_must_match_the_verified_archive_exactly()
    {
        var bytes = Bundle("cast");
        foreach (var channel in new[] { Channel(bytes), Channel(bytes, "cast", "go") })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                LiveChannelSource.FromBundleAsync(Parse(channel), bytes, ReadSigned, default));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("productVersion")]
    [InlineData("size")]
    [InlineData("sha256")]
    public async Task Signed_file_must_match_all_advertised_identity_fields(string field)
    {
        var bytes = Bundle("go");
        var channel = Channel(bytes, "go");
        var item = channel["components"]!["go"]!;
        item[field] = field switch
        {
            "version" => "1.2.3.4", "productVersion" => HubStamp,
            "size" => 12, _ => new string('a', 64)
        };
        var release = Parse(channel);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LiveChannelSource.FromBundleAsync(release, bytes, ReadSigned, default));
    }

    [Fact]
    public async Task Companion_metadata_does_not_override_bundle_digest_or_publisher_checks()
    {
        var bytes = Bundle("go");
        var release = Parse(Channel(bytes, "go"));
        await Assert.ThrowsAsync<InvalidDataException>(() => LiveChannelSource.FromBundleAsync(release, bytes,
            (id, path) => id == "go" ? throw new InvalidDataException("Untrusted") : ReadSigned(id, path), default));
        bytes[^1] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LiveChannelSource.FromBundleAsync(release, bytes, (_, _) => throw new InvalidOperationException(), default));
    }
}
