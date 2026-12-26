using System.Drawing;
using System.Net;
using System.Windows.Forms;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.Verify;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    private readonly Button _scanAgain = new() { Text = "Scan &again", AutoSize = true };
    private readonly CheckBox _sharingOnly = new() { Text = "S&haring only", AutoSize = true, Margin = new Padding(10, 6, 6, 3) };
    private readonly Button _browseSource = new() { Text = "Choose &source…", AutoSize = true };
    private readonly Label _sourcePath = Note("Source folder");
    private readonly Label _details = Note("Running build and TrueDat results");
    private readonly ListView _hubs = new()
    {
        View = View.Details, MultiSelect = false, FullRowSelect = true, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable,
        Dock = DockStyle.Top, Height = 132, AccessibleName = "Advertised Hubs"
    };
    private readonly FlowLayoutPanel _choices = new() { AutoSize = true, Dock = DockStyle.Top };
    private readonly CheckBox _cast = new() { Text = "MBX&Cast", AutoSize = true };
    private readonly CheckBox _go = new() { Text = "MBX&Go", AutoSize = true };
    private readonly CheckBox _trueDat = new() { Text = "&TrueDat + 4 helpers", AutoSize = true };
    private readonly CheckBox _diffyCat = new() { Text = "&DiffyCat", AutoSize = true };
    private readonly DataGridView _components = new()
    {
        AccessibleName = "Installed and offered files", Height = 201, Dock = DockStyle.Top,
        RowHeadersVisible = false, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        BackgroundColor = SystemColors.Window, MultiSelect = false
    };

    private readonly HubDiscovery _discovery = new();
    private readonly Dictionary<Uri, DiscoveredHub> _found = new();
    private readonly HashSet<Uri> _validated = new();
    private CancellationTokenSource? _scan;
    private ReplicationPlan? _replication;
    private bool _redrawing;
    private bool _selecting;
    private string? _preferredHubId;
    private readonly Label _preferenceError = Note("Remember selection");
    private bool IsPeer => _sources.SelectedItem is InstallerPresenter.Peer;
    private DiscoveredHub? Selection => _hubs.SelectedItems.Count == 1 ? _hubs.SelectedItems[0].Tag as DiscoveredHub : null;

    private void AddPeerControls()
    {
        _hubs.Columns.Add("Hub", 138);
        _hubs.Columns.Add("Address", 166);
        _hubs.Columns.Add("Running", 162);
        _hubs.Columns.Add("Peer Distribution", 164);
        _hubs.Columns.Add("TrueDat", 256);
        Row(_hubs);
        Row(_details);
        Row(_sourcePath);
        _preferenceError.Visible = false;
        _choices.Controls.AddRange([new Label { Text = "MBXHub + Shell", AutoSize = true, Margin = new Padding(3, 4, 14, 3) }, _cast, _go, _trueDat, _diffyCat]);
        Row(_choices);
        _components.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _components.DefaultCellStyle.Padding = new Padding(3, 1, 3, 1);
        foreach (var (name, weight) in new[] { ("File", 15), ("Found on disk", 29), ("Offered", 20), ("Action", 11) })
            _components.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable });
        _components.Columns.Add(new DataGridViewLinkColumn { HeaderText = "Install to (change…)", FillWeight = 25,
            TrackVisitedState = false, SortMode = DataGridViewColumnSortMode.NotSortable });
        _components.CellContentClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == 4 && _components.Rows[e.RowIndex].Tag is string id)
                ChooseComponentFolder(id, e.RowIndex);
        };
        _summary.CellClick += (_, e) => { ToggleParts(e.RowIndex); ReadOther(e.RowIndex); };
        _summary.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Space || _summary.CurrentRow is not { } row) return;
            e.Handled = true;
            ToggleParts(row.Index);
            ReadOther(row.Index);
        };
        _components.RowHeightChanged += (_, _) => FitFiles();
        Row(_components);
        _scanAgain.Click += async (_, _) => await ScanAsync();
        _browseSource.Click += async (_, _) => await BrowseSourceAsync();
        _sharingOnly.CheckedChanged += async (_, _) =>
        {
            var selected = Selection;
            DrawHubs(selected);
            if (_scan is null) await ReviewAsync();
        };
        _hubs.SelectedIndexChanged += async (_, _) =>
        {
            if (_redrawing || _scan is not null || !IsPeer) return;
            if (Selection is { Advertised: true, Conflict: false } selected)
                _preferredHubId = selected.HubId;
            await ReviewSelectionAsync();
        };
        foreach (var box in new[] { _cast, _go, _trueDat, _diffyCat })
            box.CheckedChanged += async (_, _) => { if (!_selecting) await ReviewSelectionAsync(); };
    }

    private bool InstalledHere(string id) => _disk.Copies(id).Any(copy => SameFolder(copy.Folder, TargetLabel(id)));

    // Everything installed is always compared. A box only adds a component that is not installed yet.
    private void SelectInstalled()
    {
        _selecting = true;
        foreach (var (box, id) in new[] { (_cast, "cast"), (_go, "go"), (_trueDat, "truedat"), (_diffyCat, "diffycat") })
            if (InstalledHere(id)) box.Checked = true;
        _selecting = false;
    }

    private async Task ReviewSelectionAsync()
    {
        RememberSelection();
        await ReviewAsync();
    }

    private void RememberSelection()
    {
        // Keep the offline folder and tool choices when a live update changes the state key.
        if (!_loaded || _presenter.Busy || _state.Replication?.Pending == true
            || (_sources.SelectedItem is not string && !IsOnline)) return;
        try
        {
            new InstallerPreferences(IsPeer, _presenter.SourceFolder, _preferredHubId,
                _presenter.Destination, _cast.Checked, _go.Checked)
            {
                Folders = _folders, TrueDat = _trueDat.Checked, DiffyCat = _diffyCat.Checked
            }.Save(_config, _state);
            _preferenceError.Visible = false;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _preferenceError.Text = $"Could not remember these choices. {ex.Message}";
            _preferenceError.Visible = true;
        }
    }

    private async Task BrowseSourceAsync()
    {
        using var picker = new FolderBrowserDialog { Description = $"Source — copy from this build folder or its {(_folders.Layout ?? InstallManifest.Default).SourceFolder} subfolder",
            UseDescriptionForTitle = true, SelectedPath = _presenter.SourceFolder, ShowNewFolderButton = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        _presenter.SelectSourceFolder(picker.SelectedPath);
        if (IsPeer) _sources.SelectedItem = InstallerPresenter.Internal;
        else await ReviewSelectionAsync();
    }

    private void ShowSourceControls()
    {
        bool local = _sources.SelectedItem is string;
        _available.Visible = _sources.SelectedItem is ReleaseChannel || IsOnline;
        _review.Text = PendingHeld ? "&Review current files" : IsOnline ? "Use &local files" : "&Refresh";
        _review.Visible = _sources.SelectedItem is not null;
        _hubs.Visible = _details.Visible = _scanAgain.Visible = _sharingOnly.Visible = IsPeer;
        _summary.Columns[1].HeaderText = IsPeer ? "Peer" : local || IsOnline ? "Package" : "Source";
        _summary.Columns[4].Visible = IsOnline;
        _offlinePackage.Visible = IsOnline;
        _sourcePath.Visible = _diffyCat.Visible = local && !IsPeer || IsOnline;
        _trueDat.Visible = local && !IsPeer || IsOnline;
        _choices.Visible = local || IsOnline;
        _cast.Visible = _go.Visible = local;
        _browseSource.Visible = _components.Visible = local || IsOnline;
        ShowLibraryPicker();
        _browseSource.Text = IsPeer ? "Use a source &folder…" : "Choose &source…";
        _apply.Visible = _sources.SelectedItem is not null;
        if (_sources.SelectedItem is null) ShowSettings(true);
        if (IsPeer && !_hubs.IsHandleCreated) _ = _hubs.Handle;
        if (_inputs.Visible) ShowLibraryPicker();
    }

    private async Task ChangeSourceAsync()
    {
        CancelScan();
        ShowSourceControls();
        if (IsPeer && !PendingHeld) await ScanAsync();
        else await ReviewAsync();
    }

    private void CancelScan()
    {
        _scan?.Cancel();
        _scan?.Dispose();
        _scan = null;
        _hubs.Enabled = true;
    }

    private async Task ScanAsync()
    {
        CancelScan();
        CancelReview();
        _presenter.BeginReview();
        _scan = new CancellationTokenSource();
        var token = _scan.Token;
        _hubs.Enabled = false;
        _found.Clear();
        _validated.Clear();
        DrawHubs(null);
        ResetOffer();
        ShowStep(Step.Checking);
        _status.Text = "Listening for MBXHub advertisements…";
        var progress = new Progress<DiscoveredHub>(hub =>
        {
            if (token.IsCancellationRequested || _scan is null || _scan.Token != token) return;
            _found[hub.Endpoint] = hub;
            DrawHubs(null);
        });
        try
        {
            var hubs = await Task.Run(() => _discovery.DiscoverAsync(token, progress), token);
            if (token.IsCancellationRequested) return;
            _found.Clear();
            foreach (var hub in hubs) _found.Add(hub.Endpoint, hub);
            // Only the final scan can tell whether two addresses claim the same preferred ID.
            DrawHubs(InstallerPresenter.PreferredHub(hubs, _preferredHubId, _state.Replication));
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _status.Text = $"{ex.Message} Scan again or browse for a folder.";
                ShowStep(Step.Incomplete, "Could not find a sharing Hub.");
            }
            return;
        }
        finally
        {
            if (!token.IsCancellationRequested) CancelScan();
        }
        await ReviewAsync();
    }

    private void DrawHubs(DiscoveredHub? preferred)
    {
        ListViewItem? selection = null;
        _redrawing = true;
        _hubs.BeginUpdate();
        try
        {
            _hubs.Items.Clear();
            foreach (var hub in _found.Values.Where(h => InstallerPresenter.VisibleHub(h, _sharingOnly.Checked)))
            {
                string name = hub.Conflict ? $"{hub.Name} (duplicate ID)" : hub.Name;
                var status = InstallerPresenter.PeerStatus(hub, _validated.Contains(hub.Endpoint));
                var scan = InstallerPresenter.TrueDat(hub, DateTimeOffset.UtcNow);
                var row = new ListViewItem(new[] { name, Address(hub), hub.RunningVersion, status, scan.Column }) { Tag = hub };
                _hubs.Items.Add(row);
                if (preferred?.Endpoint == hub.Endpoint) selection = row;
            }
        }
        finally
        {
            _hubs.EndUpdate();
            if (selection is not null)
            {
                selection.Selected = selection.Focused = true;
                selection.EnsureVisible();
            }
            _redrawing = false;
        }
    }

    private static string Address(DiscoveredHub hub) => $"{hub.Endpoint.Host}:{hub.Endpoint.Port}";

    private string SelectionHint()
    {
        if (_scan is not null) return "Listening for MBXHub advertisements…";
        const string retry = "Scan again or browse for a folder.";
        if (_found.Count == 0)
        {
            var offline = _state.Replication is { HubId: not null } prior ? $"{prior.Name} is offline. " : "";
            return offline + "No Hub advertisements were received. " + retry;
        }
        if (_hubs.Items.Count == 0) return "No Hubs advertise Peer Distribution. Clear Sharing only or browse for a folder.";
        if (_state.Replication is { HubId: not null } saved && !_found.Values.Any(h => h.HubId == saved.HubId))
            return $"{saved.Name} is offline or its identity changed. Select another Hub, scan again or browse for a folder.";
        if (_found.Values.Any(h => h.Conflict)) return "Several addresses have the same Hub ID. Select a Hub by address.";
        return "Select a Hub to see its running build, TrueDat results and available files.";
    }

    private bool NeedsLibrary(string id) => _disk.Libraries.Count > 1 && _folders.Library is null && (id switch
    {
        "diffycat" => _folders.DiffyCat is null,
        "truedat" => _folders.TrueDat is null,
        _ => SourceComponent.HelperIds.Contains(id) && _folders.TrueDat is null
    });

    private string TargetLabel(string id) => _presenter.Destination.Length == 0 ? "Choose destination…"
        : NeedsLibrary(id) ? "Choose library…" : _folders.For(_presenter.Destination, id);

    // Keep the build stamp visible when two builds share the same release version.
    private static string BuildLabel(string version)
    {
        int marker = version.LastIndexOf(".build-", StringComparison.Ordinal);
        if (marker > 0) return $"{version.Split('+')[0]} · {version[(marker + 7)..]}";
        if (version.StartsWith("0.0.0.0+sha256-", StringComparison.Ordinal)) return "SHA-256 " + version.Split('-')[1];
        return version;
    }

    private void ShowFiles(SourceInventory? inventory = null, ReplicationPlan? plan = null, Dictionary<string, string>? excluded = null)
    {
        _components.Rows.Clear();
        var plugins = _presenter.Destination;
        foreach (var id in IsPeer ? SourceComponent.Ids : SourceComponent.FolderIds)
        {
            if (SourceComponent.HelperIds.Contains(id) && !_trueDat.Checked) continue;
            var item = plan?.Items.FirstOrDefault(row => row.Id == id);
            var offered = inventory?.Components.FirstOrDefault(c => c.Id == id)?.ProductVersion;
            var target = TargetLabel(id);
            var copies = _disk.Copies(id);
            var preferred = copies.FirstOrDefault(copy => SameFolder(copy.Folder, target)) ?? copies.FirstOrDefault();
            var found = preferred is null ? (plugins.Length == 0 ? "Choose MusicBee" : "Not found")
                : $"{preferred.Folder}\n{BuildLabel(preferred.Version)}";
            if (copies.Count > 1) found += $"   (+{copies.Count - 1} more)";
            if (item is { Installed: not "Absent" } && !NeedsLibrary(id))
                found = $"{target}\n{BuildLabel(item.Installed)}" + (copies.Count > 1 ? $"   (+{copies.Count - 1} more)" : "");
            bool optionalTool = id == "truedat" && _trueDat.Enabled && !_trueDat.Checked
                || id == "diffycat" && _diffyCat.Enabled && !_diffyCat.Checked;
            var from = offered ?? (inventory is null ? "—" : optionalTool ? "Available" : "Unavailable");
            var action = optionalTool ? "Not selected" : excluded?.GetValueOrDefault(id) ?? item?.Action ?? "";
            var index = _components.Rows.Add(SourceComponent.FileNameFor(id), found, BuildLabel(from), action, target);
            var row = _components.Rows[index];
            row.Tag = id;
            row.Cells[1].ToolTipText = string.Join("\n", copies.Select(c => $"{c.Folder}   {c.Version}"));
            row.Cells[2].ToolTipText = InstallerPresenter.WithSignature(from, item);
            if (copies.Count > 1) row.Cells[1].Style.ForeColor = Shade(Color.DarkRed, Color.LightCoral);
            row.Cells[4].ToolTipText = id is "hub" or "shell" ? "Change the MusicBee folder for Hub and Shell"
                : SourceComponent.HelperIds.Contains(id) ? "Change the folder for TrueDat and its four helpers"
                : "Change folder or use the default";
        }
        _components.ClearSelection();
        FitFiles();
    }

    // Show every file without a scroll bar inside the list.
    private void FitFiles() => _components.Height = _components.ColumnHeadersHeight
        + _components.Rows.GetRowsHeight(DataGridViewElementStates.Visible) + 4;

    private async Task BrowseComponentFolderAsync(string id)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = id == "truedat" ? "Install TrueDat and its four helpers in this folder"
                : $"Install {SourceComponent.FileNameFor(id)} in this folder",
            UseDescriptionForTitle = true, SelectedPath = _folders.For(_presenter.Destination, id),
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) await SetComponentFolderAsync(id, dialog.SelectedPath);
    }

    private async void ChooseComponentFolder(string id, int row)
    {
        if (id is "hub" or "shell" || _presenter.Destination.Length == 0)
        {
            await BrowseMusicBeeAsync();
            return;
        }
        if (SourceComponent.HelperIds.Contains(id)) id = "truedat";
        var menu = new ContextMenuStrip();
        menu.Closed += (_, _) => { if (!IsDisposed) BeginInvoke(new Action(menu.Dispose)); else menu.Dispose(); };
        menu.Items.Add("Change folder…", null, async (_, _) => await BrowseComponentFolderAsync(id));
        menu.Items.Add("Use default", null, async (_, _) => await SetComponentFolderAsync(id, null));
        foreach (var copy in _disk.Copies(id))
        {
            if (SameFolder(copy.Folder, _folders.For(_presenter.Destination, id))) continue;
            menu.Items.Add("Use " + copy.Folder.Replace("&", "&&"), null, async (_, _) =>
                await SetComponentFolderAsync(id, copy.Folder));
        }
        var cell = _components.GetCellDisplayRectangle(4, row, true);
        menu.Show(_components, cell.Left, cell.Bottom);
    }

    private async Task SetComponentFolderAsync(string id, string? folder)
    {
        if (folder is not null && InstallerPresenter.ValidateDestination(folder) is { } error)
        {
            ShowLibraryPicker();
            _status.Text = error;
            return;
        }
        if (id == "truedat") _suggestTrueDat = false;
        _folders = id switch
        {
            "cast" => _folders with { Cast = folder },
            "go" => _folders with { Go = folder },
            "truedat" => _folders with { TrueDat = folder },
            "diffycat" => _folders with { DiffyCat = folder },
            _ => _folders
        };
        _rescan = true;
        await ReviewSelectionAsync();
    }

    private void ResetOffer()
    {
        _apply.Text = "&Update";
        _summary.Rows.Clear();
        _cast.Enabled = _go.Enabled = _trueDat.Enabled = _diffyCat.Enabled = false;
        ShowFiles();
        _components.Columns[2].HeaderText = "Offered";
        _details.Text = "";
    }

    private static bool HasHubAndShell(FolderSource build) =>
        File.Exists(build.PathFor("hub")) && File.Exists(build.PathFor("shell"));

    private static string? FindBundledBuild(string appFolder, string config)
    {
        try
        {
            var layout = InstallManifest.Load(config);
            var folder = FeedValidation.UnderRoot(appFolder, layout.SourceFolder);
            if (!Directory.Exists(folder)) return null;
            var build = new FolderSource(folder, layout);
            if (!HasHubAndShell(build)) return null;
            System.Diagnostics.Trace.TraceInformation("Using the bundled build in {0}.", build.Root);
            return build.Root;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceInformation("Keeping the saved source. {0}", ex.Message);
            return null;
        }
    }

    internal static string? FindBuildFolder(string appFolder, string workingFolder, InstallManifest layout, CancellationToken token)
    {
        var starts = new[] { appFolder, workingFolder }.Select(Path.TrimEndingDirectorySeparator).ToArray();
        var candidates = starts.Concat(starts.Select(Path.GetDirectoryName).OfType<string>());
        foreach (var folder in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var build = FolderSource.FromSelection(folder, layout);
                if (!HasHubAndShell(build)) continue;
                System.Diagnostics.Trace.TraceInformation("Found a local build in {0}.", build.Root);
                return build.Root;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                System.Diagnostics.Trace.TraceInformation("Skipped build folder {0}. {1}", folder, ex.Message);
            }
        }
        return null;
    }

    private async Task PrepareFoldersAsync(CancellationToken token)
    {
        // Receiver preferences win over the template. Never reload defaults into pending work.
        if (!PendingHeld)
        {
            var layout = await Task.Run(() => InstallManifest.Load(_config), token);
            if (token.IsCancellationRequested) return;
            _listing = layout;
            if (!layout.SameLayout(_folders.Layout ?? InstallManifest.Default))
            {
                _folders = _folders with { Layout = layout };
                await DiscoverDestinationAsync(token);
                if (token.IsCancellationRequested) return;
            }
        }
        if ((_sources.SelectedItem is InstallerPresenter.Internal || IsOnline) && _suggestTrueDat && _presenter.Destination.Length > 0)
        {
            if (_disk.SuggestedTrueDat is { } path && _folders.TrueDat is null &&
                (_folders.Layout ?? InstallManifest.Default).SameLayout(InstallManifest.Default))
            {
                _folders = _folders with { TrueDat = path };
                System.Diagnostics.Trace.TraceInformation("Suggested the existing TrueDat folder {0}.", path);
                RememberSelection();
            }
            _suggestTrueDat = false;
        }
        SelectInstalled();
        ShowLibraryPicker();
    }

    private async Task ReviewLocalAsync(int revision, string destination, CancellationToken token)
    {
        await PrepareFoldersAsync(token);
        if (token.IsCancellationRequested) return;
        ResetOffer();
        if (_sources.SelectedItem is null) { _status.Text = "Choose Peer or Internal to see the available builds."; return; }
        IReplicationSource source;
        if (IsPeer)
        {
            if (_scan is not null || Selection is not { } hub) { ShowSettings(true); _status.Text = SelectionHint(); return; }
            _details.Text = $"{hub.Name}  ·  {Address(hub)}  ·  Running {hub.RunningVersion}  ·  Build {hub.BuildId ?? "unknown"}"
                + $"\nTrueDat  ·  {InstallerPresenter.TrueDat(hub, DateTimeOffset.UtcNow).Details}";
            if (hub.Conflict) _details.Text += "\nDuplicate Hub ID. Confirm the address before replicating.";
            if (!hub.Advertised) { _status.Text = $"Peer Distribution  ·  {hub.Status}. Choose a sharing Hub or browse for a folder."; return; }
            _validated.Remove(hub.Endpoint);
            var row = _hubs.SelectedItems[0];
            row.SubItems[3].Text = hub.Status;
            source = new PeerSource(hub);
        }
        else
        {
            if (_presenter.SourceFolder.Length == 0 && !PendingHeld)
            {
                _status.Text = "Looking for a build near MBXDist…";
                var layout = _folders.Layout ?? InstallManifest.Default;
                var detected = await Task.Run(() => FindBuildFolder(AppContext.BaseDirectory, Environment.CurrentDirectory, layout, token), token);
                if (token.IsCancellationRequested) return;
                _presenter.SelectSourceFolder(detected);
            }
            var folder = _presenter.SourceFolder;
            _sourcePath.Text = folder.Length == 0 ? "" : $"Copy from  {folder}";
            if (folder.Length == 0)
            {
                ShowSettings(true);
                _status.Text = "Choose the build folder once. MBXDist will remember it.";
                return;
            }
            _status.Text = "Checking the source folder…";
            var sourceLayout = _folders.Layout;
            var (resolved, hasTrueDat, hasDiffyCat) = await Task.Run(() =>
            {
                var build = FolderSource.FromSelection(folder, sourceLayout);
                return (build, build.HasTrueDat, build.HasDiffyCat);
            }, token);
            if (token.IsCancellationRequested) return;
            _sourcePath.Text = $"Copy from  {resolved.Root}";
            _trueDat.Enabled = !InstalledHere("truedat") && (_trueDat.Checked || hasTrueDat);
            _diffyCat.Enabled = !InstalledHere("diffycat") && (_diffyCat.Checked || hasDiffyCat);
            _service.VerifyFolderFiles(resolved);
            resolved.IncludeTrueDat = _trueDat.Checked;
            resolved.IncludeDiffyCat = _diffyCat.Checked;
            source = resolved;
        }

        _locations.Text = $"Source    {(source is FolderSource local ? local.Root : ((PeerSource)source).Hub.Name)}\nDestination    {destination}";
        _status.Text = "Checking for updates…";
        SourceInventory inventory;
        try { inventory = await source.ReadInventoryAsync(token); }
        catch (Exception ex) when (source is PeerSource && !token.IsCancellationRequested)
        {
            var status = ex switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } => "Access required",
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "Not advertised",
                HttpRequestException { StatusCode: null } or OperationCanceledException => "No response",
                _ => "Unavailable"
            };
            _hubs.SelectedItems[0].SubItems[3].Text = status;
            _status.Text = $"{status}. {ex.Message} Scan again or browse for a folder.";
            return;
        }
        if (token.IsCancellationRequested) return;
        if (source is FolderSource { DiffyCatNotice: { } notice }) _sourcePath.Text += "\n" + notice;
        if (source is PeerSource peer)
        {
            _validated.Add(peer.Hub.Endpoint);
            _hubs.SelectedItems[0].SubItems[3].Text = InstallerPresenter.PeerStatus(peer.Hub, true);
        }
        var name = source is PeerSource selected ? selected.Hub.Name : "folder";
        _components.Columns[2].HeaderText = $"From {name}";
        _cast.Enabled = !InstalledHere("cast") && (_cast.Checked || inventory.Components.Any(c => c.Id == "cast"));
        _go.Enabled = !InstalledHere("go") && (_go.Checked || inventory.Components.Any(c => c.Id == "go"));
        ShowFiles(inventory);
        bool trueDat = !IsPeer && _trueDat.Checked, diffyCat = !IsPeer && _diffyCat.Checked;
        var excluded = source is FolderSource buildSource
            ? new Dictionary<string, string>(buildSource.Unavailable) : new Dictionary<string, string>();
        foreach (var id in SourceComponent.FolderIds)
            if (NeedsLibrary(id) && (id == "diffycat" ? diffyCat : trueDat)) excluded.TryAdd(id, "Choose a folder in Settings");
        _status.Text = "Checking installed files…";
        var error = await Task.Run(() => InstallerPresenter.ValidateDestination(destination), token);
        if (token.IsCancellationRequested) return;
        if (error is not null) { ShowSettings(true); _status.Text = error; return; }

        // Pass saved choices through even when the source omits an optional file.
        bool cast = _cast.Checked, go = _go.Checked;
        var folders = _folders;
        bool replacing = _replacing && _state.Replication?.Pending == true;
        var plan = await Task.Run(() => _service.PlanReplication(_config, destination, source, inventory, cast, go,
            folders, trueDat, diffyCat, excluded, replacing), token);
        if (token.IsCancellationRequested || !_presenter.CurrentReview(revision)) return;
        ShowFiles(inventory, plan, excluded);
        // Without a receiver's manifest, list everything found in the folder.
        var targets = new[] { "hub", "truedat", "diffycat" }.ToDictionary(id => id, id => NeedsLibrary(id) ? null : TargetLabel(id));
        var others = source is FolderSource folderSource && ReferenceEquals(_listing, InstallManifest.Default)
            ? await Task.Run(() => folderSource.OtherFiles().Select(file =>
            {
                var target = targets[file.Role] is { } root ? new FileInfo(Path.Combine(root, file.Name)) : null;
                return (File: file, Installed: target is { Exists: true } ? target.LastWriteTime : (DateTime?)null);
            }).ToArray(), token) : [];
        if (token.IsCancellationRequested || !_presenter.CurrentReview(revision)) return;
        var omissions = ShowComparison(inventory, plan, excluded);
        ShowOthers(others);
        var changes = plan.Items.Where(item => item.Selected && item.Action != "Up to date").ToArray();
        var uncertain = changes.Any(item => item.Action.StartsWith("Downgrade", StringComparison.Ordinal)
            || item.Action.StartsWith("Replace", StringComparison.Ordinal));
        var blocked = plan.Blocker ?? (uncertain ? "The source is older or cannot be confirmed as newer. No files will be replaced." : null);
        // Replacing a saved update is a change of its own, even when every file compared is already in place.
        var ready = plan.HasChanges && (changes.Length > 0 || replacing);
        var direct = InstallerPresenter.CanApplyFromSummary(plan, _state);
        _apply.Text = changes.Any(item => item.Action == "Install") ? "&Install…" : direct || !ready ? "&Update" : "&Update…";
        _apply.Enabled = _presenter.AcceptReview(revision, ready, blocked);
        if (_apply.Enabled) _replication = plan;
        _status.Text = blocked ?? (replacing && ready
            ? "Update replaces the saved work. To finish the saved update instead, choose Finish update in Advanced."
            : omissions.Count > 0 ? "Left unchanged    " + string.Join("  ·  ", omissions)
            : !ready ? IsPeer ? "Up to date with this Hub." : "Up to date with this folder."
            : direct ? "Updates available." : "You’ll review the file details before installation.");
        var ids = changes.Select(item => item.Id).Distinct().ToArray();
        var files = inventory.Components.Where(file => ids.Contains(file.Id)).ToArray();
        long? bytes = files.Length == ids.Length ? files.Sum(file => file.Size) : null;
        string from = source is FolderSource build ? $"Local files    {build.Root}" : $"Peer    {name}";
        if (inventory.Components.FirstOrDefault(file => file.Id == "hub") is { } available)
            from += $"\nMBXHub    {BuildLabel(available.ProductVersion)}";
        ShowComparisonStep(from, ids, Transfer(bytes, IsPeer ? "Receive" : "Copy"),
            blocked is not null || omissions.Count > 0, ids.Contains("hub") && !InstalledHere("hub"),
            changes.Any(item => item.Action.EndsWith("(locked)", StringComparison.Ordinal)));
        FitWindow();
    }

    private readonly HashSet<string> _opened = new(); // Opened by the user.
    private readonly HashSet<string> _open = new();   // Open now, including any that need attention.

    private InstallManifest _listing = InstallManifest.Default; // Names and nests the rows.

    private const string Others = "other files";
    private string? ParentOf(string id) => id == Others ? null
        : id.StartsWith(Others, StringComparison.Ordinal) ? Others : _listing.PartOf(id);

    private FileViewer.Entry[] _others = [];
    private FileViewer? _viewer;

    private void ReadOther(int index)
    {
        if (index < 0 || _summary.Rows[index].Tag is not string id || !id.StartsWith(Others + "/", StringComparison.Ordinal)) return;
        if (_viewer is null || _viewer.IsDisposed)
        {
            _viewer = new FileViewer { Icon = Icon };
            _viewer.Show(this);
        }
        _viewer.ShowFiles(_others, id[(Others.Length + 1)..]);
        _viewer.Activate();
    }

    private void ShowOthers((FolderSource.OtherFile File, DateTime? Installed)[] files)
    {
        static string NameOf(FolderSource.OtherFile file) => file.Role == "hub" ? file.Name : Path.Combine(file.Role, file.Name);
        _others = files.Select(item => new FileViewer.Entry(NameOf(item.File), item.File.FullPath)).ToArray();
        if (files.Length == 0) return;
        static string Day(DateTime date) => date.ToString("MMM d, yyyy h:mm tt");
        var parent = _summary.Rows[_summary.Rows.Add("", files.Length == 1 ? "1 file" : $"{files.Length} files", "", "Not installed by MBXDist")];
        parent.Tag = Others;
        parent.Cells[3].Style.ForeColor = SystemColors.GrayText;
        foreach (var (file, installed) in files)
        {
            var name = NameOf(file);
            var row = _summary.Rows[_summary.Rows.Add(name, Day(file.ModifiedUtc.ToLocalTime()),
                installed is { } date ? Day(date) : "Not installed", "")];
            row.Tag = Others + "/" + name;
            row.Cells[0].Style.ForeColor = Shade(Color.RoyalBlue, Color.LightSkyBlue);
            row.Cells[0].ToolTipText = "Click to read";
            row.Cells[0].Style.Padding = new Padding(28, 7, 4, 7);
        }
        ShowParts(Others, _opened.Contains(Others));
        _summary.ClearSelection();
    }

    private void ShowParts(string parent, bool open)
    {
        foreach (DataGridViewRow row in _summary.Rows)
        {
            if (row.Tag is not string id) continue;
            if (id == parent) row.Cells[0].Value = (open ? "▾ " : "▸ ") + (id == Others ? "Other files" : _listing.DisplayName(id));
            else if (ParentOf(id) == parent) row.Visible = open;
        }
        if (open) _open.Add(parent); else _open.Remove(parent);
    }

    private void ToggleParts(int index)
    {
        if (index < 0 || _summary.Rows[index].Tag is not string parent
            || !_summary.Rows.Cast<DataGridViewRow>().Any(row => row.Tag is string id && ParentOf(id) == parent)) return;
        bool open = !_open.Contains(parent);
        if (open) _opened.Add(parent); else _opened.Remove(parent);
        ShowParts(parent, open);
        FitWindow();
    }

    private static Color ResultColor(string result) => result == "Up to date" ? Shade(Color.DarkGreen, Color.LightGreen)
        : result is "Update available" or "Ready to install" ? Shade(Color.RoyalBlue, Color.LightSkyBlue)
        : Shade(Color.SaddleBrown, Color.SandyBrown);

    private List<string> ShowComparison(SourceInventory inventory, ReplicationPlan plan, Dictionary<string, string> excluded)
    {
        _summary.Rows.Clear();
        var omissions = new List<string>();
        var parts = new List<(string Parent, string Result)>();
        // The package comes first. Every parent comes before its parts.
        var ids = (IsPeer ? SourceComponent.Ids : SourceComponent.FolderIds)
            .GroupBy(id => _listing.PartOf(id) ?? id)
            .OrderBy(group => group.Key != _listing.Id)
            .SelectMany(group => group.OrderBy(id => id != group.Key)).ToArray();
        DataGridViewRow? bundle = null;
        if (ids.Any(id => _listing.PartOf(id) == _listing.Id))
        {
            bundle = _summary.Rows[_summary.Rows.Add(_listing.DisplayName(_listing.Id), "", "", "")];
            bundle.Tag = _listing.Id;
        }
        foreach (var id in ids)
        {
            bool helper = SourceComponent.HelperIds.Contains(id);
            var requested = id switch
            {
                "cast" => _cast.Checked, "go" => _go.Checked,
                "truedat" => _trueDat.Checked, "diffycat" => _diffyCat.Checked, _ => !helper || _trueDat.Checked
            };
            var target = TargetLabel(id);
            var copy = _disk.Copies(id).FirstOrDefault(found => SameFolder(found.Folder, target));
            var installed = copy?.Version;
            var offered = inventory.Components.FirstOrDefault(file => file.Id == id)?.ProductVersion;
            var entries = plan.Items.Where(item => item.Id == id && item.Selected).ToArray();
            var primary = entries.FirstOrDefault();
            if (primary is not null) installed = primary.Installed == "Absent" ? null : primary.Installed;
            if (!requested) continue;

            string result;
            if (excluded.TryGetValue(id, out var reason)) result = reason;
            else if (offered is null) result = "Not in this build";
            else result = InstallerPresenter.ResultFor(entries);

            string label = _listing.DisplayName(id);
            if ((reason is not null || offered is null) && result != "Up to date") omissions.Add($"{label} — {result}");
            // The helpers carry no version. Show only their dates.
            string Dated(string version, DateTime? date)
            {
                var text = helper ? "" : BuildLabel(version).Split('+')[0];
                if (date is { } day) text += (text.Length > 0 ? "\n" : "") + day.ToString("MMM d, yyyy h:mm tt");
                return text.Length > 0 ? text : "—";
            }
            int index = _summary.Rows.Add(label,
                Dated(offered ?? "—", plan.Source.ModifiedUtc(id)?.ToLocalTime()),
                installed is null ? NeedsLibrary(id) ? "Choose folder" : "Not installed"
                    : Dated(installed, copy?.Modified), result);
            var row = _summary.Rows[index];
            row.Tag = id;
            if (_listing.PartOf(id) is { } parent)
            {
                row.Cells[0].Style.Padding = new Padding(28, 7, 4, 7);
                parts.Add((parent, result == "Up to date" || result.StartsWith("Update available", StringComparison.Ordinal)
                    ? result : $"{label}: {result}"));
            }
            if (id == "hub" && bundle is not null)
                foreach (int column in new[] { 1, 2 })
                    bundle.Cells[column].Value = row.Cells[column].Value?.ToString()?.Split('\n')[0];
            row.Cells[1].ToolTipText = InstallerPresenter.WithSignature(offered ?? "", plan.Items.FirstOrDefault(item => item.Id == id));
            row.Cells[2].ToolTipText = installed is null ? target : $"{target}\n{installed}";
            row.Cells[3].Style.ForeColor = ResultColor(result);
        }
        // A parent is current only when every part is. Otherwise show an available update first.
        foreach (var group in parts.GroupBy(part => part.Parent))
        {
            var different = group.Select(part => part.Result).Where(result => result != "Up to date").ToArray();
            var parent = _summary.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => row.Tag as string == group.Key);
            if (parent is null) continue; // Its parent is not listed, so the part stays visible.
            if (parent.Cells[3].Value is "" or "Up to date")
            {
                var overall = different.FirstOrDefault(result => result.StartsWith("Update available", StringComparison.Ordinal))
                    ?? different.FirstOrDefault() ?? "Up to date";
                parent.Cells[3].Value = overall;
                parent.Cells[3].Style.ForeColor = ResultColor(overall);
            }
            ShowParts(group.Key, _opened.Contains(group.Key) || different.Length > 0);
        }
        _summary.ClearSelection();
        return omissions;
    }

    // Only an explicit trust decision or retiring saved work interrupts the main review.
    // Rejected sources, signature failures and other blockers never reach an approval button.
    private async Task<bool> ApproveReplicationAsync(ReplicationPlan plan, bool finishing = false, bool switchApproved = false)
    {
        if (plan.Blocker is not null) { _status.Text = plan.Blocker; return false; }
        var selected = plan.Items.Where(item => item.Selected).ToArray();
        bool replacing = !finishing && _state.Replication?.Pending == true;
        string? risk = null;
        if (finishing)
            risk = "MBXDist is running as administrator. Check the saved source and destinations before continuing.";
        else if (plan.Source is PeerSource remote && (remote.Hub.Conflict ||
            _state.Replication?.HubId != remote.Hub.HubId || _state.Replication?.HubAddress != remote.Hub.Address))
            risk = "Check the Hub name and address before accepting files from this computer.";
        else if (selected.Any(item => item.Action != "Up to date" && plan.Intent.FromPackage(item.Id)
            && _listing.IsSigned(item.Id) && item.Signature != SignatureState.Halrad))
            risk = "A local file normally signed by HALRAD has no verified HALRAD signature. Continue only if you trust this source.";
        else if (selected.Any(item => item.Action.StartsWith("Replace", StringComparison.Ordinal)
            || item.Action.StartsWith("Downgrade", StringComparison.Ordinal)))
            risk = "The selected files may replace a different copy of the same build or a newer version.";

        if (!replacing && risk is null && plan.Warning is null &&
            (switchApproved || InstallerPresenter.CanApplyFromSummary(plan, _state))) return true;

        var source = plan.Source is PeerSource peer ? $"{peer.Hub.Name} ({Address(peer.Hub)})"
            : plan.Intent.PackageRoles is not null ? plan.Intent.Name : plan.Intent.Folder ?? plan.Intent.Name;
        var folders = selected.Select(item => plan.Intent.FolderFor(item.Id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var grid = FileGrid("Files selected for installation");
        void Column(string title, int weight) => grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = title, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
        });
        Column("File", 22);
        if (folders.Length > 1) Column("Destination", 27);
        Column("Installed", 19);
        Column("Available", 21);
        Column("Action", 15);
        Column("Signature", 18);
        foreach (var item in selected)
        {
            string file = SourceComponent.FileNameFor(item.Id);
            string folder = plan.Intent.FolderFor(item.Id);
            string origin = plan.Intent.PackageRoles is null ? "" : plan.Intent.FromPackage(item.Id) ? "Package\n" : "Online\n";
            var cells = new List<object> { file };
            if (folders.Length > 1) cells.Add(folder);
            cells.Add(item.Installed == "Absent" ? "Not installed" : BuildLabel(item.Installed));
            cells.Add(origin + BuildLabel(item.Offered));
            cells.Add(item.Action.Replace(" (locked)", "\nRestart needed", StringComparison.Ordinal));
            cells.Add(InstallerPresenter.SignatureLabel(item.Signature) ?? "Not checked yet");
            int index = grid.Rows.Add(cells.ToArray());
            grid.Rows[index].Cells[0].ToolTipText = Path.Combine(folder, file);
        }
        grid.CurrentCell = null;

        string message = plan.Source is PeerSource ? InstallerPresenter.PeerSignatureNote : "";
        string? warning = plan.Warning;
        if (risk is not null) warning = warning is null ? risk : risk + "\n\n" + warning;
        (string Label, string Value)[] fields = [("Source", source),
            ("Destination", folders.Length == 1 ? folders[0] : "See each file below")];
        bool install = selected.Any(item => item.Installed == "Absent");
        string action = finishing ? "Finish update" : install ? "Install files" : "Update files";
        if (replacing)
            return InstallerDialog.Confirm(this, "Replace the saved update?", message,
                "Replace saved update", "Keep saved update", grid, fields, warning);
        if (risk is not null)
            return InstallerDialog.Confirm(this, "Check the source before continuing", message, action,
                details: grid, fields: fields, warning: warning);
        return await ConfirmInlineAsync("Review the selected files", message, action,
            fields: fields, warning: warning, details: grid);
    }
}
