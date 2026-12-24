using MBXDist.App;
using MBXDist.Core.Model;
using MBXDist.Core.Net;

namespace MBXDist.Platform.Windows.Tests;

public sealed class PeerPresenterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private static readonly DiscoveredHub Atom = new(new Uri("http://192.0.2.10:8080"), "ATOM", "a",
        "0.5.5.5 EV4.2", "6B287DA6", "Advertised", true, "Available",
        new StoreScanSummary(true, "store", 14094, 14118, 13, 13, "current", "scan", Now.AddHours(-2)));

    [Fact]
    public void First_use_defaults_to_folder_without_a_catalog_and_stable_with_one()
    {
        var releases = new ReleaseIndex();
        var state = new LocalState();
        Assert.Equal(InstallerPresenter.Internal, InstallerPresenter.InitialSource(releases, state, null));
        releases.Channels.Add(ReleaseChannel.Stable, new());
        Assert.Equal(ReleaseChannel.Stable, InstallerPresenter.InitialSource(releases, state, null));
        state.Replication = new("a", null, "ATOM", @"C:\MusicBee\Plugins", false, false, "snapshot", [], new(), false);
        Assert.Equal(InstallerPresenter.Peer, InstallerPresenter.InitialSource(releases, state, null));
        state.Replication = state.Replication with { HubId = null, Folder = @"\\host\Plugins" };
        Assert.Equal(InstallerPresenter.Internal, InstallerPresenter.InitialSource(releases, state, null));
        Assert.Equal(ReleaseChannel.Stable, InstallerPresenter.InitialSource(releases, state, ReleaseChannel.Stable));
    }

    [Fact]
    public void Remember_choices_before_install_without_owning_a_destination_or_overriding_newer_state()
    {
        var temp = Directory.CreateTempSubdirectory("mbxdist-choices-");
        try
        {
            var config = Path.Combine(temp.FullName, "trial.json");
            var state = new LocalState();
            var sourceOnly = new InstallerPreferences(false, @"\\server\build", null, "", false, false);
            sourceOnly.Save(config, state);
            Assert.Equal(sourceOnly, InstallerPreferences.Load(config, new LocalState()));
            var setup = sourceOnly with { Destination = temp.FullName, Cast = true, Go = true };
            setup.Save(config, state);
            Assert.Equal(setup, InstallerPreferences.Load(config, new LocalState()));
            Assert.Null(InstallerPreferences.Load(config + ".second", state));
            Assert.False(File.Exists(config));
            Assert.Empty(state.TargetRoots);
            Assert.Null(state.Replication);
            state.Channel = ReleaseChannel.Preview;
            Assert.Null(InstallerPreferences.Load(config, state));
            var peer = setup with { Peer = true, HubId = "test-hub" };
            peer.Save(config, state);
            Assert.Equal(peer, InstallerPreferences.Load(config, state));
            state.PendingChannel = ReleaseChannel.Stable;
            peer.Save(config, state);
            Assert.Null(InstallerPreferences.Load(config, state));
            state.PendingChannel = null;
            File.WriteAllText(Path.Combine(config + ".work", "selection.json"), "{");
            Assert.Null(InstallerPreferences.Load(config, state));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void No_automatic_selection_for_first_scan_offline_preference_or_ambiguous_identity()
    {
        var duplicate = Atom with { Endpoint = new Uri("http://192.0.2.10:8081") };
        Assert.Null(InstallerPresenter.PreferredHub([Atom], null));
        Assert.Null(InstallerPresenter.PreferredHub([Atom], "offline"));
        Assert.Null(InstallerPresenter.PreferredHub([Atom, duplicate], "a"));
        Assert.Null(InstallerPresenter.PreferredHub([Atom with { Conflict = true }], "a"));
        Assert.Same(Atom, InstallerPresenter.PreferredHub([Atom], "a"));
    }

    [Fact]
    public void The_saved_hub_is_not_selected_automatically_at_another_address()
    {
        var saved = new ReplicationState("a", null, "ATOM", @"C:\MusicBee\Plugins", false, false, "snapshot", [], new(), false)
        { HubAddress = "192.0.2.10:8080" };
        Assert.Equal("192.0.2.10:8080", Atom.Address);
        Assert.Same(Atom, InstallerPresenter.PreferredHub([Atom], "a", saved));
        Assert.Null(InstallerPresenter.PreferredHub([Atom with { Endpoint = new Uri("http://192.0.2.77:8080") }], "a", saved));
        Assert.Null(InstallerPresenter.PreferredHub([Atom with { Endpoint = new Uri("http://192.0.2.10:8081") }], "a", saved));
        // A record saved without an address has nothing to compare. Its offer is still reviewed before installing.
        Assert.Same(Atom, InstallerPresenter.PreferredHub([Atom], "a", saved with { HubAddress = null }));
    }

    [Fact]
    public void Only_an_elevated_run_reviews_a_pending_folder_record_before_finishing_it()
    {
        var folder = new ReplicationState(null, @"\\host\build", "build", @"C:\MusicBee\Plugins", false, false, "snapshot", [], new(), true);
        Assert.True(InstallerPresenter.ResumeNeedsReview(folder, elevated: true));
        Assert.False(InstallerPresenter.ResumeNeedsReview(folder, elevated: false));
        Assert.False(InstallerPresenter.ResumeNeedsReview(folder with { Pending = false }, elevated: true));
        Assert.False(InstallerPresenter.ResumeNeedsReview(folder with { HubId = "a", Folder = null }, elevated: true));
        Assert.False(InstallerPresenter.ResumeNeedsReview(null, elevated: true));
    }

    [Fact]
    public void Canceled_browse_preserves_the_source_and_destination()
    {
        var presenter = new InstallerPresenter();
        presenter.SelectSourceFolder(@"\\host\Plugins");
        presenter.SelectFolder(@"C:\MusicBee\Plugins");
        presenter.SelectSourceFolder(null);
        presenter.SelectFolder(null);
        Assert.Equal(@"\\host\Plugins", presenter.SourceFolder);
        Assert.Equal(@"C:\MusicBee\Plugins", presenter.Destination);
    }

    [Fact]
    public void A_late_refresh_or_changed_selection_cannot_enable_a_stale_plan()
    {
        var presenter = new InstallerPresenter();
        var first = presenter.BeginReview();
        var second = presenter.BeginReview();
        Assert.False(presenter.AcceptReview(first, true));
        Assert.False(presenter.TryBeginApply());
        Assert.True(presenter.AcceptReview(second, true));
        presenter.BeginReview();
        Assert.False(presenter.TryBeginApply());
    }

    [Fact]
    public void Unchanged_or_blocked_plans_stay_disabled_and_an_apply_consumes_its_review_once()
    {
        var presenter = new InstallerPresenter();
        Assert.False(presenter.AcceptReview(presenter.BeginReview(), false));
        Assert.False(presenter.AcceptReview(presenter.BeginReview(), true, "Unrecognized file"));
        Assert.False(presenter.TryBeginApply());
        int review = presenter.BeginReview();
        Assert.True(presenter.AcceptReview(review, true));
        Assert.True(presenter.TryBeginApply());
        Assert.False(presenter.TryBeginApply());
        Assert.False(presenter.TryBeginApply(resumePending: true));
        Assert.False(presenter.TryBeginOperation());
        presenter.EndApply();
        Assert.False(presenter.AcceptReview(review, true));
        Assert.True(presenter.TryBeginApply(resumePending: true));
    }

    [Fact]
    public void Sharing_filter_and_availability_do_not_depend_on_scan_results()
    {
        var noSharing = Atom with { Advertised = false, Status = "Not advertised" };
        var denied = Atom with { Scan = null, ScanStatus = "Access required", RunningVersion = "Unknown" };
        Assert.True(InstallerPresenter.VisibleHub(noSharing, false));
        Assert.False(InstallerPresenter.VisibleHub(noSharing, true));
        Assert.True(InstallerPresenter.VisibleHub(denied, true));
        Assert.Equal("Advertised", InstallerPresenter.PeerStatus(denied, false));
        Assert.Equal("Available", InstallerPresenter.PeerStatus(denied, true));
        Assert.Equal("Access required", InstallerPresenter.TrueDat(denied, Now).Column);
        var result = InstallerPresenter.TrueDat(noSharing, Now);
        Assert.Contains("14,094 scanned", result.Column);
        Assert.Contains("2 hr ago", result.Column);
        Assert.Contains("Store", result.Details);
        Assert.Contains("14,118", result.Details);
        Assert.Contains("Current", result.Details);
        Assert.Contains(Now.AddHours(-2).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture), result.Details);
    }

    [Fact]
    public void Partial_scans_identify_the_catalog_and_distinguish_zero_from_unavailable()
    {
        var partial = Atom.Scan! with { ScannedTracks = 0, ScanKind = "scan-list", Source = "catalog" };
        var result = InstallerPresenter.TrueDat(Atom with { Scan = partial }, Now);
        Assert.Contains("0 scanned", result.Column);
        Assert.Contains("Catalog", result.Details);
        Assert.Contains("partial", result.Details);
        var cold = InstallerPresenter.TrueDat(Atom with { Scan = partial with { Ready = false } }, Now);
        Assert.DoesNotContain("0 scanned", cold.Column);
        Assert.DoesNotContain("ago", cold.Column);
    }

    [Fact]
    public void A_cold_scan_reports_activity_without_suggesting_an_empty_library()
    {
        var cold = new StoreScanSummary(false, null, null, null, null, null, "scanning", null, null);
        var result = InstallerPresenter.TrueDat(Atom with { Scan = cold }, Now);
        Assert.Contains("Scanning", result.Column);
        Assert.DoesNotContain("0 scanned", result.Column);
    }

    [Fact]
    public void Returning_to_a_published_channel_names_the_exact_local_build_and_downgrade_risk()
    {
        const string build = "0.5.5.5-EV4.2+src-3e8b6c1a.build-6B287DA6";
        var local = new ReplicationState("a", null, "ATOM", @"C:\Test\Plugins", false, false, "snapshot",
            [new("hub", "0.5.5.5", build, 1024, new string('a', 64))], new(), false);
        var request = new InstallRequest("core", ReleaseChannel.Stable, local.Destination, "config", true);
        var plan = new InstallPlan(request, "0.5.5.5", "0.5.5.3", "state", true);
        var notice = InstallerPresenter.PublishedSwitchNotice(local, plan);
        Assert.Contains(build, notice);
        Assert.Contains("Stable", notice);
        Assert.Contains("0.5.5.3", notice);
        Assert.Contains(local.Destination, notice);
        Assert.Contains("downgrade", notice);
    }

    [Theory]
    [InlineData(13L, "scanning", "Scanning")]
    [InlineData(14L, "behind", "Behind")]
    [InlineData(12L, "unknown", "Unknown")]
    [InlineData(null, "unknown", "Unknown")]
    [InlineData(13L, "current", "Current")]
    public void Freshness_survives_an_unknown_finish_time(long? latest, string scanState, string expected)
    {
        var scan = Atom.Scan! with { LatestGeneration = latest, ScanState = scanState, ScanFinishedUtc = null };
        var result = InstallerPresenter.TrueDat(Atom with { Scan = scan }, Now);
        Assert.Contains("14,094 scanned", result.Column);
        Assert.Contains(expected, result.Column);
        Assert.DoesNotContain("ago", result.Column);
        Assert.Contains("time unknown", result.Details);
    }
}
