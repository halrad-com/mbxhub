using System.Drawing;
using System.Windows.Forms;
using MBXDist.Core.Model;
using MBXDist.Core.State;

namespace MBXDist.App;

/// <summary>Native front end. DistributionService owns installation and recovery.</summary>
public sealed partial class InstallerForm : Form
{
    private const string Package = "halrad.mbxhub.core";
    private readonly DistributionService _service;
    private readonly string _config;
    private readonly CliOptions _options;
    private readonly InstallerPresenter _presenter = new();
    private readonly ComboBox _sources = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 212, AccessibleName = "Source" };
    private readonly ComboBox _folder = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Install to MusicBee Plugins" };
    private readonly ComboBox _library = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 345, AccessibleName = "Library for TrueDat and DiffyCat" };
    private readonly Label _libraryLabel = Note("Default library");
    private readonly ComboBox _trueDatFolder = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Install TrueDat and its four helpers to" };
    private readonly Button _browseTrueDat = new() { Text = "Choose TrueDat &folder…", AutoSize = true };
    private readonly TableLayoutPanel _trueDatLocation = new() { AutoSize = true, ColumnCount = 3, Dock = DockStyle.Fill, Visible = false };
    private readonly FlowLayoutPanel _actions = new() { Dock = DockStyle.Fill, AutoSize = true, Enabled = false, Margin = Padding.Empty };
    private bool _suggestTrueDat;
    private readonly LinkLabel _copies = new() { AutoSize = true, Visible = false, AccessibleName = "Duplicate files and scan warnings" };
    private MusicBeeDestination _disk = new();
    private ComponentFolders _folders = new();
    private string[] _running = [];
    private bool _rescan = true;
    private sealed record DestinationChoice(string Path, bool Running)
    {
        public override string ToString() => Running ? $"{Path}  (running)" : Path;
    }
    private readonly Button _browse = new() { Text = "Choose &destination…", AutoSize = true };
    private readonly Button _apply = new() { Text = "&Update", AutoSize = true, MinimumSize = new Size(120, 36), Enabled = false };
    private readonly Button _settings = new() { Text = "&Settings", AutoSize = true };
    private readonly Label _locations = Note("Source and destination");
    private readonly DataGridView _summary = FileGrid("Available and installed versions");
    private readonly Button _review = new() { Text = "&Refresh", AutoSize = true };
    private readonly Button _resume = new() { Text = "&Finish update", AutoSize = true };
    private readonly Button _discard = new() { Text = "&Discard saved update…", Visible = false, AutoSize = true };
    private readonly Button _verify = new() { Text = "&Verify installed files", AutoSize = true };
    private readonly Label _installed = Note("Installed build");
    private readonly Label _available = Note("Published builds");
    private readonly Label _status = Note("Installation status");
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Top, Visible = false, Style = ProgressBarStyle.Marquee, Height = 10 };
    private readonly TableLayoutPanel _inputs = new() { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Top, Enabled = false };
    private LocalState _state = new();
    private InstallPlan? _plan;
    private CancellationTokenSource? _reviewCancellation;
    private static readonly bool Elevated = Environment.IsPrivilegedProcess;
    private bool _loaded;

    private static Color Shade(Color light, Color dark) => Application.IsDarkModeEnabled ? dark : light;

    private static DataGridView FileGrid(string name)
    {
        var grid = new DataGridView
        {
            AccessibleName = name, Dock = DockStyle.Fill, ReadOnly = true,
            RowHeadersVisible = false, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
            BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
        };
        grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        grid.DefaultCellStyle.Padding = new Padding(4, 7, 4, 7);
        ApplyGridTheme(grid);
        return grid;
    }

    private static void ApplyGridTheme(DataGridView grid)
    {
        if (!Application.IsDarkModeEnabled) return;
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersDefaultCellStyle.BackColor = SystemColors.Control;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = SystemColors.ControlText;
        grid.DefaultCellStyle.BackColor = SystemColors.Window;
        grid.DefaultCellStyle.ForeColor = SystemColors.WindowText;
        grid.GridColor = SystemColors.ControlDark;
        foreach (var links in grid.Columns.OfType<DataGridViewLinkColumn>()) links.LinkColor = Color.LightSkyBlue;
    }

    private static Label Note(string name) => new() { AutoSize = true, UseMnemonic = false, AccessibleName = name };
    private static FlowLayoutPanel Line(params Control[] controls)
    {
        var line = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
        line.Controls.AddRange(controls);
        return line;
    }

    // Draw a logo as tall as the title beside it, at any display scale.
    private static PictureBox Logo(string asset, string name, Label title)
    {
        using var stream = typeof(InstallerForm).Assembly.GetManifestResourceStream("MBXDist.App.Assets." + asset)
            ?? throw new InvalidDataException("embedded brand asset missing");
        using var decoded = Image.FromStream(stream);
        var full = new Bitmap(decoded);
        var logo = new PictureBox { AccessibleName = name, Margin = title.Margin };
        void Fit()
        {
            int height = Math.Max(1, title.PreferredHeight);
            if (logo.Image?.Height == height) return;
            var scaled = new Bitmap(height, height);
            using (var graphics = Graphics.FromImage(scaled))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                graphics.DrawImage(full, new Rectangle(0, 0, height, height));
            }
            var previous = logo.Image;
            logo.Image = scaled;
            logo.Size = scaled.Size;
            previous?.Dispose();
        }
        Fit();
        title.SizeChanged += (_, _) => Fit();
        logo.Disposed += (_, _) => { logo.Image?.Dispose(); full.Dispose(); };
        return logo;
    }

    private void Row(Control item)
    {
        _inputs.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _inputs.Controls.Add(item, 0, _inputs.RowCount++);
    }

    public InstallerForm(ReleaseIndex releases, DistributionService service, CliOptions options)
    {
        _service = service; _config = options.Config; _options = options;
        Text = $"MBXHub installer   ·   MBXDist {AppInfo.Version}" + (options.Ppe ? "   ·   PPE" : "");
        var appIcon = new Icon(typeof(InstallerForm), "Assets.mbxdist.ico");
        Icon = appIcon;
        Disposed += (_, _) => appIcon.Dispose();
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        MinimumSize = new Size(780, 400);
        ClientSize = new Size(860, 510);
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16), AutoScroll = true };
        _inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var title = new Label { Text = "MBXHub", AutoSize = true, ForeColor = Color.FromArgb(232, 163, 23), Font = new Font(Font.FontFamily, 20, FontStyle.Bold), Margin = new Padding(4, 8, 4, 8) };
        var header = Line(Logo("mbxhub-512.png", "MBXHub", title), title, Logo("mbxdist-512.png", "MBXDist", title));
        header.BackColor = Color.FromArgb(14, 27, 51);
        header.Padding = new Padding(6);
        header.Dock = DockStyle.Top;
        _locations.Dock = DockStyle.Top;
        _locations.Padding = new Padding(4, 10, 4, 10);
        foreach (var (name, width) in new[] { ("Component", 17), ("Package", 20), ("Installed", 20), ("Result", 23), ("Online", 20) })
            _summary.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, FillWeight = width,
                SortMode = DataGridViewColumnSortMode.NotSortable });
        // Keep the existing cell indexes for folder, peer and pending reviews.
        _summary.Columns[4].DisplayIndex = 2;
        _summary.Columns[4].Visible = false;
        _summary.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex == 0 && e.RowIndex >= 0 && _summary.Rows[e.RowIndex].Tag is "go")
            {
                e.Value = "GO";
                e.FormattingApplied = true;
            }
        };
        _inputs.Visible = false;
        _sources.Items.AddRange([InstallerPresenter.Peer, InstallerPresenter.Internal]);
        Row(Line(new Label { Text = "&Source", AutoSize = true, Margin = new Padding(3, 7, 8, 3) }, _sources,
            _sharingOnly, _scanAgain, _browseSource));
        _channelLabel.Margin = new Padding(3, 7, 8, 3);
        Row(Line(_channelLabel, _changeChannel));
        _changeChannel.Click += async (_, _) => await RunOperationAsync(Operation.ChangeChannel);
        Row(_installed);
        _available.Text = "";
        Row(_available);
        var location = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoSize = true };
        location.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        location.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        location.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        location.Controls.Add(new Label { Text = "Install to (Hub + Shell)", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
        location.Controls.Add(_folder);
        location.Controls.Add(_browse);
        Row(location);
        _libraryLabel.Margin = new Padding(0, 6, 8, 0);
        Row(Line(_libraryLabel, _library));
        _trueDatLocation.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _trueDatLocation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _trueDatLocation.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _trueDatLocation.Controls.Add(new Label { Text = "Install TrueDat to", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
        _trueDatLocation.Controls.Add(_trueDatFolder);
        _trueDatLocation.Controls.Add(_browseTrueDat);
        Row(_trueDatLocation);
        _copies.LinkColor = Shade(Color.DarkRed, Color.LightCoral);
        _copies.Dock = DockStyle.Top;
        AddPeerControls();
        ApplyGridTheme(_components);
        // Keep the action and its explanation visible when the file grid needs scrolling.
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Padding = new Padding(16, 6, 16, 10)
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _actions.Controls.AddRange([_apply, _resume, _review, _checkOnline, _discard, _settings, _verify, _offlinePackage]);
        if (options.Ppe) _offline.Enabled = _offlinePackage.Enabled = false;
        _offlinePackage.Click += (_, _) => GetOfflinePackage();
        _checkOnline.Click += async (_, _) => await CheckOnlineAsync();
        _discard.Click += async (_, _) => await RunOperationAsync(Operation.Discard);
        _settings.Click += (_, _) => ShowSettings(!_inputs.Visible);
        footer.Controls.Add(_progress);
        footer.Controls.Add(_preferenceError);
        footer.Controls.Add(_restartResult);
        footer.Controls.Add(_status);
        footer.Controls.Add(_downloadAddress);
        footer.Controls.Add(_actions);
        AddBootstrap(header, body, footer);
        Controls.Add(body);
        Controls.Add(footer);
        void WrapLabels()
        {
            var wrap = new Size(Math.Max(260, body.ClientSize.Width - body.Padding.Horizontal - 16), 0);
            _restartResult.MaximumSize = _preferenceError.MaximumSize = _locations.MaximumSize = _copies.MaximumSize = _status.MaximumSize = _installed.MaximumSize = _details.MaximumSize = _sourcePath.MaximumSize = wrap;
        }
        body.ClientSizeChanged += (_, _) => WrapLabels();
        WrapLabels();

        _browse.Click += async (_, _) => await BrowseMusicBeeAsync();
        _browseTrueDat.Click += async (_, _) => await BrowseComponentFolderAsync("truedat");
        _trueDatFolder.SelectionChangeCommitted += async (_, _) =>
        {
            if (_trueDatFolder.SelectedItem is string path)
                await SetComponentFolderAsync("truedat", _trueDatFolder.SelectedIndex == 0 ? null : path);
        };
        _folder.SelectionChangeCommitted += async (_, _) =>
        {
            if (_folder.SelectedItem is DestinationChoice choice) await SelectMusicBeeAsync(choice.Path);
        };
        _library.SelectionChangeCommitted += async (_, _) =>
        {
            if (_library.SelectedItem is not string path) return;
            _folders = _folders with { Library = path };
            _rescan = true;
            await ReviewSelectionAsync();
        };
        _copies.LinkClicked += (_, _) => ShowCopies();
        _sources.SelectedIndexChanged += async (_, _) =>
        {
            if (!_loaded || _selectingSource) return;
            RememberSelection();
            await ChangeSourceAsync();
        };
        _review.Click += async (_, _) =>
        {
            if (PendingHeld)
            {
                _replacing = true;
                _review.Text = "&Refresh";
                _discard.Visible = true;
                System.Diagnostics.Trace.TraceInformation("Comparing the current files. The saved update is still available.");
            }
            _rescan = true;
            if (IsOnline)
            {
                _sources.SelectedItem = InstallerPresenter.Internal;
                return;
            }
            await ReviewAsync();
        };
        _apply.Click += async (_, _) => await RunOperationAsync(Operation.Apply);
        _resume.Click += async (_, _) => await RunOperationAsync(Operation.Resume);
        _verify.Click += async (_, _) => await RunOperationAsync(Operation.Verify);
        FormClosing += (_, e) =>
        {
            if (!_presenter.Busy) return;
            e.Cancel = true;
            if (_decision?.TrySetResult(null) == true) return;
            _status.Text = "Wait for the current file operation to finish before closing.";
        };
        FormClosed += (_, _) => { _decision?.TrySetResult(null); CancelScan(); CancelReview(); };
        Shown += async (_, _) =>
        {
            try
            {
                // Resolve local files and the destination before asking to go online.
                await ReadStateAsync();
                if (IsDisposed) return;
                var draft = options.Channel is null ? InstallerPreferences.Load(_config, _state) : null;
                _presenter.SelectSourceFolder(draft?.Folder ?? _state.Replication?.Folder);
                _presenter.SelectFolder(draft?.Destination ?? _state.Replication?.Destination ?? _state.TargetRoots.GetValueOrDefault("musicbee-plugins"));
                _folders = draft?.Folders ?? _state.Replication?.Folders ?? new();
                _suggestTrueDat = _folders.TrueDat is null && draft?.TrueDat != true &&
                    _state.Replication?.TrueDat != true && _state.Replication?.Pending != true;
                _trueDat.Checked = draft?.TrueDat ?? _state.Replication?.TrueDat == true;
                _diffyCat.Checked = draft?.DiffyCat ?? _state.Replication?.DiffyCat == true;
                _cast.Checked = draft?.Cast ?? _state.Replication?.Cast == true;
                _go.Checked = draft?.Go ?? _state.Replication?.Go == true;
                _preferredHubId = draft?.HubId ?? _state.Replication?.HubId;
                // An embedded catalog is still needed for a pending published install.
                // Only an explicit online check can add a live release to the picker.
                if (_state.PendingChannel is { } pending && releases.Channels.TryGetValue(pending, out var catalog))
                {
                    _sources.Items.Add(pending);
                    _sources.SelectedItem = pending;
                    _available.Text = $"{pending}  {catalog.Packages.FirstOrDefault(p => p.Id == Package)?.Version}";
                }
                else
                {
                    bool peer = draft?.Peer ?? (_state.Replication is { HubId: not null, LiveChannel: null });
                    _sources.SelectedItem = peer ? InstallerPresenter.Peer : InstallerPresenter.Internal;
                }
                _sources.Width = Math.Max(212, _sources.Items.Cast<object>().Max(item =>
                    TextRenderer.MeasureText(item.ToString(), _sources.Font).Width) + SystemInformation.VerticalScrollBarWidth + 16);
                // Only the package we opened can override a saved source, and only at startup.
                if (CanCheckOnline)
                {
                    var bundled = await Task.Run(() => FindBundledBuild(AppContext.BaseDirectory, _config));
                    if (IsDisposed) return;
                    if (bundled is not null) _presenter.SelectSourceFolder(bundled);
                }
                // Resolve a root remembered during setup. Never move a recorded installation.
                var initial = _presenter.Destination;
                if (initial.Length != 0 && InstallerPreferences.OwnedDestination(_state) is null)
                {
                    try { _presenter.SelectFolder(await Task.Run(() => MusicBeeDestination.Resolve(initial))); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    { System.Diagnostics.Trace.TraceWarning("Cannot resolve the saved destination. {0}", ex.Message); }
                }
                await DiscoverDestinationAsync(CancellationToken.None);
                if (IsDisposed) return;
                ShowSourceControls();
                _loaded = _inputs.Enabled = _actions.Enabled = true;
                // Only a previously authorized installer handoff resumes an online check.
                // Pending work takes precedence even if its original source is unavailable.
                if (!CanCheckOnline) await ReviewAsync();
                else if (_options.ResumeOnline && _playerFound) await CheckOnlineAsync();
                else
                {
                    ResetOffer();
                    _sourcePath.Text = _presenter.SourceFolder;
                    _status.Text = "";
                    ShowStep(_playerFound ? Step.Source : Step.Target);
                    if (_advanced.Visible) ShowSettings(true);
                }
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                _status.Text = ex.Message;
                ShowStep(Step.Unavailable, "Check the saved installation and reopen MBXDist.");
            }
        };
    }

    private void ShowSettings(bool open)
    {
        _inputs.Visible = open;
        _summary.Visible = _locations.Visible = !open;
        _settings.Text = open ? "&Back to updates" : "&Settings";
        _verify.Visible = open && _state.Replication is not null;
        if (open) ShowLibraryPicker();
        FitWindow();
    }

    private Size? _fitted;

    // Size the window to what it shows, within the screen. Never shrink a window the user has resized.
    private void FitWindow()
    {
        if (!_loaded || IsDisposed || !_advanced.Visible || WindowState != FormWindowState.Normal) return;
        PerformLayout();
        int extra;
        if (_inputs.Visible)
        {
            FitFiles();
            var body = (Panel)_inputs.Parent!;
            extra = _inputs.Bottom - body.AutoScrollPosition.Y + body.Padding.Bottom - body.ClientSize.Height;
        }
        else if (_summary.Rows.Count > 0)
            extra = _summary.ColumnHeadersHeight + _summary.Rows.GetRowsHeight(DataGridViewElementStates.Visible) + 4 - _summary.Height;
        else return;
        if (extra < 0 && _fitted is { } last && Size != last) return;
        AdjustWindowHeight(extra);
        _fitted = Size;
    }

    private void AdjustWindowHeight(int extra)
    {
        var area = Screen.FromControl(this).WorkingArea;
        int height = Math.Min(Height + extra, area.Height);
        if (height == Height) return;
        SetBounds(Left, Math.Clamp(Top, area.Top, area.Bottom - height), Width, height);
    }

    private static bool SameFolder(string? a, string? b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a ?? ""), Path.TrimEndingDirectorySeparator(b ?? ""),
            StringComparison.OrdinalIgnoreCase);

    private void DisplayDestinations()
    {
        var plugins = _presenter.Destination;
        _folder.Items.Clear();
        if (plugins.Length > 0 && !_running.Any(path => SameFolder(plugins, path)))
            _folder.Items.Add(new DestinationChoice(plugins, false));
        foreach (var path in _running) _folder.Items.Add(new DestinationChoice(path, true));
        _folder.SelectedItem = _folder.Items.Cast<DestinationChoice>().FirstOrDefault(item => SameFolder(item.Path, plugins));
        _folder.DropDownWidth = Math.Max(_folder.Width, _folder.Items.Cast<DestinationChoice>()
            .Select(item => TextRenderer.MeasureText(item.ToString(), Font).Width + 32).DefaultIfEmpty().Max());
    }

    private async Task BrowseMusicBeeAsync()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Install to this MusicBee folder or its Plugins folder",
            UseDescriptionForTitle = true, SelectedPath = _presenter.Destination, ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) await SelectMusicBeeAsync(dialog.SelectedPath);
    }

    private async Task SelectMusicBeeAsync(string selected)
    {
        try
        {
            var path = MusicBeeDestination.Resolve(selected);
            if (UpdateSources.Ppe is { } ppe && !SameFolder(path, ppe.Plugins))
                throw new InvalidDataException($"This PPE configuration is limited to {ppe.Plugins}.");
            if (InstallerPreferences.OwnedDestination(_state) is { } owned && !SameFolder(path, owned))
            {
                DisplayDestinations();
                _status.Text = $"This config already manages {owned}. Use a separate config for another installation.";
                return;
            }
            if (InstallerPresenter.ValidateDestination(path) is { } error)
            {
                DisplayDestinations();
                _status.Text = error;
                return;
            }
            if (!_advanced.Visible && !MusicBeeDestination.IsInstallation(path))
            {
                _status.Text = "Choose the folder containing MusicBee.exe or its Plugins folder.";
                return;
            }
            if (!SameFolder(path, _presenter.Destination))
            {
                _folders = new();
                _suggestTrueDat = true;
            }
            _presenter.SelectFolder(path);
            DisplayDestinations();
            _rescan = true;
            if (_step is Step.Target or Step.Source) await FindPlayerAsync();
            else await ReviewSelectionAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            DisplayDestinations();
            _status.Text = ex.Message;
        }
    }

    private async Task DiscoverDestinationAsync(CancellationToken token)
    {
        _status.Text = "Looking for MusicBee installations and installed files…";
        var running = await Task.Run(MusicBeeDestination.Running, token);
        if (token.IsCancellationRequested || IsDisposed) return;
        var plugins = _presenter.Destination;
        if (UpdateSources.Ppe is { } ppe)
        {
            plugins = ppe.Plugins;
            foreach (var folder in new[] { _folders.Cast, _folders.Go, _folders.TrueDat, _folders.DiffyCat, _folders.Library })
                if (folder is not null) ppe.RequireFolder(folder);
            running = running.Where(path => SameFolder(path, plugins)).ToArray();
            _suggestTrueDat = false; // Never adopt a tool from the user's production AppData.
        }
        // A stale setup choice must not hide a portable copy started for Check again.
        else if ((!_loaded || _step == Step.Finding && !_advanced.Visible) && InstallerPreferences.OwnedDestination(_state) is null
            && plugins.Length != 0 && !MusicBeeDestination.IsInstallation(plugins))
        {
            plugins = "";
            _folders = new();
            _suggestTrueDat = true;
        }
        if (plugins.Length == 0)
        {
            if (running.Length == 1) plugins = running[0];
            else if (running.Length == 0)
                plugins = await Task.Run(MusicBeeDestination.StandardInstallation, token) ?? "";
        }
        if (token.IsCancellationRequested || IsDisposed) return;
        var folders = _folders;
        bool suggested = _presenter.Destination.Length == 0 && plugins.Length != 0;
        var (disk, found) = await Task.Run(() => (MusicBeeDestination.Scan(plugins, folders, token),
            MusicBeeDestination.IsInstallation(plugins)), token);
        if (token.IsCancellationRequested || IsDisposed) return;

        _running = running;
        _playerFound = found;
        _disk = disk;
        _rescan = false;
        _presenter.SelectFolder(plugins);
        DisplayDestinations();
        if (_state.Replication?.Pending != true)
        {
            var hub = disk.Copies("hub").FirstOrDefault(file => SameFolder(file.Folder, plugins));
            _installed.Text = plugins.Length == 0
                ? running.Length > 1 ? "Several MusicBee installations are running. Choose one under Install to."
                    : "Choose the MusicBee folder or its Plugins folder."
                : !Directory.Exists(plugins) ? $"Destination unavailable   {plugins}"
                : hub is null ? "No Hub plugin found at the selected destination."
                : $"Hub at destination   {hub.Version}";
        }

        if (_folders.Library is null && disk.SuggestedLibrary is { } suggestion)
            _folders = _folders with { Library = suggestion };
        _library.Items.Clear();
        foreach (var path in disk.Libraries) _library.Items.Add(path);
        if (_folders.Library is { } library)
        {
            var match = disk.Libraries.FirstOrDefault(path => SameFolder(path, library));
            if (match is null) _library.Items.Add(library);
            _library.SelectedItem = match ?? library;
        }
        else _library.SelectedIndex = -1;
        _library.DropDownWidth = Math.Max(_library.Width, _library.Items.Cast<string>()
            .Select(path => TextRenderer.MeasureText(path, Font).Width + 32).DefaultIfEmpty().Max());
        ShowLibraryPicker();

        var warnings = disk.Duplicates.Select(SourceComponent.FileNameFor).ToList();
        _copies.Visible = warnings.Count > 0 || disk.Incomplete;
        _copyWarning = (warnings.Count > 0 ? $"Warning — multiple copies of {string.Join(", ", warnings)}. " : "")
            + (disk.Incomplete ? "Some folders could not be checked. " : "");
        HideCopies();
        if (_loaded && (folders != _folders || suggested)) RememberSelection();
    }

    private void ShowLibraryPicker()
    {
        bool local = _sources.SelectedItem is InstallerPresenter.Internal;
        _library.Visible = _libraryLabel.Visible = _library.Items.Count > 1 &&
            ((local || IsOnline) && _trueDat.Checked && _folders.TrueDat is null
            || (local || IsOnline) && _diffyCat.Checked && _folders.DiffyCat is null);
        _libraryLabel.Text = _folders.Library is null ? "Choose a default library" : "Default library";
        _trueDatLocation.Visible = (local || IsOnline) && _trueDat.Checked && _presenter.Destination.Length > 0;
        if (!_trueDatLocation.Visible) return;

        var defaultPath = (_folders with { TrueDat = null }).For(_presenter.Destination, "truedat");
        _trueDatFolder.Items.Clear();
        _trueDatFolder.Items.Add(_disk.Libraries.Count > 1 && _folders.Library is null
            ? "Choose a default library or a folder…" : defaultPath + " (default)");
        foreach (var folder in _disk.Copies("truedat").Select(copy => copy.Folder).Append(_folders.TrueDat)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            if (!SameFolder(folder, defaultPath) || SameFolder(folder, _folders.TrueDat)) _trueDatFolder.Items.Add(folder);
        _trueDatFolder.SelectedIndex = _folders.TrueDat is null ? 0 : _trueDatFolder.FindStringExact(_folders.TrueDat);
        _trueDatFolder.DropDownWidth = Math.Max(_trueDatFolder.Width, _trueDatFolder.Items.Cast<string>()
            .Max(path => TextRenderer.MeasureText(path, Font).Width + 32));
    }

    private string _copyWarning = "";

    private void HideCopies()
    {
        _copyLocations.Visible = false;
        if (_copyLocations.Controls.Count > 0) _copyLocations.Controls[0].Dispose();
        _copies.Text = _copyWarning + "Show locations";
    }

    private void ShowCopies()
    {
        if (_copyLocations.Visible) { HideCopies(); return; }
        var grid = FileGrid("Files and install locations");
        foreach (var (name, weight) in new[] { ("File", 21), ("Found in", 29), ("Version", 21), ("Install to", 29) })
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = name, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
            });
        foreach (var id in SourceComponent.FolderIds)
        {
            var copies = _disk.Copies(id);
            if (copies.Count == 0) continue;
            var target = TargetLabel(id);
            string file = SourceComponent.FileNameFor(id);
            if (copies.Count > 1) file += $"\n{copies.Count} copies";
            foreach (var copy in copies)
                grid.Rows.Add(file, copy.Folder, copy.Version, SameFolder(copy.Folder, target) ? "Same folder" : target);
        }
        grid.CurrentCell = null;
        _copyLocations.Controls.Add(grid);
        _copyLocations.Height = Math.Min(LogicalToDeviceUnits(170), Math.Max(Font.Height * 5, _pages.Height / 3));
        _copyLocations.Visible = true;
        _copies.Text = _copyWarning + "Hide locations";
    }

    private async Task ReadStateAsync()
    {
        var state = await Task.Run(() => new StateStore(_config).Load());
        if (IsDisposed) return;
        _state = state;
        _rescan = true;
        if (UpdateSources.Ppe is { } ppe && InstallerPreferences.OwnedDestination(state) is { } owned &&
            !SameFolder(owned, ppe.Plugins))
            throw new InvalidDataException("The saved PPE state belongs to a different MusicBee folder.");
        var saved = state.Replication;
        _installed.Text = saved?.Pending == true
            ? $"{DistributionService.PendingSummary(saved)}\nDestination    {saved.Destination}"
            : state.Packages.TryGetValue(Package, out var package) ? $"Recorded installation   {package.Version}" : "";
        if (saved?.Pending != true) _replacing = false;
        _checkOnline.Visible = CanCheckOnline;
        ShowChannelAction();
        _review.Text = PendingHeld ? "&Review current files" : IsOnline ? "Use &local files" : "&Refresh";
        _discard.Visible = _replacing;
        _resume.Visible = saved?.Pending == true;
        _apply.Visible = saved?.Pending != true || _replacing;
        _verify.Visible = _inputs.Visible && saved is not null;
    }

    // Comparing current files never cancels the saved update. Only applying or explicitly discarding does.
    private bool _replacing;
    private bool PendingHeld => _state.Replication?.Pending == true && !_replacing;

    private void CancelReview()
    {
        if (_copyLocations.Controls.Count > 0 && !IsDisposed) HideCopies();
        _reviewCancellation?.Cancel();
        _reviewCancellation?.Dispose();
        _reviewCancellation = null;
        _plan = null;
        _replication = null;
        _onlineReview = null;
        _apply.Enabled = false;
    }

    private async Task ReviewAsync(string? completed = null)
    {
        if (!_loaded || _presenter.Busy) return;
        CancelReview();
        _summary.Rows.Clear();
        _locations.Text = "";
        if (PendingHeld)
        {
            _apply.Visible = false;
            _locations.Text = _installed.Text;
            _status.Text = DistributionService.PendingSummary(_state.Replication!);
            ShowStep(Step.Saved);
            return;
        }
        _apply.Visible = _sources.SelectedItem is not null;
        ShowStep(completed is null ? Step.Checking : Step.Verifying);
        int revision = _presenter.BeginReview();
        _reviewCancellation = new CancellationTokenSource();
        var token = _reviewCancellation.Token;
        try
        {
            if (_rescan)
            {
                await DiscoverDestinationAsync(token);
                if (token.IsCancellationRequested || IsDisposed) return;
            }
            var destination = _presenter.Destination;
            if (_sources.SelectedItem is OnlineChoice choice)
            {
                await ReviewOnlineAsync(choice, revision, destination, token);
                return;
            }
            if (_sources.SelectedItem is not ReleaseChannel channel)
            {
                await ReviewLocalAsync(revision, destination, token);
                return;
            }
            _locations.Text = $"Source    {channel}\nDestination    {destination}";
            _apply.Text = "Install";
            _status.Text = "Checking installation…";
            var error = await Task.Run(() => InstallerPresenter.ValidateDestination(destination), token);
            if (token.IsCancellationRequested) return;
            if (error is not null) { ShowSettings(true); _status.Text = error; return; }
            var request = new InstallRequest(Package, channel, destination, _config,
                _state.Replication is not null || _state.Channel != channel);
            var plan = await Task.Run(() => _service.PlanAsync(request, token), token);
            if (token.IsCancellationRequested) return;
            _summary.Rows.Add("MBXHub + Shell", plan.TargetVersion, plan.InstalledVersion ?? "Not installed",
                plan.HasChanges ? InstallerPresenter.ActionLabel(plan.InstalledVersion, plan.TargetVersion, channel)
                    : plan.InstalledVersion == plan.TargetVersion ? "Up to date" : "Installed version is newer");
            _summary.ClearSelection();
            if (!_presenter.AcceptReview(revision, plan.HasChanges))
            {
                _status.Text = plan.InstalledVersion == plan.TargetVersion ? "Installed files are verified and up to date."
                    : $"Installed v{plan.InstalledVersion} is newer than {channel} v{plan.TargetVersion}. No changes planned.";
                ShowStep(Step.Current, $"{channel}    MBXHub {plan.TargetVersion}");
                return;
            }
            _plan = plan;
            _apply.Text = InstallerPresenter.ActionLabel(plan.InstalledVersion, plan.TargetVersion, channel);
            _status.Text = $"{plan.InstalledVersion ?? "Not installed"} → {plan.TargetVersion}. Review the saved installation before continuing.";
            _apply.Enabled = true;
            ShowComparisonStep($"{channel}    MBXHub {plan.TargetVersion}", ["hub", "shell"],
                "Transfer size unknown", false, plan.InstalledVersion is null);
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) _status.Text = ex.Message; }
        finally
        {
            if (!token.IsCancellationRequested && _presenter.CurrentReview(revision) && !IsDisposed)
            {
                if (completed is not null && !_apply.Enabled)
                    ShowStep(Step.Finished, completed);
                else if (_step == Step.Checking)
                    ShowStep(Step.Incomplete, "Review the source and destination, then check again.");
            }
        }
    }

    private enum Operation { Apply, Resume, Verify, Discard, ChangeChannel }

    private async Task<DistributionResult> OfferRestartAsync(DistributionResult pending, InstallPlan? published,
        ReplicationState? intent, IProgress<InstallProgress> progress)
    {
        var destination = published?.Request.Destination ?? intent?.Destination;
        if (destination is null) return pending;
        string updating = "MBXHub + Shell";
        if (published is null)
        {
            var staged = new StateStore(_config).Load().Replication;
            if (staged is not { Pending: true } || staged.SnapshotId != intent!.SnapshotId ||
                !SameFolder(staged.Destination, destination)) return pending;
            if (!staged.WaitingFiles().Any(f => f.Id is ("hub" or "shell" or "cast" or "go")
                && SameFolder(staged.FolderFor(f.Id), destination)))
                return pending with { Text = pending.Text + " Close the app using those files and choose Finish update." };
            updating = ComponentNames(staged.WaitingFiles().Select(file => file.Id));
        }

        // A published apply journals a new state fingerprint. Replan the same channel and version.
        // Folder and peer updates resume the exact staged build, even when the source is offline.
        Task<DistributionResult> Finish() => Task.Run(async () =>
        {
            if (published is not null)
            {
                var retry = await _service.PlanAsync(published.Request);
                if (retry.TargetVersion != published.TargetVersion)
                    throw new InvalidOperationException("The published version changed. Refresh before updating.");
                return await _service.ApplyAsync(retry, progress);
            }
            var saved = new StateStore(_config).Load().Replication;
            if (saved is not { Pending: true } || saved.SnapshotId != intent!.SnapshotId
                || !SameFolder(saved.Destination, destination))
                throw new InvalidOperationException("The pending update changed. Refresh before updating.");
            // An elevated run finishes only the folder record that was reviewed in this window.
            return InstallerPresenter.ResumeNeedsReview(saved, Elevated)
                ? await _service.ResumeReviewedAsync(_config, intent!, progress)
                : await _service.ResumeReplicationAsync(_config, progress);
        });

        return await MusicBeeRestart.FinishAsync(this, destination, pending, updating, Finish, text => _status.Text = text,
            (root, note) => { _reopenRoot = root; _restartNote = note; });
    }

    private async Task RunOperationAsync(Operation operation)
    {
        var published = operation == Operation.Apply ? _plan : null;
        var local = operation == Operation.Apply ? _replication : null;
        var online = operation == Operation.Apply ? _onlineReview : null;
        ReplicationState? reviewed = null;
        OnlineChoice? channelChoice = null;
        bool resumingSwitch = operation == Operation.Resume && _state.PendingSwitch;
        if (_presenter.Busy || _decision is not null) return;
        if (operation == Operation.Apply)
        {
            if (published is null && local is null && online is null) return;
            if (local is not null && !await ApproveReplicationAsync(local)) return;
            if (published is not null && _state.Replication is { } previous)
            {
                string current = previous.Components.FirstOrDefault(c => c.Id == "hub")?.ProductVersion
                    ?? published.InstalledVersion ?? "Unknown";
                if (!await ConfirmInlineAsync($"Switch to {published.Request.Channel}?",
                    "This channel will replace your saved local source.", "Switch channel",
                    fields: [("Current source", previous.Name), ("Current build", current),
                        ("New build", $"{published.Request.Channel} v{published.TargetVersion}"),
                        ("Destination", published.Request.Destination)],
                    warning: "The published build may be older than the installed build.")) return;
            }
            if (IsDisposed || !ReferenceEquals(local, _replication) || !ReferenceEquals(published, _plan) ||
                !ReferenceEquals(online, _onlineReview) || !_presenter.TryBeginApply()) return;
        }
        else if (operation == Operation.ChangeChannel)
        {
            if (!CanCheckOnline || !_presenter.TryBeginOperation()) return;
        }
        else
        {
            if (_state.Replication is not { } saved) return;
            if (operation == Operation.Resume)
            {
                if (!saved.Pending) return;
                if (InstallerPresenter.ResumeNeedsReview(saved, Elevated))
                {
                    System.Diagnostics.Trace.TraceInformation("Elevated. Reviewing the pending folder update before finishing it.");
                    try
                    {
                        var pending = _service.ReviewPending(_config);
                        if (!await ApproveReplicationAsync(pending, finishing: true)) return;
                        reviewed = pending.Intent;
                    }
                    catch (Exception ex) { _status.Text = ex.Message; return; }
                }
                if (!_presenter.TryBeginApply(resumePending: true)) return;
            }
            else
            {
                if (operation == Operation.Discard)
                {
                    if (!saved.Pending) return;
                    var problem = _service.DiscardPairWarning(saved);
                    if (!InstallerDialog.Confirm(this, "Discard the saved update?",
                        "Installed files will stay in place. Choose Keep update to finish later.",
                        "Discard update", "Keep update", fields: [("Destination", saved.Destination),
                            ("Saved update", DistributionService.PendingSummary(saved))], warning: problem)) return;
                }
                if (!_presenter.TryBeginOperation()) return;
            }
        }

        CancelScan();
        CancelReview();
        _inputs.Enabled = _actions.Enabled = false;
        _progress.Visible = true;
        _restartNote = _reopenRoot = null;
        if (operation != Operation.Apply) _installingFresh = false;
        string? completed = null;
        ShowStep(operation switch
        {
            Operation.Verify => Step.Verifying,
            Operation.Apply or Operation.Resume => Step.Applying,
            _ => Step.Checking
        });
        _status.Text = operation == Operation.Verify ? "Verifying recorded files…" : "Checking files…";
        bool handedOff = false;
        bool refreshLocal = false;
        string? pendingMessage = null;
        string? recoveryWarning = null;
        bool verified = false;
        bool resumeFailed = false;
        bool canceledReview = false;
        try
        {
            var progress = new Progress<InstallProgress>(p => { if (_presenter.Busy) _status.Text = p.Message; });
            if (operation == Operation.ChangeChannel)
            {
                (channelChoice, local) = await PrepareChannelChangeAsync();
                if (local is not null) ShowStep(Step.Applying);
            }
            if (online is not null) local = await PrepareOnlineAsync(online);
            var result = await Task.Run(() => operation switch
            {
                Operation.ChangeChannel when local is null => Task.FromResult(new DistributionResult(
                    0, new { changedChannel = true }, "Update channel saved.", channelChoice!.Release!.Channel)),
                Operation.Discard => Task.FromResult(_service.DiscardPending(_config, InstallerPreferences.StateKey(_state))),
                Operation.Resume when reviewed is not null => _service.ResumeReviewedAsync(_config, reviewed, progress),
                Operation.Resume => _service.ResumeReplicationAsync(_config, progress),
                Operation.Verify => _service.RunAsync(CliOptions.Parse(["verify", "--config", _config, "--no-self-update"]), [], progress),
                _ when local is not null => _service.ApplyReplicationAsync(local, progress),
                _ => _service.ApplyAsync(published!, progress)
            });
            if (result.ExitCode == 20 && !result.HandedOff && operation != Operation.Verify)
            {
                result = await OfferRestartAsync(result, published, local?.Intent ?? reviewed ?? _state.Replication, progress);
                if (result.ExitCode == 20) { _replacing = false; pendingMessage = result.Text; }
            }
            handedOff = result.HandedOff;
            recoveryWarning = (result.Value as DistributionService.CompletedUpdate)?.Warning;
            if (result.ExitCode == 0 && (operation is Operation.Apply or Operation.Resume || operation == Operation.ChangeChannel && local is not null))
            {
                completed = published is not null ? $"MBXHub + Shell    {published.Request.Destination}"
                    : InstalledSummary(local?.Intent ?? reviewed ?? _state.Replication!, operation == Operation.Resume);
            }
            verified = operation == Operation.Verify && result.ExitCode == 0;
            refreshLocal = result.ExitCode == 0 && (_sources.SelectedItem is string || IsOnline || operation is Operation.Discard or Operation.ChangeChannel);
            _status.Text = result.Text;
            ShowRestartResult();
            if (result.ExitCode == 20) _summary.Rows.Clear();
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            if (operation == Operation.ChangeChannel)
                System.Diagnostics.Trace.TraceInformation("Channel change stopped. {0}", ex.Message);
            canceledReview = online is not null && ex is OperationCanceledException;
            resumeFailed = operation == Operation.Resume;
            if (resumeFailed) System.Diagnostics.Trace.TraceWarning("Finish update failed. {0}", ex.Message);
        }
        finally
        {
            _presenter.EndApply();
            _progress.Visible = false;
        }
        if (handedOff) { Close(); return; }

        // Even a failed placement may have saved recoverable intent. Require a fresh review.
        try
        {
            await ReadStateAsync();
            if (IsDisposed) return;
            _inputs.Enabled = _actions.Enabled = true;
            if (PendingHeld)
            {
                _apply.Visible = false;
                _locations.Text = _installed.Text;
                if (resumeFailed) _status.Text += "\nUse Advanced to review current files or discard the saved update.";
                ShowStep(Step.Saved);
                return;
            }
            // An interrupted switch may finish after the old channel's review was shown.
            // Never leave that offer armed or selectable after the subscription changes.
            if (channelChoice?.Release is { } target && _state.InstalledChannel() == target.Channel && refreshLocal)
            {
                RememberSelection();
                SelectOnlineSource(channelChoice);
                await ChangeSourceAsync();
                if (!IsDisposed && !_presenter.Busy)
                {
                    _status.Text = $"Now following {target.Channel}. " + (recoveryWarning ?? _status.Text);
                    if (completed is not null && !_apply.Enabled) ShowStep(Step.Finished, completed);
                }
                return;
            }
            var operationText = _status.Text;
            bool staleOffer = _state.InstalledChannel() is { } current &&
                _sources.Items.OfType<OnlineChoice>().Any(item => item.Release is { } offer && offer.Channel != current);
            if (staleOffer)
            {
                SelectOnlineSource(null);
                await ChangeSourceAsync();
                if (IsDisposed) return;
            }
            if ((canceledReview || operation == Operation.ChangeChannel) && !refreshLocal && !PendingHeld)
            {
                if (!staleOffer) await ReviewAsync();
                if (!IsDisposed && !_presenter.Busy) _status.Text = operationText;
                return;
            }
            if (pendingMessage is not null)
            {
                if (published is not null) await ReviewAsync();
                else ShowStep(Step.Recovery);
                if (!IsDisposed) _status.Text = pendingMessage;
            }
            else if (refreshLocal)
            {
                // The journal contains only applied groups. Keep the user's choices for the next check.
                if (operation is Operation.Apply or Operation.Resume or Operation.Discard)
                {
                    RememberSelection();
                    ShowSettings(false);
                }
                // A resumed online update has no live offer in a newly opened window.
                // Leave its result visible instead of comparing an unrelated folder.
                if (operation == Operation.Resume && !IsOnline &&
                    (_state.Replication is { LiveChannel: not null } or { LiveTrueDat: true } or { PackageRoles: not null }
                     || IsPeer && Selection is null))
                {
                    CancelReview();
                    _summary.Rows.Clear();
                    _locations.Text = _installed.Text;
                    _status.Text = resumingSwitch ? $"Now following {_state.InstalledChannel()}. " + operationText : operationText;
                    ShowStep(Step.Finished, completed);
                }
                else await ReviewAsync(completed);
                if (verified && !IsDisposed && !_presenter.Busy)
                    _status.Text = "Recorded files verified. " + _status.Text;
                else if (recoveryWarning is not null && !IsDisposed && !_presenter.Busy)
                    _status.Text = recoveryWarning + "\n" + _status.Text;
            }
            else if (completed is not null) ShowStep(Step.Finished, completed);
            else if (!staleOffer) ShowStep(Step.Recovery, "Check the files again before retrying.");
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            _status.Text += "\n" + ex.Message;
            ShowStep(Step.Unavailable, "Reopen MBXDist to recheck the saved installation.");
        }
    }
}
