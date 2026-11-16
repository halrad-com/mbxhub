using MBXDist.App;
using MBXDist.Core.Model;
using MBXDist.Core.Verify;
using MBXDist.Core.State;
using MBXDist.Core.Net;
using System.Security.Cryptography;
using System.Text;

namespace MBXDist.Platform.Windows.Tests;

public class ChannelTests
{
    private sealed class Signature : ISignatureCheck
    { public SignatureResult Check(string path) => new(false, null); }

    [Fact]
    public void Selection_is_explicit_and_switch_is_only_valid_for_update()
    {
        Assert.Equal(ReleaseChannel.Preview, CliOptions.Parse(new[] { "check", "--channel", "preview" }).Channel);
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(new[] { "check", "--switch-channel" }));
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(new[] { "update", "--channel", "canary" }));
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(new[] { "update", "--switch-channel" }));
        Assert.True(CliOptions.Parse(new[] { "update", "--channel", "stable", "--switch-channel" }).SwitchChannel);
    }

    [Fact]
    public void Installed_version_lookup_is_independent_of_channel()
    {
        var index = new ReleaseIndex
        {
            Channels = new() {
                [ReleaseChannel.Stable] = new() { Packages = { new() { Id = "app", Version = "1.0" } } },
                [ReleaseChannel.Preview] = new() { Packages = { new() { Id = "app", Version = "2.0" } } } },
            Manifests = { new() { Id = "app", Version = "1.0" }, new() { Id = "app", Version = "2.0" } }
        };
        Assert.Equal("1.0", index.LoadCatalog(ReleaseChannel.Stable).Packages.Single().Version);
        Assert.Equal("2.0", index.LoadManifest("app", "2.0").Version);
        Assert.Throws<InvalidDataException>(() => index.LoadManifest("app", "3.0"));
        index.Manifests.Add(new() { Id = "app", Version = "2.0" });
        Assert.Throws<InvalidDataException>(() => index.LoadManifest("app", "2.0"));
    }

    [Fact]
    public void Missing_channel_does_not_fall_back()
    {
        var index = new ReleaseIndex();
        Assert.Throws<InvalidDataException>(() => index.LoadCatalog(ReleaseChannel.Preview));
    }

    [Fact]
    public void Canceled_folder_selection_preserves_destination()
    {
        var presenter = new InstallerPresenter();
        presenter.SelectFolder(@"C:\MusicBee\Plugins");
        presenter.SelectFolder(null);
        Assert.Equal(@"C:\MusicBee\Plugins", presenter.Destination);
    }

    [Fact]
    public void Downgrade_button_names_the_channel_and_version()
    {
        Assert.Equal("Install Stable v1.0", InstallerPresenter.ActionLabel("2.0", "1.0", ReleaseChannel.Stable));
        Assert.Equal("Update to Preview v2.0", InstallerPresenter.ActionLabel("1.0", "2.0", ReleaseChannel.Preview));
    }
}


public sealed class ChannelLifecycleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbxdist-channels-" + Guid.NewGuid().ToString("N"));
    private string Config => Path.Combine(_dir, "state.json");
    private sealed class Signature : ISignatureCheck { public SignatureResult Check(string path) => new(false, null); }
    private sealed class Feed : IFeedClient
    {
        public bool Offline;
        public Task<string> GetTextAsync(string path, CancellationToken ct = default) => throw new IOException("offline");
        public Task DownloadToAsync(string url, string target, CancellationToken ct = default)
        {
            if (Offline) throw new IOException("offline");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, url.StartsWith("1.0/") ? "stable" : "preview");
            return Task.CompletedTask;
        }
    }
    private readonly Feed _feed = new();
    private readonly DistributionService _service;
    public ChannelLifecycleTests()
    {
        Directory.CreateDirectory(_dir);
        var index = new ReleaseIndex();
        foreach (var (channel, version, bytes) in new[] { (ReleaseChannel.Stable, "1.0", "stable"), (ReleaseChannel.Preview, "2.0", "preview") })
        {
            index.Channels[channel] = new Catalog { Packages = { new() { Id = "app", Version = version } } };
            index.Manifests.Add(new Manifest { Id = "app", Version = version, Resources = {
                new() { Filename = "app.dll", Url = version + "/app.dll", Size = bytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bytes))), Authenticode = false,
                    Target = new() { Root = "musicbee-plugins", Path = "app.dll" } } } });
        }
        _service = new(index, new Signature(), new PinnedThumbprintPolicy(Array.Empty<string>()), _ => _feed);
    }
    private Task<DistributionResult> Run(params string[] args)
    {
        var all = args.Concat(new[] { "--config", Config, "--no-self-update" }).ToArray();
        return _service.RunAsync(CliOptions.Parse(all), all);
    }
    [Fact]
    public async Task Stable_preview_and_explicit_return_share_verification_and_repair()
    {
        Assert.Equal(0, (await Run("update", "app", "--destination", _dir)).ExitCode);
        Assert.Equal("stable", File.ReadAllText(Path.Combine(_dir, "app.dll")));
        Assert.Equal(0, (await Run("update", "app", "--channel", "preview")).ExitCode);
        Assert.Equal(ReleaseChannel.Preview, new StateStore(Config).Load().Channel);
        Assert.Equal(0, (await Run("verify", "--channel", "stable")).ExitCode);
        File.WriteAllText(Path.Combine(_dir, "app.dll"), "bad");
        Assert.Equal(0, (await Run("repair", "--channel", "stable")).ExitCode);
        Assert.Equal("preview", File.ReadAllText(Path.Combine(_dir, "app.dll")));
        Assert.Equal(0, (await Run("update", "app", "--channel", "stable")).ExitCode);
        Assert.Equal("preview", File.ReadAllText(Path.Combine(_dir, "app.dll")));
        Assert.Equal(0, (await Run("update", "app", "--channel", "stable", "--switch-channel")).ExitCode);
        Assert.Equal("stable", File.ReadAllText(Path.Combine(_dir, "app.dll")));
    }
    [Fact]
    public async Task Dry_run_creates_no_state_or_work_files()
    {
        await Run("update", "app", "--destination", _dir, "--channel", "preview", "--dry-run");
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }
    [Fact]
    public async Task Pending_switch_refuses_other_channel_and_resumes_offline()
    {
        await Run("update", "app", "--destination", _dir);
        using (var held = File.Open(Path.Combine(_dir, "app.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            Assert.Equal(20, (await Run("update", "app", "--channel", "preview")).ExitCode);
            Assert.Equal(ReleaseChannel.Preview, new StateStore(Config).Load().PendingChannel);
            await Assert.ThrowsAsync<InvalidDataException>(() => Run("update", "app", "--channel", "stable", "--switch-channel"));
        }
        _feed.Offline = true;
        Assert.Equal(0, (await Run("update", "app")).ExitCode);
        Assert.Null(new StateStore(Config).Load().PendingChannel);
        Assert.Equal("preview", File.ReadAllText(Path.Combine(_dir, "app.dll")));
    }
    [Fact]
    public async Task Interrupted_explicit_downgrade_resumes_without_repeating_permission()
    {
        await Run("update", "app", "--destination", _dir, "--channel", "preview");
        using (var held = File.Open(Path.Combine(_dir, "app.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            Assert.Equal(20, (await Run("update", "app", "--channel", "stable", "--switch-channel")).ExitCode);
        _feed.Offline = true;
        Assert.Equal(0, (await Run("update", "app")).ExitCode);
        Assert.Equal("stable", File.ReadAllText(Path.Combine(_dir, "app.dll")));
        Assert.False(new StateStore(Config).Load().PendingSwitch);
    }
    [Fact]
    public async Task Verified_install_has_no_apply_action()
    {
        await Run("update", "app", "--destination", _dir);
        var plan = await _service.PlanAsync(new("app", ReleaseChannel.Stable, _dir, Config, false));
        Assert.False(plan.HasChanges);
    }
    [Fact]
    public async Task Missing_installed_metadata_is_a_verification_failure()
    {
        await Run("update", "app", "--destination", _dir);
        var store = new StateStore(Config); var state = store.Load(); state.Packages["app"].Version = "9.0"; store.Save(state);
        await Assert.ThrowsAsync<VerificationException>(() => Run("verify"));
    }
    [Fact]
    public async Task Apply_refuses_a_plan_after_state_changes()
    {
        var plan = await _service.PlanAsync(new("app", ReleaseChannel.Stable, _dir, Config, false));
        new StateStore(Config).Save(new LocalState { ClientId = "changed" });
        await Assert.ThrowsAsync<IOException>(() => _service.ApplyAsync(plan));
        Assert.False(File.Exists(Path.Combine(_dir, "app.dll")));
    }
    [Fact]
    public async Task Existing_installation_cannot_silently_move_to_another_folder()
    {
        await Run("update", "app", "--destination", _dir);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("update", "app", "--destination", Path.Combine(_dir, "elsewhere")));
    }
    public void Dispose() => Directory.Delete(_dir, true);
}
