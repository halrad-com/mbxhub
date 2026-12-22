using System.Drawing;
using System.Net;
using System.Windows.Forms;
using MBXDist.Core.Model;
using MBXDist.Core.Net;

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
        Row(_preferenceError);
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
        Row(_components);
        _scanAgain.Click += async (_, _) => await ScanAsync();
        _browseSource.Click += async (_, _) =>
        {
            using var picker = new FolderBrowserDialog { Description = $"Source — copy from this build folder or its {(_folders.Layout ?? InstallManifest.Default).SourceFolder} subfolder",
                UseDescriptionForTitle = true, SelectedPath = _presenter.SourceFolder, ShowNewFolderButton = false };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            _presenter.SelectSourceFolder(picker.SelectedPath);
            if (IsPeer) _sources.SelectedItem = InstallerPresenter.Internal;
            else await ReviewSelectionAsync();
        };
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
        _cast.CheckedChanged += async (_, _) => await ReviewSelectionAsync();
        _go.CheckedChanged += async (_, _) => await ReviewSelectionAsync();
        _trueDat.CheckedChanged += async (_, _) => await ReviewSelectionAsync();
        _diffyCat.CheckedChanged += async (_, _) => await ReviewSelectionAsync();
    }

    private async Task ReviewSelectionAsync()
    {
        RememberSelection();
        await ReviewAsync();
    }

    private void RememberSelection()
    {
        if (!_loaded || _presenter.Busy || _sources.SelectedItem is not string || _state.Replication?.Pending == true) return;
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

    private async Task ChangeSourceAsync()
    {
        CancelScan();
        bool local = _sources.SelectedItem is string;
        _available.Visible = _sources.SelectedItem is ReleaseChannel;
        _review.Visible = _sources.SelectedItem is not null;
        _hubs.Visible = _details.Visible = _scanAgain.Visible = _sharingOnly.Visible = IsPeer;
        _sourcePath.Visible = _trueDat.Visible = _diffyCat.Visible = local && !IsPeer;
        ShowLibraryPicker();
        _browseSource.Visible = _choices.Visible = _components.Visible = local;
        _browseSource.Text = IsPeer ? "Use a source &folder…" : "Choose &source…";
        _components.Height = Math.Max(201, _components.ColumnHeadersHeight + (IsPeer ? 4 : 6) * (2 * Font.Height + 9) + 8);
        _apply.Visible = _sources.SelectedItem is not null;
        if (local && WindowState == FormWindowState.Normal)
        {
            var area = Screen.FromControl(this).WorkingArea;
            var want = LogicalToDeviceUnits(new Size(1130, IsPeer ? 840 : 760));
            int width = Math.Min(area.Width, Math.Max(Width, want.Width));
            int height = Math.Min(area.Height, Math.Max(Height, want.Height));
            int x = Math.Clamp(Left + (Width - width) / 2, area.Left, area.Right - width);
            int y = Math.Clamp(Top + (Height - height) / 2, area.Top, area.Bottom - height);
            Bounds = new Rectangle(x, y, width, height);
        }
        if (IsPeer) await ScanAsync();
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
            DrawHubs(InstallerPresenter.PreferredHub(hubs, _preferredHubId));
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) _status.Text = $"{ex.Message} Scan again or browse for a folder.";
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

    private void ShowFiles(SourceInventory? inventory = null, ReplicationPlan? plan = null)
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
            var action = optionalTool ? "Skip" : item?.Action ?? "";
            var index = _components.Rows.Add(SourceComponent.FileNameFor(id), found, BuildLabel(from), action, target);
            var row = _components.Rows[index];
            row.Tag = id;
            row.Cells[1].ToolTipText = string.Join("\n", copies.Select(c => $"{c.Folder}   {c.Version}"));
            row.Cells[2].ToolTipText = from;
            if (copies.Count > 1) row.Cells[1].Style.ForeColor = Color.DarkRed;
            row.Cells[4].ToolTipText = id is "hub" or "shell" ? "Change the MusicBee folder for Hub and Shell"
                : SourceComponent.HelperIds.Contains(id) ? "Change the folder for TrueDat and its four helpers"
                : "Change folder or use the default";
        }
        _components.ClearSelection();
    }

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
        _apply.Text = "&Install…";
        _cast.Enabled = _go.Enabled = _trueDat.Enabled = _diffyCat.Enabled = false;
        ShowFiles();
        _components.Columns[2].HeaderText = "Offered";
        _details.Text = "";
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
                if (!File.Exists(build.PathFor("hub")) || !File.Exists(build.PathFor("shell"))) continue;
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

    private async Task ReviewLocalAsync(int revision, string destination, CancellationToken token)
    {
        // Receiver preferences win over the template. Never reload defaults into pending work.
        if (_state.Replication?.Pending != true)
        {
            var layout = await Task.Run(() => InstallManifest.Load(_config), token);
            if (token.IsCancellationRequested) return;
            if (!layout.SameLayout(_folders.Layout ?? InstallManifest.Default))
            {
                _folders = _folders with { Layout = layout };
                await DiscoverDestinationAsync(token);
                if (token.IsCancellationRequested) return;
            }
        }
        if (_sources.SelectedItem is InstallerPresenter.Internal && _suggestTrueDat && _presenter.Destination.Length > 0)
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
        ShowLibraryPicker();
        ResetOffer();
        if (_sources.SelectedItem is null) { _status.Text = "Choose Peer or Internal to see the available builds."; return; }
        IReplicationSource source;
        if (IsPeer)
        {
            if (_scan is not null || Selection is not { } hub) { _status.Text = SelectionHint(); return; }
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
            if (_presenter.SourceFolder.Length == 0 && _state.Replication?.Pending != true)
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
                _status.Text = "Choose the build folder to copy from. Check Install to for each file. MBXDist remembers your choices.";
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
            _trueDat.Enabled = _trueDat.Checked || hasTrueDat;
            _diffyCat.Enabled = _diffyCat.Checked || hasDiffyCat;
            resolved.IncludeTrueDat = _trueDat.Checked;
            resolved.IncludeDiffyCat = _diffyCat.Checked;
            source = resolved;
        }

        _status.Text = "Checking the source inventory…";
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
        _cast.Enabled = inventory.Components.Any(c => c.Id == "cast");
        _go.Enabled = inventory.Components.Any(c => c.Id == "go");
        ShowFiles(inventory);
        bool trueDat = !IsPeer && _trueDat.Checked, diffyCat = !IsPeer && _diffyCat.Checked;
        if (trueDat && NeedsLibrary("truedat") || diffyCat && NeedsLibrary("diffycat"))
        {
            _status.Text = "Choose a default library or select a folder for each tool under Install to.";
            return;
        }
        if (trueDat && !inventory.Components.Any(c => c.Id == "truedat")
            || diffyCat && !inventory.Components.Any(c => c.Id == "diffycat"))
        {
            _status.Text = "A selected tool is missing from this build. Choose another source or clear its checkbox to keep your existing copy.";
            return;
        }
        _status.Text = "Checking installed files…";
        var error = await Task.Run(() => InstallerPresenter.ValidateDestination(destination), token);
        if (token.IsCancellationRequested) return;
        if (error is not null) { _status.Text = error; return; }

        // Pass saved choices through even when the source omits an optional file.
        bool cast = _cast.Checked, go = _go.Checked;
        var folders = _folders;
        var plan = await Task.Run(() => _service.PlanReplication(_config, destination, source, inventory, cast, go,
            folders, trueDat, diffyCat), token);
        if (token.IsCancellationRequested || !_presenter.CurrentReview(revision)) return;
        ShowFiles(inventory, plan);
        var routine = InstallerPresenter.CanUpdateDirectly(plan, _state);
        _apply.Text = routine ? "&Update" : !plan.HasChanges && plan.Blocker is null ? "Up to date" : "&Install…";
        _apply.Enabled = _presenter.AcceptReview(revision, plan.HasChanges, plan.Blocker);
        if (_apply.Enabled) _replication = plan;
        _status.Text = plan.Blocker ?? plan.Warning ?? (plan.HasChanges
            ? routine ? "A newer build is available. Update installs the files shown above."
                      : "Click Install to review the selected files and confirm their destinations."
            : "The selected files are up to date.");
    }

    private bool ConfirmReplication(ReplicationPlan plan)
    {
        var source = plan.Source is PeerSource peer ? $"{peer.Hub.Name} ({Address(peer.Hub)})" : plan.Intent.Folder;
        var lines = plan.Items.Where(item => item.Selected).Select(item =>
            $"{item.Action}   {Path.Combine(plan.Intent.FolderFor(item.Id), SourceComponent.FileNameFor(item.Id))}\n{BuildLabel(item.Installed)} → {BuildLabel(item.Offered)}");
        string text = $"Source — copy from {source}\nInstall to the following locations\n\n{string.Join("\n\n", lines)}";
        if (plan.Warning is not null) text += "\n\n" + plan.Warning;
        if (_state.Replication?.Pending == true) text += "\n\nTo finish the pending build instead, choose No and click Finish pending files.";
        return MessageBox.Show(this, text + "\n\nInstall these files?", "Review MBXHub files",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }
}
