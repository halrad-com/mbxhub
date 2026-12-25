using System.Security.Cryptography;
using System.Text;
using MBXDist.App;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.State;
using MBXDist.Core.Verify;

namespace MBXDist.Platform.Windows.Tests;

public sealed class PeerLifecycleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbxdist-pull-" + Guid.NewGuid().ToString("N"));
    private string Config => Path.Combine(_dir, "state.json");
    private string Plugins => Path.Combine(_dir, "Plugins");
    private string Target(string id) => Path.Combine(Plugins, SourceComponent.FileNameFor(id));
    private readonly Source _source = new();

    public PeerLifecycleTests() => Directory.CreateDirectory(Plugins);
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class NoWindowsTrust : ISignatureCheck
    {
        public SignatureResult Check(string filePath) => throw new InvalidOperationException("Unexpected Windows trust call.");
    }

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static SourceComponent Record(string id, string build)
    {
        var bytes = id + ":" + build;
        return new(id, "0.5.5.5", "0.5.5.5-EV4+src-a.build-" + build, Encoding.UTF8.GetByteCount(bytes), Digest(bytes));
    }

    private static SourceComponent Inspect(string id, string path)
    {
        var parts = File.ReadAllText(path).Split(':');
        if (parts.Length != 2 || parts[0] != id) throw new InvalidDataException("Wrong role.");
        return Record(id, parts[1]);
    }

    private readonly DistributionService _service = new(new ReleaseIndex(), new NoWindowsTrust(),
        new PinnedThumbprintPolicy([]), _ => throw new InvalidOperationException("No public network calls expected."))
    { FixtureReader = Inspect };

    private sealed class Source : IReplicationSource
    {
        public string Build = "A";
        public bool Offline;
        public bool CorruptLast;
        public bool ChangeAfterDownload;
        public Action? LastStaged;
        public bool OfferCast;
        public SourceInventory Inventory => new("test-hub", "Studio", Digest(Build), OfferCast
            ? [Record("hub", Build), Record("shell", Build), Record("cast", Build)]
            : [Record("hub", Build), Record("shell", Build)]);
        public Task<SourceInventory> ReadInventoryAsync(CancellationToken ct)
            => Offline ? throw new IOException("Offline") : Task.FromResult(Inventory);

        public Task StageAsync(string componentId, string snapshotId, string destination, CancellationToken ct)
        {
            Assert.Equal(Inventory.SnapshotId, snapshotId);
            Assert.False(File.Exists(destination));
            var role = componentId == "shell" && CorruptLast ? "hub" : componentId;
            File.WriteAllText(destination, role + ":" + Build);
            if (componentId == "shell")
            {
                LastStaged?.Invoke();
                if (ChangeAfterDownload) Build = "B";
            }
            return Task.CompletedTask;
        }
    }

    private ReplicationPlan Review(bool cast = false) =>
        _service.PlanReplication(Config, Plugins, _source, _source.Inventory, cast, false);
    private Task<DistributionResult> Run(params string[] words)
    {
        string[] args = [.. words, "--config", Config, "--no-self-update"];
        return _service.RunAsync(CliOptions.Parse(args), args);
    }

    [Fact]
    public async Task Manifest_layout_is_local_and_offline_repair_keeps_the_reviewed_path()
    {
        using var stream = typeof(InstallManifest).Assembly.GetManifestResourceStream("MBXDist.Core.mbxhub.manifest.json");
        var template = System.Text.Json.JsonSerializer.Deserialize<Manifest>(stream!, FeedJson.Options)!;
        var path = Config + ".manifest.json";
        void Save() => File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(template, FeedJson.Options));
        var cast = template.Resources.Single(r => r.Role == "cast");
        cast.Target.Path = "Custom/mb_MBXCast.dll";
        template.SourceFolder = "Build";
        Save();
        var layout = InstallManifest.Load(Config);
        var build = Directory.CreateDirectory(Path.Combine(_dir, "Build")).FullName;
        File.WriteAllText(Path.Combine(build, "mb_MBXHub.dll"), "hub:A");
        Assert.Equal(build, FolderSource.FromSelection(_dir, layout).Root);

        _source.OfferCast = true;
        var folders = new ComponentFolders { Layout = layout };
        var plan = _service.PlanReplication(Config, Plugins, _source, _source.Inventory, true, false, folders);
        Assert.Equal(0, (await _service.ApplyReplicationAsync(plan)).ExitCode);
        var target = Path.Combine(Plugins, "Custom", "mb_MBXCast.dll");
        Assert.Equal("cast:A", File.ReadAllText(target));
        Assert.False(File.Exists(Target("cast")));

        cast.Authenticode = false;
        Save();
        Assert.Throws<InvalidDataException>(() => InstallManifest.Load(Config));
        File.Delete(target);
        _source.Offline = true;
        Assert.Equal(0, (await Run("repair")).ExitCode);
        Assert.Equal("cast:A", File.ReadAllText(target));
        Assert.Equal(0, (await Run("verify")).ExitCode);
    }

    [Fact]
    public async Task Gui_handoff_check_does_not_invalidate_first_install()
    {
        var index = new ReleaseIndex { Channels = { [ReleaseChannel.Stable] = new Catalog() } };
        var service = new DistributionService(index, new NoWindowsTrust(), new PinnedThumbprintPolicy([]),
            _ => throw new InvalidOperationException("No payload network calls expected."));
        var check = CliOptions.Parse(["check", "--channel", "stable", "--config", Config, "--no-self-update"]);
        var result = await service.RunAsync(check, ["gui", "--channel", "stable"]);
        Assert.False(result.HandedOff);
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public async Task Only_a_newer_build_of_the_applied_selection_is_a_routine_update()
    {
        var first = Review();
        Assert.False(InstallerPresenter.IsRoutineUpdate(first, null));
        Assert.Equal(0, (await _service.ApplyReplicationAsync(first)).ExitCode);
        var saved = new StateStore(Config).Load().Replication!;
        Assert.False(InstallerPresenter.IsRoutineUpdate(Review(), saved));

        _source.Build = "B";
        var update = Review();
        Assert.True(InstallerPresenter.IsRoutineUpdate(update, saved));
        Assert.False(InstallerPresenter.IsRoutineUpdate(update, saved with { HubId = "other-hub" }));
        Assert.False(InstallerPresenter.IsRoutineUpdate(update, saved with { Destination = Path.Combine(_dir, "Other") }));
        Assert.False(InstallerPresenter.IsRoutineUpdate(update, saved with { Pending = true }));
        Assert.False(InstallerPresenter.IsRoutineUpdate(Review(cast: true), saved));

        Assert.Equal(0, (await _service.ApplyReplicationAsync(update)).ExitCode);
        _source.Build = "A";
        Assert.False(InstallerPresenter.IsRoutineUpdate(Review(), new StateStore(Config).Load().Replication));
    }

    [Fact]
    public async Task A_second_window_switching_sources_requires_a_new_confirmation()
    {
        Assert.Equal(0, (await _service.ApplyReplicationAsync(Review())).ExitCode);
        var store = new StateStore(Config);
        var original = store.Load();
        _source.Build = "B";
        Assert.True(InstallerPresenter.CanUpdateDirectly(Review(), original));

        var other = store.Load();
        other.Replication = other.Replication! with { HubId = "another-hub" };
        store.Save(other);
        var latest = Review();
        Assert.False(InstallerPresenter.CanUpdateDirectly(latest, original));
        Assert.False(InstallerPresenter.CanUpdateDirectly(latest, other));

        new InstallerPreferences(true, "", "another-hub", Path.Combine(_dir, "Wrong"), false, false)
            .Save(Config, other);
        Assert.Equal(Plugins, InstallerPreferences.Load(Config, other)!.Destination);
    }

    [Fact]
    public async Task Missing_or_changed_installed_files_require_review_even_with_a_newer_offer()
    {
        Assert.Equal(0, (await _service.ApplyReplicationAsync(Review())).ExitCode);
        var saved = new StateStore(Config).Load().Replication!;
        _source.Build = "B";
        File.Delete(Target("shell"));
        Assert.False(InstallerPresenter.IsRoutineUpdate(Review(), saved));
        File.WriteAllText(Target("shell"), "shell:9");
        Assert.False(InstallerPresenter.IsRoutineUpdate(Review(), saved));
    }

    [Fact]
    public async Task Fresh_install_preserves_preferences_and_repairs_from_cache_offline()
    {
        var unrelated = Path.Combine(Plugins, "settings.json");
        File.WriteAllText(unrelated, "local");
        Assert.Equal(0, (await _service.ApplyReplicationAsync(Review(cast: true))).ExitCode);
        var saved = new StateStore(Config).Load().Replication!;
        Assert.True(saved.Cast);
        Assert.False(saved.Pending);
        Assert.False(Review(cast: true).HasChanges);
        Assert.Equal(0, (await Run("verify")).ExitCode);
        File.Delete(Target("hub"));
        Assert.Equal(30, (await Run("verify")).ExitCode);
        _source.Offline = true;
        Assert.Equal(0, (await Run("repair", "--dry-run")).ExitCode);
        Assert.False(File.Exists(Target("hub")));
        Assert.Equal(0, (await Run("repair")).ExitCode);
        Assert.Equal("hub:A", File.ReadAllText(Target("hub")));
        Assert.Equal("local", File.ReadAllText(unrelated));
        Assert.Equal(0, (await Run("status")).ExitCode);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("update")]
    public async Task Unqualified_public_commands_cannot_replace_local_installation(string verb)
    {
        await _service.ApplyReplicationAsync(Review());
        var state = File.ReadAllBytes(Config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(verb));
        Assert.Equal(state, File.ReadAllBytes(Config));
    }

    [Fact]
    public async Task Last_member_failure_and_snapshot_change_never_place_the_first_file()
    {
        _source.CorruptLast = true;
        await Assert.ThrowsAsync<VerificationException>(() => _service.ApplyReplicationAsync(Review()));
        Assert.Empty(Directory.GetFiles(Plugins));
        _source.CorruptLast = false;
        _source.ChangeAfterDownload = true;
        await Assert.ThrowsAsync<VerificationException>(() => _service.ApplyReplicationAsync(Review()));
        Assert.Empty(Directory.GetFiles(Plugins));
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public async Task Changed_destination_is_detected_after_staging()
    {
        _source.LastStaged = () => File.WriteAllText(Target("hub"), "hub:3");
        await Assert.ThrowsAsync<VerificationException>(() => _service.ApplyReplicationAsync(Review()));
        Assert.Equal("hub:3", File.ReadAllText(Target("hub")));
        Assert.False(File.Exists(Target("shell")));
    }

    [Fact]
    public async Task Locked_pair_finishes_only_the_reviewed_build_and_rejects_tampered_pending()
    {
        await _service.ApplyReplicationAsync(Review());
        _source.Build = "B";
        using (File.Open(Target("shell"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(20, (await _service.ApplyReplicationAsync(Review())).ExitCode);
            Assert.Equal("hub:A", File.ReadAllText(Target("hub")));
            Assert.True(new StateStore(Config).Load().Replication!.Pending);
        }
        _source.Build = "C";
        File.WriteAllText(Target("shell") + ".pending", "shell:C");
        await Assert.ThrowsAsync<VerificationException>(() => _service.ResumeReplicationAsync(Config));
        File.Delete(Target("shell") + ".pending");
        _source.Offline = true;
        Assert.Equal(0, (await _service.ResumeReplicationAsync(Config)).ExitCode);
        Assert.Equal("hub:B", File.ReadAllText(Target("hub")));
        Assert.Equal("shell:B", File.ReadAllText(Target("shell")));
    }

    [Fact]
    public async Task Superseding_a_locked_build_retires_only_the_old_verified_pending_copy()
    {
        await _service.ApplyReplicationAsync(Review());
        using (File.Open(Target("shell"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _source.Build = "B";
            Assert.Equal(20, (await _service.ApplyReplicationAsync(Review())).ExitCode);
            File.WriteAllText(Target("hub") + ".pending", "hub:B");
            _source.Build = "C";
            var next = Review();
            Assert.NotNull(next.Warning);
            Assert.Equal(20, (await _service.ApplyReplicationAsync(next)).ExitCode);
            Assert.False(File.Exists(Target("hub") + ".pending"));
        }
        Assert.Equal(0, (await _service.ResumeReplicationAsync(Config)).ExitCode);
        Assert.Equal("hub:C", File.ReadAllText(Target("hub")));
        Assert.Equal("shell:C", File.ReadAllText(Target("shell")));
    }

    [Fact]
    public async Task A_bad_cache_is_replaced_only_after_the_source_verifies_again()
    {
        await _service.ApplyReplicationAsync(Review());
        var cache = Path.Combine(Config + ".work", "replication", Digest("hub:A"), "mb_MBXHub.dll");
        File.WriteAllText(cache, "invalid");
        File.Delete(Target("hub"));
        Assert.Equal(0, (await _service.ApplyReplicationAsync(Review())).ExitCode);
        Assert.Equal("hub:A", File.ReadAllText(Target("hub")));
        Assert.Equal("hub:A", File.ReadAllText(cache));
    }

    private sealed class CancelAfterFirst(CancellationTokenSource cancel) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value)
        {
            if (value.Message.StartsWith("Installed mb_MBXHub.dll", StringComparison.Ordinal)) cancel.Cancel();
        }
    }

    [Fact]
    public async Task Partial_placement_keeps_the_journal_until_the_pair_verifies()
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.ApplyReplicationAsync(Review(), new CancelAfterFirst(cancel), cancel.Token));
        var state = new StateStore(Config).Load();
        Assert.True(state.Replication!.Pending);
        Assert.Empty(state.Packages);
        Assert.True(File.Exists(Target("hub")));
        Assert.False(File.Exists(Target("shell")));
        Assert.Equal(0, (await _service.ResumeReplicationAsync(Config)).ExitCode);
        Assert.False(new StateStore(Config).Load().Replication!.Pending);
    }

    [Fact]
    public async Task Target_lock_blocks_another_config_before_download()
    {
        using var held = DistributionService.AcquireDestinationLocks([Target("hub") + ".pending"]);
        await Assert.ThrowsAsync<IOException>(() => _service.ApplyReplicationAsync(Review()));
        Assert.Empty(Directory.GetFiles(Plugins));
        Assert.False(File.Exists(Config));
    }

    private FolderSource Build(string name, string build)
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
        File.WriteAllText(Path.Combine(root, "mb_MBXHub.dll"), "hub:" + build);
        File.WriteAllText(Path.Combine(root, "MBXHub.exe"), "shell:" + build);
        var source = FolderSource.FromSelection(root);
        _service.VerifyFolderFiles(source);
        return source;
    }

    private async Task<ReplicationPlan> ReviewFolder(FolderSource source) =>
        _service.PlanReplication(Config, Plugins, source, await source.ReadInventoryAsync(default), false, false,
            null, false, false, new Dictionary<string, string>(source.Unavailable));

    // The window's comparison: each file on its own, and one left out the way the window leaves out a file it cannot place.
    private ReplicationPlan ReviewEach(string? left = null, bool replacePending = false)
    {
        var excluded = new Dictionary<string, string>();
        if (left is not null) excluded[left] = "Left out";
        return _service.PlanReplication(Config, Plugins, _source, _source.Inventory, false, false, null, false, false, excluded, replacePending);
    }

    [Fact]
    public async Task A_file_left_out_of_a_later_update_is_still_recorded_and_verified()
    {
        Assert.Equal(0, (await _service.ApplyReplicationAsync(ReviewEach())).ExitCode);
        _source.Build = "B";
        var later = ReviewEach("shell");
        Assert.Equal(["hub"], later.Intent.Components.Select(file => file.Id));
        Assert.Equal(0, (await _service.ApplyReplicationAsync(later)).ExitCode);

        var state = new StateStore(Config).Load();
        Assert.Equal(Record("shell", "A"), Assert.Single(state.Replication!.Kept).File);
        Assert.Equal(["MBXHub.exe", "mb_MBXHub.dll"], state.Packages["halrad.mbxhub.core"].Resources.Select(r => r.Filename).Order(StringComparer.Ordinal));
        Assert.Equal(0, (await Run("verify")).ExitCode);

        File.WriteAllText(Target("shell"), "shell:X");
        var changed = await Run("verify");
        Assert.Equal(30, changed.ExitCode);
        Assert.Contains("shell", changed.Text);
    }

    [Fact]
    public async Task A_record_saved_before_files_were_kept_still_loads_and_verifies()
    {
        Assert.Equal(0, (await _service.ApplyReplicationAsync(ReviewEach())).ExitCode);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.True(saved["replication"]!.AsObject().Remove("kept"));
        File.WriteAllText(Config, saved.ToJsonString());

        Assert.Empty(new StateStore(Config).Load().Replication!.Kept);
        Assert.Equal(0, (await Run("verify")).ExitCode);
    }

    [Fact]
    public async Task A_file_from_an_earlier_update_that_is_gone_is_no_longer_recorded()
    {
        Assert.Equal(0, (await _service.ApplyReplicationAsync(ReviewEach())).ExitCode);
        _source.Build = "B";
        Assert.Equal(0, (await _service.ApplyReplicationAsync(ReviewEach("shell"))).ExitCode);
        File.Delete(Target("shell"));
        Assert.Equal(30, (await Run("verify")).ExitCode);

        _source.Build = "C";
        var next = ReviewEach("shell");
        Assert.Empty(next.Intent.Kept);
        Assert.Equal(0, (await _service.ApplyReplicationAsync(next)).ExitCode);
        Assert.Equal(0, (await Run("verify")).ExitCode);
    }

    [Fact]
    public async Task A_saved_update_that_no_longer_fits_is_replaced_from_a_fresh_comparison()
    {
        Assert.Equal(0, (await _service.ApplyReplicationAsync(ReviewEach())).ExitCode);
        _source.Build = "B";
        using (File.Open(Target("shell"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(20, (await _service.ApplyReplicationAsync(ReviewEach())).ExitCode);
        Assert.True(new StateStore(Config).Load().Replication!.Pending);

        // Another build is put in place by hand while the saved update waits.
        File.WriteAllText(Target("hub"), "hub:C");
        File.WriteAllText(Target("shell"), "shell:C");
        await Assert.ThrowsAsync<VerificationException>(() => _service.ResumeReplicationAsync(Config));

        _source.Build = "C";
        // The window's own comparison stays shut while an update is saved, unless it is asked to replace it.
        Assert.Throws<InvalidOperationException>(() => ReviewEach());
        var fresh = ReviewEach(replacePending: true);
        Assert.True(fresh.HasChanges);
        Assert.Null(fresh.Blocker);
        Assert.Equal(0, (await _service.ApplyReplicationAsync(fresh)).ExitCode);

        var state = new StateStore(Config).Load();
        Assert.False(state.Replication!.Pending);
        Assert.Equal([Record("hub", "C"), Record("shell", "C")], state.Replication.Components);
        Assert.False(File.Exists(Target("hub") + ".pending"));
        Assert.False(File.Exists(Target("shell") + ".pending"));
        Assert.Equal("hub:C", File.ReadAllText(Target("hub")));
        Assert.Equal(0, (await Run("verify")).ExitCode);
    }

    private void RecordInstall(ReplicationState record)
    {
        var state = new LocalState { TargetRoots = { ["musicbee-plugins"] = Plugins } };
        state.Replication = record;
        new StateStore(Config).Save(state);
    }

    [Fact]
    public async Task A_folder_update_is_routine_only_after_an_install_from_that_folder_is_recorded()
    {
        File.WriteAllText(Target("hub"), "hub:A");
        File.WriteAllText(Target("shell"), "shell:A");
        var source = Build("Build", "B");
        var first = await ReviewFolder(source);
        Assert.All(first.Items.Where(item => item.Selected), item => Assert.Equal("Update", item.Action));
        Assert.False(InstallerPresenter.CanApplyFromSummary(first, new StateStore(Config).Load()));

        RecordInstall(first.Intent with
        {
            Components = [Record("hub", "A"), Record("shell", "A")],
            Previous = new() { ["hub"] = null, ["shell"] = null }, Pending = false
        });
        Assert.True(InstallerPresenter.CanApplyFromSummary(await ReviewFolder(source), new StateStore(Config).Load()));
        Assert.False(InstallerPresenter.CanApplyFromSummary(await ReviewFolder(Build("Other", "C")), new StateStore(Config).Load()));
    }

    private ReplicationPlan ReviewPeer(string address)
    {
        var hub = new DiscoveredHub(new Uri("http://" + address), "Studio", "test-hub", "0.5.5.5", null,
            "Advertised", true, "Not advertised", null);
        return _service.PlanReplication(Config, Plugins, new PeerSource(hub), _source.Inventory, false, false);
    }

    [Fact]
    public async Task The_saved_hub_at_another_address_is_not_a_routine_update()
    {
        const string home = "192.168.50.10:8080";
        Assert.Equal(0, (await _service.ApplyReplicationAsync(Review())).ExitCode);
        var store = new StateStore(Config);
        var state = store.Load();
        // A record written without an address still loads, and its Hub is reviewed once.
        Assert.DoesNotContain("hubAddress", File.ReadAllText(Config));
        Assert.Null(state.Replication!.HubAddress);
        _source.Build = "B";
        Assert.False(InstallerPresenter.IsRoutineUpdate(ReviewPeer(home), state.Replication));

        state.Replication = state.Replication with { HubAddress = home };
        store.Save(state);
        var saved = store.Load().Replication!;
        var update = ReviewPeer(home);
        Assert.Equal(home, update.Intent.HubAddress);
        Assert.True(InstallerPresenter.IsRoutineUpdate(update, saved));
        Assert.False(InstallerPresenter.IsRoutineUpdate(ReviewPeer("192.168.50.99:8080"), saved));
        Assert.False(InstallerPresenter.IsRoutineUpdate(ReviewPeer("192.168.50.10:9090"), saved));
    }

    [Fact]
    public async Task A_pending_folder_record_is_shown_for_review_and_only_that_record_is_finished()
    {
        File.WriteAllText(Target("hub"), "hub:A");
        File.WriteAllText(Target("shell"), "shell:A");
        var source = Build("Build", "B");
        RecordInstall((await ReviewFolder(source)).Intent);
        var saved = new StateStore(Config).Load().Replication!;
        Assert.True(saved.Pending);

        var review = _service.ReviewPending(Config);
        Assert.Equal(source.Root, review.Intent.Folder);
        Assert.Equal(new[] { "hub", "shell" }, review.Items.Select(item => item.Id));
        Assert.All(review.Items, item => Assert.True(item.Selected && item.Action == "Update"));

        // Another program rewrites the record after the review.
        RecordInstall(saved with { Folder = Build("Other", "B").Root });
        await Assert.ThrowsAsync<IOException>(() => _service.ResumeReviewedAsync(Config, review.Intent));
        Assert.Equal("hub:A", File.ReadAllText(Target("hub")));
        Assert.Equal("shell:A", File.ReadAllText(Target("shell")));

        RecordInstall(saved);
        foreach (var file in saved.Components)
        {
            var cache = Directory.CreateDirectory(Path.Combine(Config + ".work", "replication", file.Sha256));
            File.WriteAllText(Path.Combine(cache.FullName, file.FileName), file.Id + ":B");
        }
        Assert.Equal(0, (await _service.ResumeReviewedAsync(Config, review.Intent)).ExitCode);
        Assert.Equal("hub:B", File.ReadAllText(Target("hub")));
        Assert.Equal("shell:B", File.ReadAllText(Target("shell")));
    }

    [Fact]
    public async Task An_elevated_repair_does_not_finish_a_pending_folder_record()
    {
        File.WriteAllText(Target("hub"), "hub:A");
        File.WriteAllText(Target("shell"), "shell:A");
        RecordInstall((await ReviewFolder(Build("Build", "B"))).Intent);
        var saved = new StateStore(Config).Load().Replication!;
        foreach (var file in saved.Components)
        {
            var cache = Directory.CreateDirectory(Path.Combine(Config + ".work", "replication", file.Sha256));
            File.WriteAllText(Path.Combine(cache.FullName, file.FileName), file.Id + ":B");
        }
        var elevated = new DistributionService(new ReleaseIndex(), new NoWindowsTrust(), new PinnedThumbprintPolicy([]),
            _ => throw new InvalidOperationException("No public network calls expected."))
        { FixtureReader = Inspect, Elevated = true };
        string[] repair = ["repair", "--config", Config, "--no-self-update"];

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => elevated.RunAsync(CliOptions.Parse(repair), repair));
        Assert.Contains("Finish update", refused.Message);
        Assert.Equal("hub:A", File.ReadAllText(Target("hub")));
        Assert.Equal("shell:A", File.ReadAllText(Target("shell")));
        Assert.True(new StateStore(Config).Load().Replication!.Pending);

        // What the record would do can still be read, and a run that is not elevated finishes it.
        string[] dryRun = ["repair", "--dry-run", "--config", Config, "--no-self-update"];
        await elevated.RunAsync(CliOptions.Parse(dryRun), dryRun);
        Assert.Equal("hub:A", File.ReadAllText(Target("hub")));
        var plain = new DistributionService(new ReleaseIndex(), new NoWindowsTrust(), new PinnedThumbprintPolicy([]),
            _ => throw new InvalidOperationException("No public network calls expected."))
        { FixtureReader = Inspect, Elevated = false };
        Assert.Equal(0, (await plain.RunAsync(CliOptions.Parse(repair), repair)).ExitCode);
        Assert.Equal("hub:B", File.ReadAllText(Target("hub")));
        Assert.Equal("shell:B", File.ReadAllText(Target("shell")));
    }

    [Fact]
    public async Task A_reviewed_plan_finishes_its_own_pending_record()
    {
        await _service.ApplyReplicationAsync(Review());
        _source.Build = "B";
        var plan = Review();
        using (File.Open(Target("shell"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(20, (await _service.ApplyReplicationAsync(plan)).ExitCode);
        _source.Offline = true;
        Assert.Equal(0, (await _service.ResumeReviewedAsync(Config, plan.Intent)).ExitCode);
        Assert.Equal("shell:B", File.ReadAllText(Target("shell")));
    }

    [Fact]
    public void Unrecognized_files_block_adoption_and_older_offers_need_confirmation()
    {
        File.WriteAllText(Target("shell"), "unknown");
        Assert.NotNull(Review().Blocker);
        File.WriteAllText(Target("shell"), "shell:C");
        var plan = Review();
        Assert.NotNull(plan.Warning);
        Assert.Contains(plan.Items, item => item.Id == "shell" && item.Action == "Downgrade");
    }
}
