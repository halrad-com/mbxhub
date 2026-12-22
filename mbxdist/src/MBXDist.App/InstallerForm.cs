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
    private readonly TextBox _folder = new() { ReadOnly = true, Dock = DockStyle.Fill, AccessibleName = "Destination Plugins folder" };
    private readonly Button _browse = new() { Text = "Choose &destination…", AutoSize = true };
    private readonly Button _apply = new() { Text = "Install", AutoSize = true, Enabled = false };
    private readonly Button _review = new() { Text = "&Refresh", AutoSize = true };
    private readonly Button _resume = new() { Text = "Finish &pending files", AutoSize = true };
    private readonly Button _verify = new() { Text = "&Verify installed files", AutoSize = true };
    private readonly Label _installed = Note("Installed build");
    private readonly Label _available = Note("Published builds");
    private readonly Label _status = Note("Installation status");
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Top, Visible = false, Style = ProgressBarStyle.Marquee, Height = 10 };
    private readonly TableLayoutPanel _inputs = new() { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Top, Enabled = false };
    private LocalState _state = new();
    private InstallPlan? _plan;
    private CancellationTokenSource? _reviewCancellation;
    private bool _loaded;

    private static Label Note(string name) => new() { AutoSize = true, UseMnemonic = false, AccessibleName = name };
    private static FlowLayoutPanel Line(params Control[] controls)
    {
        var line = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
        line.Controls.AddRange(controls);
        return line;
    }

    private void Row(Control item)
    {
        _inputs.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _inputs.Controls.Add(item, 0, _inputs.RowCount++);
    }

    public InstallerForm(ReleaseIndex releases, DistributionService service, CliOptions options)
    {
        _service = service; _config = options.Config; _options = options;
        Text = "MBXHub installer";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        MinimumSize = new Size(580, 400);
        ClientSize = new Size(650, 430);
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16), AutoScroll = true };
        _inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        using var stream = typeof(InstallerForm).Assembly.GetManifestResourceStream("MBXDist.App.Assets.mbxhub-512.png")
            ?? throw new InvalidDataException("embedded brand asset missing");
        using var image = Image.FromStream(stream);
        var logo = new PictureBox { Image = new Bitmap(image), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(48, 48), AccessibleName = "MBXHub" };
        var header = Line(logo, new Label { Text = "MBXHub", AutoSize = true, ForeColor = Color.FromArgb(232, 163, 23), Font = new Font(Font.FontFamily, 20, FontStyle.Bold), Margin = new Padding(8) });
        header.BackColor = Color.FromArgb(14, 27, 51);
        header.Padding = new Padding(6);
        Row(header);
        foreach (var channel in Enum.GetValues<ReleaseChannel>())
            if (releases.Channels.ContainsKey(channel)) _sources.Items.Add(channel);
        _sources.Items.AddRange([InstallerPresenter.Peer, InstallerPresenter.Internal]);
        Row(Line(new Label { Text = "&Source", AutoSize = true, Margin = new Padding(3, 7, 8, 3) }, _sources,
            _sharingOnly, _scanAgain, _browseSource));
        Row(_installed);
        _available.Text = string.Join("    ", Enum.GetValues<ReleaseChannel>().Select(c =>
            $"{c}  {(releases.Channels.TryGetValue(c, out var catalog) ? catalog.Packages.FirstOrDefault(p => p.Id == Package)?.Version ?? "Unavailable" : "Unavailable")}"));
        Row(_available);
        AddPeerControls();
        var location = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoSize = true };
        location.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        location.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        location.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        location.Controls.Add(new Label { Text = "Destination (MusicBee Plugins)", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
        location.Controls.Add(_folder);
        location.Controls.Add(_browse);
        Row(location);
        Row(Line(_apply, _review, _resume, _verify));
        _status.Dock = DockStyle.Top;
        _status.Padding = new Padding(3, 6, 3, 10);
        body.Controls.AddRange([_status, _progress, _inputs]);
        Controls.Add(body);
        void WrapLabels()
        {
            var wrap = new Size(Math.Max(260, body.ClientSize.Width - body.Padding.Horizontal - 16), 0);
            _status.MaximumSize = _installed.MaximumSize = _details.MaximumSize = _sourcePath.MaximumSize = wrap;
        }
        body.ClientSizeChanged += (_, _) => WrapLabels();
        WrapLabels();

        _browse.Click += async (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Destination — install to this MusicBee Plugins folder", UseDescriptionForTitle = true, SelectedPath = _presenter.Destination, ShowNewFolderButton = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            if (InstallerPreferences.OwnedDestination(_state) is { } owned &&
                !string.Equals(Path.TrimEndingDirectorySeparator(dialog.SelectedPath),
                    Path.TrimEndingDirectorySeparator(owned), StringComparison.OrdinalIgnoreCase))
            {
                _status.Text = $"This config already manages {owned}. Use a separate config for another installation.";
                return;
            }
            _presenter.SelectFolder(dialog.SelectedPath);
            _folder.Text = _presenter.Destination;
            RememberSelection();
            await ReviewAsync();
        };
        _sources.SelectedIndexChanged += async (_, _) =>
        {
            if (!_loaded) return;
            RememberSelection();
            await ChangeSourceAsync();
        };
        _review.Click += async (_, _) => await ReviewAsync();
        _apply.Click += async (_, _) => await RunOperationAsync(Operation.Apply);
        _resume.Click += async (_, _) => await RunOperationAsync(Operation.Resume);
        _verify.Click += async (_, _) => await RunOperationAsync(Operation.Verify);
        FormClosing += (_, e) =>
        {
            if (!_presenter.Busy) return;
            e.Cancel = true;
            _status.Text = "Wait for the current file operation to finish before closing.";
        };
        FormClosed += (_, _) => { CancelScan(); CancelReview(); logo.Image?.Dispose(); };
        Shown += async (_, _) =>
        {
            try
            {
                // Resolve preferences before starting discovery. No public update check on startup.
                await ReadStateAsync();
                if (IsDisposed) return;
                var draft = options.Channel is null ? InstallerPreferences.Load(_config, _state) : null;
                _presenter.SelectSourceFolder(draft?.Folder ?? _state.Replication?.Folder);
                _presenter.SelectFolder(draft?.Destination ?? _state.Replication?.Destination ?? _state.TargetRoots.GetValueOrDefault("musicbee-plugins"));
                _folder.Text = _presenter.Destination;
                _cast.Checked = draft?.Cast ?? _state.Replication?.Cast == true;
                _go.Checked = draft?.Go ?? _state.Replication?.Go == true;
                _preferredHubId = draft?.HubId ?? _state.Replication?.HubId;
                _sources.Width = _sources.Items.Cast<object>().Max(item =>
                    TextRenderer.MeasureText(item.ToString(), _sources.Font).Width) + SystemInformation.VerticalScrollBarWidth + 16;
                _sources.SelectedItem = draft is null
                    ? InstallerPresenter.InitialSource(releases, _state, options.Channel)
                    : draft.Peer ? InstallerPresenter.Peer : InstallerPresenter.Internal;
                _loaded = _inputs.Enabled = true;
                await ChangeSourceAsync();
                if (!IsDisposed && _sources.SelectedItem is null) _sources.DroppedDown = true;
            }
            catch (Exception ex) { if (!IsDisposed) _status.Text = ex.Message; }
        };
    }

    private async Task ReadStateAsync()
    {
        var state = await Task.Run(() => new StateStore(_config).Load());
        if (IsDisposed) return;
        _state = state;
        var recorded = state.Packages.GetValueOrDefault(Package)?.Version;
        var saved = state.Replication;
        var build = saved?.Components.FirstOrDefault(c => c.Id == "hub")?.ProductVersion;
        _installed.Text = saved?.Pending == true
            ? $"Pending {build} from {saved.Name} in {saved.Destination}. Close any program locking the files, then finish the pending files."
            : $"Recorded installation   {build ?? recorded ?? "None"}";
        _resume.Visible = saved?.Pending == true;
        _verify.Visible = saved is not null;
    }

    private void CancelReview()
    {
        _reviewCancellation?.Cancel();
        _reviewCancellation?.Dispose();
        _reviewCancellation = null;
        _plan = null;
        _replication = null;
        _apply.Enabled = false;
    }

    private async Task ReviewAsync()
    {
        if (!_loaded || _presenter.Busy) return;
        CancelReview();
        int revision = _presenter.BeginReview();
        _reviewCancellation = new CancellationTokenSource();
        var token = _reviewCancellation.Token;
        var destination = _presenter.Destination;
        try
        {
            if (_sources.SelectedItem is not ReleaseChannel channel)
            {
                await ReviewLocalAsync(revision, destination, token);
                return;
            }
            _apply.Text = "Install";
            _status.Text = "Checking installation…";
            var error = await Task.Run(() => InstallerPresenter.ValidateDestination(destination), token);
            if (token.IsCancellationRequested) return;
            if (error is not null) { _status.Text = error; return; }
            if (_state.Replication?.Pending == true) { _status.Text = "Finish pending files before switching to a published channel."; return; }
            var request = new InstallRequest(Package, channel, destination, _config,
                _state.Replication is not null || _state.Channel != channel, _options.Feed);
            var plan = await Task.Run(() => _service.PlanAsync(request, token), token);
            if (token.IsCancellationRequested) return;
            if (!_presenter.AcceptReview(revision, plan.HasChanges))
            {
                _status.Text = plan.InstalledVersion == plan.TargetVersion ? "Installed files are verified and up to date."
                    : $"Installed v{plan.InstalledVersion} is newer than {channel} v{plan.TargetVersion}. No changes planned.";
                return;
            }
            _plan = plan;
            _apply.Text = InstallerPresenter.ActionLabel(plan.InstalledVersion, plan.TargetVersion, channel);
            _status.Text = $"{plan.InstalledVersion ?? "Not installed"} → {plan.TargetVersion}. Nothing changes until you click {_apply.Text}.";
            _apply.Enabled = true;
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) _status.Text = ex.Message; }
    }

    private async Task<DistributionResult> ApplyPublishedAsync(InstallPlan plan, IProgress<InstallProgress> progress)
    {
        if (!_options.NoSelfUpdate)
        {
            var channel = plan.Request.Channel.ToString().ToLowerInvariant();
            string[] args = ["--config", _config, "--feed", _options.Feed, "--channel", channel];
            var check = await _service.RunAsync(CliOptions.Parse(["check", .. args]), ["gui", .. args], progress);
            if (check.HandedOff) return check;
        }
        return await _service.ApplyAsync(plan, progress);
    }

    private enum Operation { Apply, Resume, Verify }

    private async Task RunOperationAsync(Operation operation)
    {
        var published = _plan;
        var local = _replication;
        if (_presenter.Busy) return;
        if (operation == Operation.Apply)
        {
            if (published is null && local is null) return;
            if (local is not null && !InstallerPresenter.CanUpdateDirectly(local, _state)
                && !ConfirmReplication(local)) return;
            if (published is not null && _state.Replication is { } previous &&
                MessageBox.Show(this, InstallerPresenter.PublishedSwitchNotice(previous, published), "Switch to a published channel",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (!_presenter.TryBeginApply()) return;
        }
        else
        {
            if (_state.Replication is not { } saved) return;
            if (operation == Operation.Resume)
            {
                if (!saved.Pending || !_presenter.TryBeginApply(resumePending: true)) return;
            }
            else if (!_presenter.TryBeginOperation()) return;
        }

        CancelScan();
        CancelReview();
        _inputs.Enabled = false;
        _progress.Visible = true;
        _status.Text = operation == Operation.Verify ? "Verifying recorded files…" : "Checking files…";
        bool handedOff = false;
        bool refreshLocal = false;
        bool verified = false;
        try
        {
            var progress = new Progress<InstallProgress>(p => { if (_presenter.Busy) _status.Text = p.Message; });
            var result = await Task.Run(() => operation switch
            {
                Operation.Resume => _service.ResumeReplicationAsync(_config, progress),
                Operation.Verify => _service.RunAsync(CliOptions.Parse(["verify", "--config", _config, "--no-self-update"]), [], progress),
                _ when local is not null => _service.ApplyReplicationAsync(local, progress),
                _ => ApplyPublishedAsync(published!, progress)
            });
            handedOff = result.HandedOff;
            verified = operation == Operation.Verify && result.ExitCode == 0;
            refreshLocal = result.ExitCode == 0 && _sources.SelectedItem is string;
            _status.Text = result.Text;
            if (result.ExitCode == 20) _status.Text += "\nClose the program holding the file and retry.";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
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
            _inputs.Enabled = true;
            if (refreshLocal)
            {
                await ReviewAsync();
                if (verified && !IsDisposed && !_presenter.Busy)
                    _status.Text = "Recorded files verified. " + _status.Text;
            }
        }
        catch (Exception ex) { if (!IsDisposed) _status.Text += "\n" + ex.Message; }
    }
}
