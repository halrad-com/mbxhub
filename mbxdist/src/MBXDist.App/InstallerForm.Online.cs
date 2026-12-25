using System.Diagnostics;
using System.Drawing;
using MBXDist.Core.Net;
using FilePick = MBXDist.App.ThreeWaySource.Selection;
using System.Windows.Forms;
using MBXDist.Core.Diff;
using MBXDist.Core.Model;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    private readonly Button _checkOnline = new() { Text = "Check &online", AutoSize = true };
    private readonly Label _channelLabel = Note("Online channel");
    private readonly Button _changeChannel = new() { AutoSize = true };

    private static ReleaseChannel OtherChannel(ReleaseChannel current) =>
        current == ReleaseChannel.Stable ? ReleaseChannel.Preview : ReleaseChannel.Stable;

    private void ShowChannelAction()
    {
        var current = _state.InstalledChannel();
        _channelLabel.Visible = _changeChannel.Visible = current.HasValue;
        if (current is not { } channel) return;
        _channelLabel.Text = $"Online updates    {channel}";
        _changeChannel.Text = $"Check online to switch to {OtherChannel(channel)}…";
        _changeChannel.Enabled = CanCheckOnline;
    }

    // Only this Settings action can authorize a change. It never reuses an old
    // online choice or installs a package from another channel.
    private async Task<(OnlineChoice Choice, ReplicationPlan? Plan)> PrepareChannelChangeAsync()
    {
        var current = _state.InstalledChannel() ?? throw new InvalidOperationException("Choose a channel with Check online first.");
        var target = OtherChannel(current);
        var destination = InstallerPreferences.OwnedDestination(_state);
        if (destination is null || !SameFolder(destination, _presenter.Destination))
            throw new InvalidOperationException("Select the installed MusicBee folder before changing channels.");

        _status.Text = $"Checking {target} online…";
        Trace.TraceInformation("Checking {0} for a switch from {1}.", target, current);
        var releases = await LiveChannelSource.CheckAsync(CancellationToken.None);
        if (!releases.TryGetValue(target, out var release))
            throw new InvalidOperationException($"No {target} build is published. Your channel is still {current}.");

        var folders = _folders;
        var layout = folders.Layout ?? InstallManifest.Default;
        var disk = await Task.Run(() => layout.PeerRoles.ToDictionary(id => id, id =>
        {
            var path = FeedValidation.UnderRoot(folders.For(destination, id), SourceComponent.FileNameFor(id));
            if (layout.Group(id) == "hub" && File.Exists(path + ".pending"))
                throw new IOException("Finish the pending Hub and Shell update before changing channels.");
            return InstalledAt(id, path);
        }));
        if (disk["hub"].File is not { } hub || disk["shell"].File is not { } shell)
            throw new InvalidOperationException("Cannot read both the installed Hub and Shell. Check the destination in Settings.");

        var installed = BuildLabel(hub.ProductVersion);
        if (hub.ProductVersion != shell.ProductVersion)
            installed += $" (Shell {BuildLabel(shell.ProductVersion)})";
        var changes = new[] { release.Compare(hub), release.Compare(shell) };
        if (changes.Contains(BuildChange.Older))
            throw new InvalidOperationException($"{target} {release.Label} is older than the installed {installed}. " +
                $"You can switch when {target} matches or exceeds your installed build.");
        if (changes.Any(change => change is not (BuildChange.Identical or BuildChange.Newer)))
            throw new InvalidOperationException($"Cannot confirm {target} matches or exceeds the installed Hub and Shell. Keeping {current}.");

        bool same = changes.All(change => change == BuildChange.Identical);
        var confirm = new TaskDialogButton(same ? $"Switch to {target}" : $"Update to {target}");
        var keep = new TaskDialogButton($"Stay on {current}");
        var answer = TaskDialog.ShowDialog(this, new TaskDialogPage
        {
            Caption = Text,
            Heading = $"Switch from {current} to {target}?",
            Text = $"Installed    {installed}\n{target}    {release.Label}\n{destination}\n\n" +
                (same ? "This build is already installed. No files will be downloaded."
                      : "MBXDist will update Hub and Shell and check Cast and Go in the bundle.") +
                $"\nFuture online updates will follow {target}." +
                (target == ReleaseChannel.Preview ? " You can return when Stable catches up to your installed build." : ""),
            Buttons = { confirm, keep },
            DefaultButton = keep,
            AllowCancel = true
        });
        if (answer != confirm) throw new OperationCanceledException($"Kept {current}. No files were changed.");

        var choice = new OnlineChoice(release, releases.GetValueOrDefault(current),
            (_sources.SelectedItem as OnlineChoice)?.Tools, null, null);
        if (same)
        {
            await Task.Run(() => _service.RememberCurrentChannel(_config, _state, target, release));
            return (choice, null);
        }

        var review = new OnlineReview(release, null, null, null, [], disk, destination, folders,
            target, false, InstallerPreferences.StateKey(_state));
        return (choice, await PrepareOnlineAsync(review, current));
    }

    private bool _selectingSource;
    private OnlineReview? _onlineReview;
    private bool CanCheckOnline => _state.Replication?.Pending != true &&
        _state.PendingChannel is null && _state.InProgress.Count == 0;
    private bool IsOnline => _sources.SelectedItem is OnlineChoice;

    // A live choice exists only after consent, for this window. The saved channel
    // determines which release to offer, never whether to connect.
    private sealed record OnlineChoice(LiveRelease? Release, LiveRelease? OtherChannel, LiveTrueDat? Tools, string? HubError, string? ToolsError)
    {
        public override string ToString() => Release is not null ? $"Package + {Release.Channel}"
            : Tools is not null ? "Package + TrueDat" : "Package (offline)";
    }

    private sealed record DiskFile(SourceComponent? File, DateTime? Modified, string? Problem = null);

    private sealed record OnlineReview(LiveRelease? Download, LiveTrueDat? Tools, FolderSource? Package,
        SourceInventory? Bundled, IReadOnlyList<FilePick> Changes, IReadOnlyDictionary<string, DiskFile> Installed,
        string Destination, ComponentFolders Folders, ReleaseChannel? Channel, bool OtherChannel, string StateKey);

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
            Text = $"Check MBXDist for its own update, then compare the package and installed files with " +
                (channel is { } current ? $"{current} and TrueDat online." : "MBXHub and TrueDat online.") +
                " Nothing will be installed without your approval.",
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
            if (await OfferInstallerUpdateAsync(token)) { Close(); return; }
            if (IsDisposed || token.IsCancellationRequested) return;
            _status.Text = "Checking MBXHub and TrueDat…";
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
            if (release is not null || tools is not null ||
                hubError is not null && !wasPeer && (_state.InstalledChannel() ?? _options.Channel) is not null)
                choice = new OnlineChoice(release, channels?.Values.FirstOrDefault(r => r.Channel != release?.Channel),
                    tools, hubError, toolsError);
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

        SelectOnlineSource(choice, failure is not null && wasPeer);
        await ChangeSourceAsync();
        if (!IsDisposed && !_presenter.Busy && !IsOnline)
        {
            if (failure is not null) _status.Text = failure + "\n" + _status.Text;
            if (_installerUpdateNote is not null) _status.Text += "\n" + _installerUpdateNote;
        }
    }

    private void SelectOnlineSource(OnlineChoice? choice, bool keepPeer = false)
    {
        _selectingSource = true;
        try
        {
            foreach (var old in _sources.Items.OfType<OnlineChoice>().ToArray()) _sources.Items.Remove(old);
            if (choice is null)
                _sources.SelectedItem = keepPeer ? InstallerPresenter.Peer : InstallerPresenter.Internal;
            else
            {
                _sources.Items.Add(choice);
                _sources.SelectedItem = choice;
                _available.Text = choice.Release is { } release ? $"{release.Channel}  {release.Label}"
                    : choice.Tools is not null ? "TrueDat on halrad.com" : "Online check unavailable";
                ShowSettings(false);
            }
        }
        finally { _selectingSource = false; }
    }

    private DiskFile InstalledAt(string id, string path)
    {
        try
        {
            var file = _service.ReadOnlineDestination(id, path);
            return new(file, file is null ? null : File.GetLastWriteTimeUtc(path));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceWarning("Could not read {0}. {1}", path, ex.Message);
            return new(null, null, $"Cannot read {SourceComponent.FileNameFor(id)}");
        }
    }

    private async Task ReviewOnlineAsync(OnlineChoice choice, int revision, string destination, CancellationToken token)
    {
        _apply.Text = "&Update";
        if (destination.Length == 0 || !Directory.Exists(destination))
        {
            ShowSettings(true);
            _status.Text = "Choose the MusicBee folder or its Plugins folder.";
            return;
        }
        bool Current() => !token.IsCancellationRequested && _presenter.CurrentReview(revision);
        _status.Text = "Comparing the package, online releases and installed files…";
        await PrepareFoldersAsync(token);
        if (!Current()) return;
        var folders = _folders;
        var layout = _listing;
        var notes = new List<string>();
        if (choice.HubError is not null) notes.Add(choice.HubError);
        if (choice.ToolsError is not null) notes.Add(choice.ToolsError);

        FolderSource? package = null;
        SourceInventory? bundled = null;
        var folder = _presenter.SourceFolder;
        try
        {
            if (folder.Length == 0)
            {
                folder = await Task.Run(() => FindBuildFolder(AppContext.BaseDirectory, Environment.CurrentDirectory,
                    layout, token), token) ?? "";
                if (!Current()) return;
                if (folder.Length > 0) _presenter.SelectSourceFolder(folder);
            }
            if (folder.Length > 0)
            {
                package = await Task.Run(() => FolderSource.FromSelection(folder, layout), token);
                if (!Current()) return;
                _service.VerifyFolderFiles(package);
                package.IncludeTrueDat = _trueDat.Checked;
                package.IncludeDiffyCat = _diffyCat.Checked;
                bundled = await package.ReadInventoryAsync(token);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            Trace.TraceWarning("Package unavailable. {0}", ex.Message);
            notes.Add($"Could not read the package. {ex.Message}");
            package = null;
        }
        if (!Current()) return;
        _sourcePath.Text = folder.Length == 0 ? "No local package found." : $"Package    {folder}";
        _locations.Text = $"{_sourcePath.Text}\nInstalled in    {destination}";
        _trueDat.Enabled = !InstalledHere("truedat") && (choice.Tools is not null || package?.HasTrueDat == true || _trueDat.Checked);
        _diffyCat.Enabled = !InstalledHere("diffycat") && (package?.HasDiffyCat == true || _diffyCat.Checked);
        _components.Columns[2].HeaderText = "Package";
        ShowFiles(bundled);

        var targets = new Dictionary<string, string>();
        foreach (var id in layout.Roles)
        {
            if (SourceComponent.IsTrueDat(id) && !_trueDat.Checked || layout.Group(id) == "diffycat" && !_diffyCat.Checked)
                continue;
            if (NeedsLibrary(id))
            {
                if (layout.Group(id) == id) notes.Add($"Choose the {layout.DisplayName(id)} folder in Settings.");
                continue;
            }
            targets[id] = FeedValidation.UnderRoot(folders.For(destination, id), SourceComponent.FileNameFor(id));
        }
        if (targets.TryGetValue("truedat", out var toolPath))
            _locations.Text += $"\nTrueDat    {Path.GetDirectoryName(toolPath)}";
        var disk = await Task.Run(() => targets.ToDictionary(pair => pair.Key, pair =>
        {
            token.ThrowIfCancellationRequested();
            return InstalledAt(pair.Key, pair.Value);
        }), token);
        if (!Current()) return;

        SourceComponent? InPackage(string id) => bundled?.Components.SingleOrDefault(f => f.Id == id);
        var release = choice.Release;
        var changes = new List<FilePick>();
        var core = layout.PeerRoles.Where(id => layout.Group(id) == "hub").ToArray();
        var optional = layout.PeerRoles.Except(core).ToArray();
        var pair = core.Select(InPackage).OfType<SourceComponent>().ToArray();
        var paired = pair.Length == core.Length && pair.All(f => f.Version == pair[0].Version && f.ProductVersion == pair[0].ProductVersion);
        bool matchesChannel = paired && release is not null && pair.All(f => release.Compare(f) == BuildChange.Identical);
        // A downloaded Preview package must not silently move a Stable installation.
        bool unconfirmed = release is null && (_state.InstalledChannel() ?? _options.Channel) is not null;
        bool otherChannel = !matchesChannel && (unconfirmed ||
            choice.OtherChannel is { } other && pair.Any(f => other.Compare(f) == BuildChange.Identical)
            || release is { Channel: ReleaseChannel.Stable } && pair.Any(f => release.Compare(f) == BuildChange.Older));
        var packageOrder = core.Select(id => BuildComparison.Compare(disk[id].File, InPackage(id),
            disk[id].Modified, package?.ModifiedUtc(id))).ToArray();
        var onlineOrder = core.Select(id => release?.Compare(disk[id].File) ?? BuildChange.Unavailable).ToArray();
        static bool Upgrade(BuildChange[] order) => order.All(c => c is BuildChange.Identical or BuildChange.Newer or BuildChange.Absent)
            && order.Any(c => c != BuildChange.Identical);
        bool readable = core.All(id => disk[id].Problem is null);
        bool useBundle = readable && paired && !otherChannel && Upgrade(packageOrder);
        bool download = readable && Upgrade(onlineOrder);
        if (download && useBundle)
        {
            // Prefer an already packaged signed pair at the same build. An
            // unknown stamp is not evidence that the package is newer.
            var order = release!.Compare(pair[0]);
            useBundle = order == BuildChange.Older
                || matchesChannel && pair.All(f => package!.SignatureOf(f.Id) == MBXDist.Core.Verify.SignatureState.Halrad);
            download = !useBundle;
        }
        if (release is not null && onlineOrder.All(c => c == BuildChange.Identical) &&
            _state.InstalledChannel() is null && InstallerPreferences.OwnedDestination(_state) is not null)
        {
            var draft = InstallerPreferences.Load(_config, _state);
            _state = _service.RememberCurrentChannel(_config, _state, release.Channel);
            ShowChannelAction();
            draft?.Save(_config, _state);
        }

        string Describe(SourceComponent? file, DateTime? date, string absent)
        {
            if (file is null) return absent;
            if (SourceComponent.HelperIds.Contains(file.Id) && date is { } time)
                return time.ToLocalTime().ToString("MMM d, yyyy h:mm tt");
            return BuildLabel(file.ProductVersion);
        }
        void Row(string id, string online, string action)
        {
            var local = disk[id];
            var file = InPackage(id);
            var name = layout.DisplayName(id);
            var index = _summary.Rows.Add(name, Describe(file, package?.ModifiedUtc(id), "—"),
                Describe(local.File, local.Modified, local.Problem ?? "Not installed"), action, online);
            var row = _summary.Rows[index];
            row.Tag = id;
            row.Cells[1].ToolTipText = file is null ? package?.Unavailable.GetValueOrDefault(id) ?? "No package file"
                : $"{package!.Root}\n{file.FileName}\n{file.ProductVersion}";
            row.Cells[2].ToolTipText = targets[id];
            row.Cells[3].Style.ForeColor = action is "Download" or "Copy from package"
                ? Shade(Color.RoyalBlue, Color.LightSkyBlue) : ResultColor(action);
        }
        string CurrentResult(string id, SourceComponent? web)
        {
            var installed = disk[id];
            if (installed.Problem is not null) return installed.Problem;
            var file = InPackage(id);
            if (file is null && web is null) return package?.Unavailable.GetValueOrDefault(id) ?? "No release available";
            if (installed.File is null) return "Not installed";
            return installed.File == file || installed.File == web ? "Up to date" : "Keep installed file";
        }

        if (useBundle) changes.AddRange(pair.Select(file => new FilePick(file, true)));
        for (int i = 0; i < core.Length; i++)
        {
            var id = core[i];
            string action = disk[id].Problem ?? (download ? "Download" : useBundle ? "Copy from package"
                : onlineOrder[i] == BuildChange.Identical ? "Up to date"
                : otherChannel ? "Keep current channel" : CurrentResult(id, null));
            Row(id, release?.Label ?? "Unavailable", action);
        }
        if (!readable) notes.Add("The Hub and Shell must be updated together. Check the installed files.");
        if (pair.Length != 0 && !paired) notes.Add("The package does not have a matching Hub and Shell pair.");
        if (otherChannel && pair.Length > 0)
            notes.Add(unconfirmed ? "Could not confirm the Hub channel. Choose Use local files to review the package separately."
                : "The packaged Hub is outside the selected channel.");
        if (package?.DiffyCatNotice is { } notice) notes.Add(notice);

        foreach (var id in optional)
        {
            // The channel advertises one ZIP. Its optional files become known
            // only after the user requests that update.
            var local = disk[id];
            var pick = local.Problem is not null || otherChannel ? null :
                ThreeWaySource.Choose(local.File, local.Modified, InPackage(id), package?.ModifiedUtc(id), null, null);
            if (!download && pick is not null) changes.Add(pick);
            Row(id, release is null ? "Unavailable" : "With Hub",
                local.Problem ?? (download ? "Checked with bundle on Update" : pick is not null ? "Copy from package"
                    : otherChannel ? "Keep current channel" : InPackage(id) is null && release is not null
                    ? "Checked with Hub update" : CurrentResult(id, null)));
        }
        foreach (var id in targets.Keys.Except(layout.PeerRoles))
        {
            var local = disk[id];
            var web = choice.Tools?.Components.SingleOrDefault(f => f.Id == id);
            var modified = choice.Tools?.ModifiedUtc(id);
            var pick = local.Problem is not null ? null : ThreeWaySource.Choose(local.File, local.Modified,
                InPackage(id), package?.ModifiedUtc(id), web, modified);
            if (pick is { Packaged: false })
            {
                try { LiveTrueDat.CheckHelper(pick.File, choice.Tools!.Proof); }
                catch (InvalidDataException ex)
                {
                    notes.Add(ex.Message);
                    pick = ThreeWaySource.Choose(local.File, local.Modified, InPackage(id), package?.ModifiedUtc(id), null, null);
                }
            }
            if (pick is not null) changes.Add(pick);
            Row(id, Describe(web, modified, "—"), pick is null ? CurrentResult(id, web)
                : pick.Packaged ? "Copy from package" : "Download");
        }
        if (!_trueDat.Checked && choice.Tools is { } tools)
        {
            var app = tools.Components.Single(file => file.Id == "truedat");
            _summary.Rows.Add(layout.DisplayName(app.Id), package?.HasTrueDat == true ? "Available" : "—",
                "Not installed", "Optional in Settings", BuildLabel(app.ProductVersion));
        }
        if (targets.ContainsKey("truedat"))
            ShowParts("truedat", _opened.Contains("truedat") ||
                changes.Any(item => layout.PartOf(item.File.Id) == "truedat") ||
                layout.Helpers.Any(id => disk.GetValueOrDefault(id)?.Problem is not null));
        _summary.ClearSelection();
        FitWindow();

        if ((download || changes.Count > 0) && _presenter.AcceptReview(revision, true))
        {
            _onlineReview = new OnlineReview(download ? release : null, choice.Tools, package, bundled, changes,
                disk, destination, folders, download || useBundle && matchesChannel ? release?.Channel : null, otherChannel,
                InstallerPreferences.StateKey(_state));
            bool fresh = (download || useBundle) && disk["hub"].File is null;
            _apply.Text = fresh ? "&Install" : "&Update";
            _apply.Enabled = true;
            notes.Insert(0, $"Click {_apply.Text.TrimStart('&')} to apply the changes shown.");
        }
        else if (notes.Count == 0) notes.Add("No newer files to install.");
        if (_installerUpdateNote is not null) notes.Add(_installerUpdateNote);
        _status.Text = string.Join("\n", notes);
    }

    private async Task<ReplicationPlan> PrepareOnlineAsync(OnlineReview review, ReleaseChannel? switchFrom = null)
    {
        _status.Text = review.Download is { } release
            ? $"Downloading and verifying {release.Channel} {release.Label}…" : "Preparing the selected files…";
        var plan = await Task.Run(async () =>
        {
            var selected = review.Changes.ToList();
            LiveChannelSource? online = null;
            if (review.Download is { } hub)
            {
                online = await _service.DownloadLiveAsync(hub, CancellationToken.None);
                foreach (var id in (review.Folders.Layout ?? InstallManifest.Default).PeerRoles)
                {
                    var installed = review.Installed[id];
                    if (installed.Problem is not null) continue;
                    var offered = online.Inventory.Components.SingleOrDefault(file => file.Id == id);
                    if ((review.Folders.Layout ?? InstallManifest.Default).Group(id) == "hub")
                    {
                        if (offered is null) throw new InvalidDataException("The Hub bundle is incomplete.");
                        selected.Add(new FilePick(offered, false));
                        continue;
                    }
                    var packaged = review.OtherChannel ? null : review.Bundled?.Components.SingleOrDefault(file => file.Id == id);
                    var pick = ThreeWaySource.Choose(installed.File, installed.Modified, packaged,
                        review.Package?.ModifiedUtc(id), offered, online.ModifiedUtc(id));
                    if (pick is not null) selected.Add(pick);
                }
            }
            var downloads = review.Changes.Where(item => !item.Packaged).Select(item => item.File).ToList();
            if (downloads.Count > 0)
                online = LiveChannelSource.WithTrueDat(online, review.Tools!, downloads);
            var source = new ThreeWaySource(review.Package, review.Bundled, online, review.Channel, selected);
            return _service.PlanComparison(_config, review.Destination, source, review.Folders, switchFrom);
        });
        if (plan.Fingerprint != review.StateKey || plan.Intent.Components.Any(file =>
            !plan.Intent.Previous.TryGetValue(file.Id, out var actual) || actual != review.Installed[file.Id].File?.Sha256))
            throw new IOException("The installation changed. Check online again before updating.");
        if (plan.Blocker is not null || !plan.HasChanges)
            throw new InvalidOperationException(plan.Blocker ?? "There are no files to update.");
        bool confirmedSwitch = switchFrom is not null && plan.Warning is null;
        if (!confirmedSwitch && !InstallerPresenter.CanApplyFromSummary(plan, _state) && !ConfirmReplication(plan))
            throw new OperationCanceledException("Installation canceled. No files were changed.");
        return plan;
    }
}
