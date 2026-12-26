using MBXDist.App;
using MBXDist.Core.Model;
using static MBXDist.Platform.Windows.Tests.LiveChannelSourceTests;
using Pick = MBXDist.App.ThreeWaySource.Selection;

namespace MBXDist.Platform.Windows.Tests;

public sealed class OnlineCompanionTests
{
    private static readonly DateTime Published = new(2026, 12, 25, 20, 15, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("cast")]
    [InlineData("go")]
    public void Compares_the_file_itself_and_keeps_newer_installs(string id)
    {
        var offer = FileFor(id);
        var old = offer with { Version = "0.1.0.0", ProductVersion = "0.1.0.0", Sha256 = new string('2', 64) };
        var newer = old with { Version = "1.0.0.0", ProductVersion = "1.0.0.0", Sha256 = new string('5', 64) };
        var changed = offer with { Sha256 = new string('3', 64) };
        (string Action, Pick? Pick) Decide(SourceComponent? file, SourceComponent? package = null) =>
            OnlineReview.CompareCompanion(new(file, Published.AddDays(-1)), package, null, offer, Published);

        Assert.Equal(("Up to date", (Pick?)null), Decide(offer));
        Assert.Equal(("Download", new Pick(offer, false)), Decide(null));
        Assert.Equal(("Download", new Pick(offer, false)), Decide(old));
        Assert.Equal(("Installed version is newer", (Pick?)null), Decide(newer));
        Assert.Equal(("Hash mismatch", (Pick?)null), Decide(changed, changed));
        Assert.Equal(("Copy from package", new Pick(offer, true)), Decide(old, offer));
        Assert.Equal(("Copy from package", new Pick(newer, true)), Decide(old, newer));
        Assert.Equal(("Cannot read file", (Pick?)null),
            OnlineReview.CompareCompanion(new(null, null, "Cannot read file"), null, null, offer, Published));
    }

    [Fact]
    public void Cast_uses_published_time_when_commit_ids_have_no_build_order()
    {
        var offer = FileFor("cast");
        var installed = offer with { ProductVersion = offer.Version + "+abcdef", Sha256 = new string('4', 64) };
        var earlier = new DiskFile(installed, Published.AddDays(-1));
        Assert.Equal("Download", OnlineReview.CompareCompanion(earlier, null, null, offer, Published).Action);
        Assert.Null(OnlineReview.CompareCompanion(earlier, null, null, offer, Published.AddDays(-2)).Pick);
        Assert.Null(OnlineReview.CompareCompanion(earlier, null, null, offer, earlier.Modified).Pick);
        Assert.Null(OnlineReview.CompareCompanion(earlier, null, null, null, null).Pick);
    }

    [Theory]
    [InlineData("cast")]
    [InlineData("go")]
    public async Task Missing_companion_alone_uses_the_verified_zip_without_changing_the_pair(string id)
    {
        var bytes = Bundle("cast", "go");
        var release = Parse(Channel(bytes, "cast", "go"));
        var disk = SourceComponent.Ids.ToDictionary(role => role,
            role => new DiskFile(role == id ? null : FileFor(role), Published));
        var picks = new List<Pick>();
        foreach (var role in new[] { "cast", "go" })
        {
            var decision = OnlineReview.CompareCompanion(disk[role], null, null,
                release.Companion(role), release.ModifiedUtc(role));
            if (decision.Pick is not null) picks.Add(decision.Pick);
        }
        var review = new OnlineReview(release, false, null, null, null, picks, disk, "", new(), null, false, "");
        Assert.Same(release, review.Download);
        var live = await LiveChannelSource.FromBundleAsync(release, bytes, ReadSigned, default);
        var source = review.Resolve(live);
        Assert.Null(source.Channel);
        Assert.Equal(FileFor(id), Assert.Single(source.Inventory.Components));
        Assert.Equal(Published, source.ModifiedUtc(id));
        var dir = Directory.CreateTempSubdirectory("mbxdist-component-");
        try
        {
            var path = Path.Combine(dir.FullName, SourceComponent.FileNameFor(id));
            await source.StageAsync(id, source.Inventory.SnapshotId, path, default);
            Assert.Equal(id, File.ReadAllText(path));
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await source.StageAsync("hub", source.Inventory.SnapshotId, path, default));
        }
        finally { dir.Delete(true); }
        Assert.Null((review with { Changes = [] }).Download);
        Assert.Null((review with { Changes = [new(FileFor(id), true)] }).Download);
        Assert.Null((review with { Changes = [new(FileFor("go") with { Id = "truedat" }, false)] }).Download);
    }

    [Fact]
    public async Task Updating_Hub_does_not_add_an_already_selected_companion_twice()
    {
        var bytes = Bundle("cast", "go");
        var release = Parse(Channel(bytes, "cast", "go"));
        var live = await LiveChannelSource.FromBundleAsync(release, bytes, ReadSigned, default);
        var disk = SourceComponent.Ids.ToDictionary(id => id, id => new DiskFile(null, null));
        var review = new OnlineReview(release, true, null, null, null,
            [new(FileFor("cast"), false), new(FileFor("go"), false)], disk, "", new(), release.Channel, false, "");
        var source = review.Resolve(live);
        Assert.Equal(release.Channel, source.Channel);
        Assert.Equal(new[] { "cast", "go", "hub", "shell" }, source.Inventory.Components.Select(f => f.Id).Order());
    }

    [Fact]
    public async Task A_channel_switch_discovers_the_advertised_companions_in_the_download()
    {
        var bytes = Bundle("cast");
        var release = Parse(Channel(bytes, "cast"));
        var live = await LiveChannelSource.FromBundleAsync(release, bytes, ReadSigned, default);
        var disk = SourceComponent.Ids.ToDictionary(id => id, _ => new DiskFile(null, null));
        var review = new OnlineReview(release, true, null, null, null, [], disk, "", new(), release.Channel, false, "");
        var selected = review.Resolve(live, switching: true).Inventory.Components;
        Assert.Contains(FileFor("cast"), selected);
        Assert.DoesNotContain(selected, c => c.Id == "go");
    }

    [Fact]
    public async Task An_old_channel_list_still_discovers_companions_in_the_zip()
    {
        var bytes = Bundle("cast", "go");
        var channel = Channel(bytes);
        channel.Remove("components");
        var release = Parse(channel);
        var hub = FileFor("hub");
        var live = await LiveChannelSource.FromBundleAsync(release, bytes, (id, path) =>
            ReadSigned(id, path) with { Version = hub.Version, ProductVersion = hub.ProductVersion }, default);
        var disk = SourceComponent.Ids.ToDictionary(id => id, _ => new DiskFile(null, null));
        var review = new OnlineReview(release, true, null, null, null, [], disk, "", new(), release.Channel, false, "");
        Assert.Equal(4, review.Resolve(live).Inventory.Components.Count);
    }
}
