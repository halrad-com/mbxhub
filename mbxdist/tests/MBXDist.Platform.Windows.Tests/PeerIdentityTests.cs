using MBXDist.App;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.State;
using MBXDist.Core.Verify;
namespace MBXDist.Platform.Windows.Tests;

public sealed class PeerIdentityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mbxdist-identity-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData("hub", "MBXHub", "mb_MBXHub.dll")]
    [InlineData("shell", "MBXHub", "MBXHub.dll")]
    [InlineData("cast", "MBXCast", "mb_MBXCast.dll")]
    [InlineData("go", "MBXGO", "mbxgo.dll")]
    public void Role_uses_signed_original_filename(string id, string product, string original)
    {
        Assert.True(ComponentIdentity.Matches(id, product, original));
        Assert.False(ComponentIdentity.Matches(id, product, "Other.dll"));
        Assert.False(ComponentIdentity.Matches(id, "Another product", original));
    }

    private sealed class Fixed(SignatureResult found) : ISignatureCheck
    {
        public SignatureResult Check(string filePath) => found;
    }

    private const string Pin = "ABCD";
    private static readonly SignatureResult Unsigned = new(false, null), Halrad = new(true, Pin),
        Other = new(true, "EEEE"), Broken = new(false, Pin);

    private static ComponentIdentity Reader(SignatureResult found) => new(new Fixed(found), new PinnedThumbprintPolicy([Pin]));

    // This test assembly is a real program that is not the Hub, so it only gets past the signature rule.
    private static string NotTheHub => typeof(PeerIdentityTests).Assembly.Location;
    private const string PastTheSignature = "unexpected product";

    // A helper carries no version resource, so any file stands in for one.
    private string Helper(string name = "ffmpeg.exe")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "third party");
        return path;
    }

    [Fact]
    public void Pinned_signer_alone_does_not_authorize_a_different_binary()
    {
        var error = Assert.Throws<InvalidDataException>(() => Reader(Halrad).Read("hub", NotTheHub));
        Assert.Contains(PastTheSignature, error.Message);
    }

    [Fact]
    public void Strict_takes_a_third_party_file_and_says_it_is_not_signed()
    {
        var (file, signature) = Reader(Unsigned).ReadOffered("ffmpeg", Helper(), folder: true, strict: true);
        Assert.Equal("ffmpeg", file.Id);
        Assert.Equal(SignatureState.NotSigned, signature);
    }

    [Theory]
    [InlineData(true, "EEEE", SignatureState.OtherPublisher)]
    [InlineData(false, "EEEE", SignatureState.NotValid)]
    [InlineData(true, Pin, SignatureState.Halrad)]
    public void A_third_party_file_is_taken_whatever_its_signature(bool trusted, string signer, SignatureState expected)
    {
        var reader = Reader(new SignatureResult(trusted, signer));
        foreach (bool strict in new[] { false, true })
            Assert.Equal(expected, reader.ReadOffered("essentia", Helper("essentia.exe"), folder: true, strict).Signature);
    }

    [Fact]
    public void Strict_refuses_a_HALRAD_program_that_is_not_signed_by_HALRAD()
    {
        foreach (var found in new[] { Unsigned, Other, Broken })
        {
            var error = Assert.Throws<InvalidDataException>(() =>
                Reader(found).ReadOffered("hub", NotTheHub, folder: true, strict: true));
            Assert.Contains("not signed by HALRAD", error.Message);
        }
    }

    [Fact]
    public void A_folder_without_strict_takes_an_unsigned_HALRAD_program()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            Reader(Unsigned).ReadOffered("hub", NotTheHub, folder: true, strict: false));
        Assert.Contains(PastTheSignature, error.Message);
    }

    [Fact]
    public void A_folder_refuses_a_HALRAD_program_whose_signature_is_not_HALRADs_or_not_valid()
    {
        foreach (var found in new[] { Other, Broken })
        {
            var error = Assert.Throws<InvalidDataException>(() =>
                Reader(found).ReadOffered("hub", NotTheHub, folder: true, strict: false));
            Assert.Contains("signature that is not valid", error.Message);
            Assert.Throws<InvalidDataException>(() => Reader(found).ReadFromFolder("hub", NotTheHub));
        }
    }

    [Fact]
    public void Another_PC_must_send_HALRAD_programs_signed_by_HALRAD()
    {
        foreach (var found in new[] { Unsigned, Other, Broken })
        {
            var error = Assert.Throws<InvalidDataException>(() => Reader(found).Read("hub", NotTheHub));
            Assert.Contains("not signed by HALRAD", error.Message);
        }
    }

    [Fact]
    public void An_installed_file_is_read_without_reading_its_signature()
    {
        var reader = new ComponentIdentity(new NoCheck(), new PinnedThumbprintPolicy([Pin]));
        Assert.Equal("ffmpeg", reader.ReadInstalled("ffmpeg", Helper()).Id);
        Assert.Equal("ffmpeg", reader.ReadFromFolder("ffmpeg", Helper()).Id);
    }

    private sealed class NoCheck : ISignatureCheck
    {
        public SignatureResult Check(string filePath) => throw new InvalidOperationException("Unexpected signature read.");
    }

    [Fact]
    public async Task A_strict_folder_offers_the_TrueDat_helpers_and_its_review_says_they_are_not_signed()
    {
        var (_, _, _, source, inventory, plan) = await PlanStrictHelperFolder();
        Assert.Equal(SourceComponent.HelperIds.Order(), inventory.Components.Select(file => file.Id).Order());
        Assert.All(SourceComponent.HelperIds, id => Assert.Equal(SignatureState.NotSigned, source.SignatureOf(id)));

        var offered = plan.Items.Where(item => item.Selected).ToArray();
        Assert.Equal(SourceComponent.HelperIds.Count, offered.Length);
        Assert.All(offered, item => Assert.Equal(SignatureState.NotSigned, item.Signature));
        Assert.All(offered, item => Assert.EndsWith("\nNot signed", InstallerPresenter.WithSignature("build", item)));
    }

    [Fact]
    public async Task The_review_that_finishes_a_pending_update_names_the_signature_of_each_copy_it_holds()
    {
        var (service, config, plugins, _, _, plan) = await PlanStrictHelperFolder();
        var state = new LocalState { TargetRoots = { ["musicbee-plugins"] = plugins } };
        state.Replication = plan.Intent with { Pending = true };
        new StateStore(config).Save(state);

        // Nothing was copied yet, so there is no file whose signature could be read.
        Assert.All(service.ReviewPending(config).Items, item => Assert.Null(item.Signature));

        foreach (var file in plan.Intent.Components)
        {
            var cache = Directory.CreateDirectory(Path.Combine(config + ".work", "replication", file.Sha256));
            File.WriteAllText(Path.Combine(cache.FullName, file.FileName), "third party " + file.Id);
        }
        var review = service.ReviewPending(config);
        Assert.Equal(SourceComponent.HelperIds.Count, review.Items.Count);
        Assert.All(review.Items, item => Assert.Equal(SignatureState.NotSigned, item.Signature));
    }

    // The review may only name the signature of a copy the install would use: one that is the recorded build.
    [Fact]
    public async Task The_review_names_no_signature_for_a_copy_that_is_not_the_recorded_build()
    {
        var (_, config, plugins, _, _, plan) = await PlanStrictHelperFolder();
        var state = new LocalState { TargetRoots = { ["musicbee-plugins"] = plugins } };
        state.Replication = plan.Intent with { Pending = true };
        new StateStore(config).Save(state);
        var read = new Recording(Unsigned);
        var service = new DistributionService(new ReleaseIndex(), read, new PinnedThumbprintPolicy([Pin]),
            _ => throw new InvalidOperationException("No public network calls expected."));

        // A cached copy with other bytes than the recorded build: the install rejects it.
        foreach (var file in plan.Intent.Components)
        {
            var cache = Directory.CreateDirectory(Path.Combine(config + ".work", "replication", file.Sha256));
            File.WriteAllText(Path.Combine(cache.FullName, file.FileName), "not the recorded build");
        }
        Assert.All(service.ReviewPending(config).Items, item => Assert.Null(item.Signature));
        Assert.Empty(read.Paths);

        // The pending file beside the target is the recorded build, so its signature is the one named.
        var one = plan.Intent.Components[0];
        var target = Path.Combine(plan.Intent.FolderFor(one.Id), one.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target + ".pending", "third party " + one.Id);
        var review = service.ReviewPending(config);
        Assert.Equal(SignatureState.NotSigned, review.Items.Single(item => item.Id == one.Id).Signature);
        Assert.Equal([target + ".pending"], read.Paths);
        Assert.All(review.Items.Where(item => item.Id != one.Id), item => Assert.Null(item.Signature));
    }

    private sealed class Recording(SignatureResult result) : ISignatureCheck
    {
        public List<string> Paths { get; } = [];
        public SignatureResult Check(string filePath) { Paths.Add(filePath); return result; }
    }

    private async Task<(DistributionService Service, string Config, string Plugins, FolderSource Source, SourceInventory Inventory, ReplicationPlan Plan)> PlanStrictHelperFolder()
    {
        var config = Path.Combine(_dir, "state.json");
        var plugins = Directory.CreateDirectory(Path.Combine(_dir, "MusicBee", "Plugins")).FullName;
        using (var stream = typeof(InstallManifest).Assembly.GetManifestResourceStream("MBXDist.Core.mbxhub.manifest.json"))
        {
            var template = System.Text.Json.JsonSerializer.Deserialize<Manifest>(stream!, FeedJson.Options)!;
            template.Strict = true;
            File.WriteAllText(config + ".manifest.json", System.Text.Json.JsonSerializer.Serialize(template, FeedJson.Options));
        }
        var layout = InstallManifest.Load(config);
        Assert.True(layout.Strict);

        var build = Directory.CreateDirectory(Path.Combine(_dir, "Build", "truedat"));
        foreach (var id in SourceComponent.HelperIds)
            File.WriteAllText(Path.Combine(build.FullName, SourceComponent.FileNameFor(id)), "third party " + id);
        var source = new FolderSource(build.Parent!.FullName, layout) { IncludeTrueDat = true };
        var service = new DistributionService(new ReleaseIndex(), new Fixed(Unsigned), new PinnedThumbprintPolicy([Pin]),
            _ => throw new InvalidOperationException("No public network calls expected."));
        service.VerifyFolderFiles(source);

        var inventory = await source.ReadInventoryAsync(default);
        var plan = service.PlanReplication(config, plugins, source, inventory, false, false,
            new ComponentFolders { Layout = layout }, true, false, new Dictionary<string, string>(source.Unavailable));
        return (service, config, plugins, source, inventory, plan);
    }

    [Fact]
    public void The_review_names_each_signature_and_says_nothing_for_a_file_it_has_not_read()
    {
        Assert.Equal("Signed by HALRAD", InstallerPresenter.SignatureLabel(SignatureState.Halrad));
        Assert.Equal("Not signed", InstallerPresenter.SignatureLabel(SignatureState.NotSigned));
        Assert.Equal("Signed by another publisher", InstallerPresenter.SignatureLabel(SignatureState.OtherPublisher));
        Assert.Equal("Signature not valid", InstallerPresenter.SignatureLabel(SignatureState.NotValid));
        Assert.Null(InstallerPresenter.SignatureLabel(null));
        Assert.Equal("build", InstallerPresenter.WithSignature("build", new("hub", "Absent", "1", "Install", true)));
        Assert.Equal("build", InstallerPresenter.WithSignature("build", null));
    }
}
