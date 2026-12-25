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
    private sealed record OnlineChoice(LiveRelease? Release, LiveTrueDat? Tools, string? HubError, string? ToolsError)
    {
        public override string ToString() => Release is null ? "TrueDat (online)" :
            Tools is null ? $"{Release.Channel} (online)" : $"{Release.Channel} + TrueDat (online)";
    }

    private sealed record OnlineReview(LiveRelease? Release, LiveTrueDat? Tools, IReadOnlyList<SourceComponent> Changes,
        IReadOnlyDictionary<string, string?> Previous, string Destination, ComponentFolders Folders,
        bool Cast, bool Go, string StateKey);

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
            Text = (channel is { } current
                ? $"Check mbxhub.com for {current} updates"
                : "Check mbxhub.com for MBXHub updates") +
                " and halrad.com for TrueDat updates. Nothing will be installed.",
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

    private static async Task<(T? Value, string? Error)> LookupAsync<T>(string name, Task<T> request) where T : class
    {
        try { return (await request, null); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning("Could not check {0}. {1}", name, ex.Message);
            return (null, $"Could not check {name}. {ex.Message}");
        }
    }

    private async Task CheckOnlineAsync()
    {
        if (!CanCheckOnline || _presenter.Busy || !_loaded) return;
        bool wasPeer = IsPeer;
        CancelScan();
        CancelReview();
        _inputs.Enabled = _actions.Enabled = false;
        _progress.Visible = true;
        _status.Text = "Checking MBXHub and TrueDat…";
        _reviewCancellation = new CancellationTokenSource();
        var token = _reviewCancellation.Token;
        OnlineChoice? choice = null;
        string? failure = null;
        try
        {
            // A publishing outage on either site must not hide the other site's updates.
            var hubCheck = LookupAsync("MBXHub", LiveChannelSource.CheckAsync(token));
            var toolCheck = LookupAsync("TrueDat", LiveTrueDat.CheckAsync(token));
            await Task.WhenAll(hubCheck, toolCheck);
            if (token.IsCancellationRequested || IsDisposed) return;
            var (channels, hubError) = await hubCheck;
            var (tools, toolsError) = await toolCheck;
            LiveRelease? release = null;
            if (channels is not null)
            {
                try
                {
                    release = ChooseOnlineRelease(channels);
                    if (release is null) tools = null; // Explicitly chose local files.
                }
                catch (InvalidDataException ex) { hubError = ex.Message; }
            }
            if (release is not null || tools is not null)
                choice = new OnlineChoice(release, tools, hubError, toolsError);
            else if (hubError is not null) failure = hubError + "\n" + toolsError;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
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
            if (choice is null)
                _sources.SelectedItem = failure is not null && wasPeer ? InstallerPresenter.Peer : InstallerPresenter.Internal;
            else
            {
                _sources.Items.Add(choice);
                _sources.SelectedItem = choice;
                _available.Text = choice.Release is { } release ? $"{release.Channel}  {release.Label}" : "TrueDat on halrad.com";
                ShowSettings(false);
            }
        }
        finally { _selectingSource = false; }
        await ChangeSourceAsync();
        if (failure is not null && !IsDisposed && !_presenter.Busy && !IsOnline)
            _status.Text = failure + "\n" + _status.Text;
    }

    private sealed record ToolComparison(SourceComponent File, SourceComponent? Installed, BuildChange Change, string? Problem);

    private ToolComparison CompareTool(SourceComponent file, LiveTrueDat tools, string folder)
    {
        try
        {
            var path = FeedValidation.UnderRoot(folder, file.FileName);
            var installed = _service.ReadOnlineDestination(file.Id, path);
            var change = BuildComparison.Compare(installed, file,
                installed is null ? null : File.GetLastWriteTimeUtc(path), tools.ModifiedUtc(file.Id));
            if (change is BuildChange.Newer or BuildChange.Absent) LiveTrueDat.CheckHelper(file);
            return new(file, installed, change, null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceWarning("Could not compare {0}. {1}", file.FileName, ex.Message);
            return new(file, null, BuildChange.Unavailable, ex.Message);
        }
    }

    private static string OnlineResult(BuildChange change) => change switch
    {
        BuildChange.Absent => "Ready to install",
        BuildChange.Identical => "Up to date",
        BuildChange.Newer => "Update available",
        BuildChange.Older => "Installed file is newer",
        _ => "Cannot determine which file is newer"
    };

    private async Task ReviewOnlineAsync(OnlineChoice choice, int revision, string destination, CancellationToken token)
    {
        _apply.Text = "&Update";
        if (destination.Length == 0 || !Directory.Exists(destination))
        {
            ShowSettings(true);
            _status.Text = "Choose the MusicBee folder or its Plugins folder.";
            return;
        }
        _status.Text = "Comparing installed files…";
        await PrepareFoldersAsync(token);
        if (token.IsCancellationRequested) return;
        var folders = _folders;
        var previous = new Dictionary<string, string?>();
        var changes = new List<SourceComponent>();
        var notes = new List<string>();
        LiveRelease? update = null;
        bool install = false;
        bool Current() => !token.IsCancellationRequested && _presenter.CurrentReview(revision);

        _locations.Text = $"Source    {choice}\nDestination    {destination}";
        if (choice.Release is { } release)
        {
            SourceComponent? Installed(string id) => _service.ReadOnlineDestination(id,
                FeedValidation.UnderRoot(folders.For(destination, id), SourceComponent.FileNameFor(id)));
            try
            {
                var (hub, shell) = await Task.Run(() => (Installed("hub"), Installed("shell")), token);
                if (!Current()) return;
                var hubChange = release.Compare(hub);
                var shellChange = release.Compare(shell);
                void RowFor(string name, SourceComponent? installed, BuildChange change) =>
                    _summary.Rows.Add(name, release.Label, installed is null ? "Not installed" : BuildLabel(installed.ProductVersion),
                        OnlineResult(change));
                RowFor("MBXHub", hub, hubChange);
                RowFor("Shell", shell, shellChange);
                static bool Comparable(BuildChange change) =>
                    change is BuildChange.Newer or BuildChange.Identical or BuildChange.Absent;
                if (hubChange == BuildChange.Identical && shellChange == BuildChange.Identical)
                {
                    if (_state.InstalledChannel() is null && InstallerPreferences.OwnedDestination(_state) is not null)
                    {
                        var draft = InstallerPreferences.Load(_config, _state);
                        _state = _service.RememberCurrentChannel(_config, _state, release.Channel);
                        draft?.Save(_config, _state);
                    }
                }
                else if (Comparable(hubChange) && Comparable(shellChange))
                {
                    var error = await Task.Run(() => InstallerPresenter.ValidateDestination(destination), token);
                    if (!Current()) return;
                    if (error is not null) notes.Add(error);
                    else
                    {
                        update = release;
                        install = hub is null;
                        previous.Add("hub", hub?.Sha256);
                        previous.Add("shell", shell?.Sha256);
                    }
                }
                else notes.Add("Keeping the installed Hub and Shell. The online pair is older or cannot be compared.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                if (!Current()) return;
                notes.Add($"Could not compare MBXHub. {ex.Message}");
            }
        }
        else if (choice.HubError is not null) notes.Add(choice.HubError);

        _trueDat.Enabled = choice.Tools is not null && !InstalledHere("truedat");
        if (choice.Tools is not { } tools)
        {
            if (choice.ToolsError is not null) notes.Add(choice.ToolsError);
        }
        else if (!_trueDat.Checked)
        {
            var program = tools.Components.Single(file => file.Id == "truedat");
            _summary.Rows.Add("TrueDat", BuildLabel(program.ProductVersion), "Not installed", "Optional in Settings");
        }
        else if (NeedsLibrary("truedat"))
            notes.Add("Choose the TrueDat folder in Settings.");
        else
        {
            var folder = folders.For(destination, "truedat");
            _locations.Text += $"\nTrueDat    {folder}";
            var compared = await Task.Run(() => tools.Components.Select(file =>
            {
                token.ThrowIfCancellationRequested();
                return CompareTool(file, tools, folder);
            }).ToArray(), token);
            if (!Current()) return;
            foreach (var result in compared)
            {
                var file = result.File;
                bool program = file.Id == "truedat";
                if (!program && result.Change == BuildChange.Identical) continue;
                var label = program ? "TrueDat" : InstallManifest.Default.DisplayName(file.Id);
                _summary.Rows.Add(label, BuildLabel(file.ProductVersion), result.Problem is not null ? "—" :
                    result.Installed is null ? "Not installed" : BuildLabel(result.Installed.ProductVersion),
                    result.Problem ?? OnlineResult(result.Change));
                if (result.Change is BuildChange.Absent or BuildChange.Newer)
                {
                    changes.Add(file);
                    previous.Add(file.Id, result.Installed?.Sha256);
                    if (program && result.Installed is null && update is null) install = true;
                }
                else if (result.Change != BuildChange.Identical)
                    notes.Add($"Keeping local files for {label}. See the comparison above.");
            }
        }
        _summary.ClearSelection();
        FitWindow();
        if (previous.Count != 0 && _presenter.AcceptReview(revision, true))
        {
            _onlineReview = new OnlineReview(update, choice.Tools, changes, previous, destination, folders,
                _cast.Checked, _go.Checked, InstallerPreferences.StateKey(_state));
            _apply.Text = install ? "&Install" : "&Update";
            _apply.Enabled = true;
            var what = update is null ? "TrueDat" : changes.Count == 0 ? "MBXHub" : "MBXHub and TrueDat";
            notes.Insert(0, $"Click {_apply.Text.TrimStart('&')} to download and verify {what}.");
        }
        else if (notes.Count == 0) notes.Add("Selected files are up to date.");
        _status.Text = string.Join("\n", notes);
    }

    private async Task<ReplicationPlan> PrepareOnlineAsync(OnlineReview review)
    {
        _status.Text = review.Release is null ? "Preparing the TrueDat update…"
            : $"Downloading and verifying {review.Release.Channel} {review.Release.Label}…";
        var plan = await Task.Run(async () =>
        {
            var source = review.Release is null ? null : await _service.DownloadLiveAsync(review.Release, CancellationToken.None);
            if (review.Changes.Count > 0)
                source = LiveChannelSource.WithTrueDat(source, review.Tools!, review.Changes);
            return _service.PlanLive(_config, review.Destination, source!, review.Cast, review.Go, review.Folders);
        });
        if (plan.Fingerprint != review.StateKey || review.Previous.Any(pair =>
            !plan.Intent.Previous.TryGetValue(pair.Key, out var actual) || actual != pair.Value))
            throw new IOException("The installation changed. Check online again before updating.");
        if (plan.Blocker is not null || !plan.HasChanges)
            throw new InvalidOperationException(plan.Blocker ?? "There are no files to update.");
        if (!InstallerPresenter.CanApplyFromSummary(plan, _state) && !ConfirmReplication(plan))
            throw new OperationCanceledException("Installation canceled. No files were changed.");
        return plan;
    }
}
