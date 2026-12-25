using System.Diagnostics;
using System.Windows.Forms;
using MBXDist.Core.Diff;
using MBXDist.Core.Model;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    private readonly Button _checkOnline = new() { Text = "Check &online", AutoSize = true };
    private bool _selectingSource;
    private OnlineReview? _onlineReview;
    private bool CanCheckOnline => _state.Replication?.Pending != true &&
        _state.PendingChannel is null && _state.InProgress.Count == 0;
    private bool IsOnline => _sources.SelectedItem is OnlineChoice;

    // A live choice exists only after consent, for this window. The saved channel
    // determines which release to offer, never whether to connect.
    private sealed record OnlineChoice(LiveRelease Release)
    {
        public override string ToString() => $"{Release.Channel} (online)";
    }

    private sealed record OnlineReview(LiveRelease Release, string Destination, ComponentFolders Folders,
        string? HubHash, string? ShellHash, bool Cast, bool Go, string StateKey);

    private async Task<bool> LocateMusicBeeAsync()
    {
        while (!IsDisposed)
        {
            var plugins = _presenter.Destination;
            if (await Task.Run(() => MusicBeeDestination.IsInstallation(plugins))) return !IsDisposed;
            if (IsDisposed) return false;
            if (_running.Length > 0)
            {
                ShowSettings(true);
                _status.Text = "Choose the running copy of MusicBee under Install to.";
                return false;
            }

            var retry = new TaskDialogButton("Check again");
            var browse = new TaskDialogButton("Choose folder");
            var download = new TaskDialogButton("Download MusicBee");
            var answer = TaskDialog.ShowDialog(this, new TaskDialogPage
            {
                Caption = Text,
                Heading = "MBXDist couldn't find MusicBee",
                Text = "Start the copy of MusicBee you want to use, then choose Check again. " +
                    "You can also choose its folder or open the MusicBee download page in your browser.",
                Buttons = { retry, browse, download },
                DefaultButton = retry,
                AllowCancel = true
            });
            if (answer == download)
            {
                try
                {
                    Trace.TraceInformation("Opening the MusicBee download page at the user's request.");
                    Process.Start(new ProcessStartInfo("https://getmusicbee.com/downloads/") { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    Trace.TraceWarning("Could not open the MusicBee download page. {0}", ex.Message);
                    MessageBox.Show(this, "Open https://getmusicbee.com/downloads/ in your browser.", Text);
                }
                continue;
            }
            if (answer == browse)
            {
                await BrowseMusicBeeAsync();
                if (IsDisposed || !_rescan) return false;
            }
            else if (answer != retry) return false;
            await DiscoverDestinationAsync(CancellationToken.None);
        }
        return false;
    }

    private bool OfferOnlineCheck()
    {
        var check = new TaskDialogButton("Check online");
        var local = new TaskDialogButton("Use local files");
        var channel = _state.InstalledChannel() ?? _options.Channel;
        return TaskDialog.ShowDialog(this, new TaskDialogPage
        {
            Caption = Text,
            Heading = "Check for updates online?",
            Text = channel is { } current
                ? $"Check mbxhub.com for a newer {current} version or build. Nothing will be installed."
                : "A newer version or build may be available at mbxhub.com. Nothing will be installed.",
            Buttons = { check, local },
            DefaultButton = local,
            AllowCancel = true
        }) == check;
    }

    private LiveRelease? ChooseOnlineRelease(IReadOnlyDictionary<ReleaseChannel, LiveRelease> releases)
    {
        if ((_state.InstalledChannel() ?? _options.Channel) is { } channel)
            return releases.TryGetValue(channel, out var current) ? current
                : throw new InvalidDataException($"No {channel} build is currently published.");

        var page = new TaskDialogPage
        {
            Caption = Text,
            Heading = "Which updates do you want for this installation?",
            Text = "Stable is recommended for most users. Preview gets new features earlier. " +
                "Future online updates will stay on the channel you install.",
            AllowCancel = true
        };
        var choices = new Dictionary<TaskDialogButton, LiveRelease>();
        foreach (var id in Enum.GetValues<ReleaseChannel>())
        {
            if (!releases.TryGetValue(id, out var release)) continue;
            var choice = new TaskDialogCommandLinkButton(id.ToString(), release.Label);
            choices.Add(choice, release);
            page.Buttons.Add(choice);
        }
        if (choices.Count == 0) throw new InvalidDataException("No builds are currently published.");
        page.Buttons.Add(new TaskDialogCommandLinkButton("Use local files", "Return to the offline comparison."));
        var selected = TaskDialog.ShowDialog(this, page);
        return choices.GetValueOrDefault(selected);
    }

    private async Task CheckOnlineAsync()
    {
        if (!CanCheckOnline || _presenter.Busy || !_loaded) return;
        bool wasPeer = IsPeer;
        CancelScan();
        CancelReview();
        _inputs.Enabled = _actions.Enabled = false;
        _progress.Visible = true;
        _status.Text = "Checking mbxhub.com for updates…";
        _reviewCancellation = new CancellationTokenSource();
        var token = _reviewCancellation.Token;
        LiveRelease? release = null;
        string? failure = null;
        try
        {
            var available = await LiveChannelSource.CheckAsync(token);
            if (!token.IsCancellationRequested && !IsDisposed)
                release = ChooseOnlineRelease(available);
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            Trace.TraceWarning("Online check failed. {0}", ex.Message);
            failure = $"Could not check online. {ex.Message}";
        }
        finally
        {
            if (!IsDisposed)
            {
                _progress.Visible = false;
                _inputs.Enabled = _actions.Enabled = true;
            }
        }
        if (IsDisposed || token.IsCancellationRequested) return;

        _selectingSource = true;
        try
        {
            foreach (var old in _sources.Items.OfType<OnlineChoice>().ToArray()) _sources.Items.Remove(old);
            if (release is null)
                _sources.SelectedItem = failure is not null && wasPeer ? InstallerPresenter.Peer : InstallerPresenter.Internal;
            else
            {
                var choice = new OnlineChoice(release);
                _sources.Items.Add(choice);
                _sources.SelectedItem = choice;
                _available.Text = $"{release.Channel}  {release.Label}";
                ShowSettings(false);
            }
        }
        finally { _selectingSource = false; }
        await ChangeSourceAsync();
        if (failure is not null && !IsDisposed && !_presenter.Busy && !IsOnline)
            _status.Text = failure + "\n" + _status.Text;
    }

    private async Task ReviewOnlineAsync(LiveRelease release, int revision, string destination, CancellationToken token)
    {
        _locations.Text = $"Source    {release.Channel} on mbxhub.com\nDestination    {destination}";
        _apply.Text = "&Update";
        var error = await Task.Run(() => InstallerPresenter.ValidateDestination(destination), token);
        if (token.IsCancellationRequested) return;
        if (error is not null) { ShowSettings(true); _status.Text = error; return; }

        _status.Text = "Comparing installed builds…";
        var folders = _folders with { Layout = await Task.Run(() => InstallManifest.Load(_config), token) };
        if (token.IsCancellationRequested) return;
        SourceComponent? Installed(string id) => _service.ReadOnlineDestination(id,
            FeedValidation.UnderRoot(folders.For(destination, id), SourceComponent.FileNameFor(id)));
        var (hub, shell) = await Task.Run(() => (Installed("hub"), Installed("shell")), token);
        if (token.IsCancellationRequested || !_presenter.CurrentReview(revision)) return;

        var hubChange = release.Compare(hub);
        var shellChange = release.Compare(shell);
        void RowFor(string name, SourceComponent? installed, BuildChange change)
        {
            string result = change switch
            {
                BuildChange.Absent => "Ready to install",
                BuildChange.Identical => "Matches online build",
                BuildChange.Newer => "Update available",
                BuildChange.Older => "Installed build is newer",
                _ => "Cannot determine build order"
            };
            _summary.Rows.Add(name, release.Label, installed is null ? "Not installed" : BuildLabel(installed.ProductVersion), result);
        }
        RowFor("MBXHub", hub, hubChange);
        RowFor("Shell", shell, shellChange);
        _summary.ClearSelection();
        FitWindow();

        if (hubChange == BuildChange.Older || shellChange == BuildChange.Older)
        {
            _status.Text = $"The {release.Channel} build is older than an installed file. No files will be replaced.";
            return;
        }
        static bool Comparable(BuildChange change) =>
            change is BuildChange.Newer or BuildChange.Identical or BuildChange.Absent;
        if (!Comparable(hubChange) || !Comparable(shellChange))
        {
            _status.Text = "The installed build number could not be compared. No files will be replaced.";
            return;
        }
        if (hubChange == BuildChange.Identical && shellChange == BuildChange.Identical)
        {
            if (_state.InstalledChannel() is null && InstallerPreferences.OwnedDestination(_state) is not null)
            {
                var draft = InstallerPreferences.Load(_config, _state);
                _state = _service.RememberCurrentChannel(_config, _state, release.Channel);
                draft?.Save(_config, _state);
            }
            _status.Text = $"MBXHub and Shell match the current {release.Channel} build.";
            return;
        }
        if (!_presenter.AcceptReview(revision, true)) return;
        _onlineReview = new OnlineReview(release, destination, folders, hub?.Sha256, shell?.Sha256,
            _cast.Checked || InstalledHere("cast"), _go.Checked || InstalledHere("go"), InstallerPreferences.StateKey(_state));
        _apply.Text = hub is null ? "&Install" : "&Update";
        _apply.Enabled = true;
        _status.Text = $"Click {_apply.Text.TrimStart('&')} to download and verify {release.Channel} {release.Label}.";
    }

    // The small channel list is only an offer. Use the exact ZIP and destination
    // reviewed here, even if another release appears before the click.
    private async Task<ReplicationPlan> PrepareOnlineAsync(OnlineReview review)
    {
        _status.Text = $"Downloading and verifying {review.Release.Channel} {review.Release.Label}…";
        var plan = await Task.Run(async () =>
        {
            var source = await _service.DownloadLiveAsync(review.Release, CancellationToken.None);
            return _service.PlanLive(_config, review.Destination, source, review.Cast, review.Go, review.Folders);
        });
        if (plan.Fingerprint != review.StateKey ||
            !plan.Intent.Previous.TryGetValue("hub", out var hub) || hub != review.HubHash ||
            !plan.Intent.Previous.TryGetValue("shell", out var shell) || shell != review.ShellHash)
            throw new IOException("The installation changed. Check online again before updating.");
        if (plan.Blocker is not null || !plan.HasChanges)
            throw new InvalidOperationException(plan.Blocker ?? "There are no files to update.");
        if (!InstallerPresenter.CanApplyFromSummary(plan, _state) && !ConfirmReplication(plan))
            throw new OperationCanceledException("Installation canceled. No files were changed.");
        return plan;
    }
}
