using System.Drawing;
using System.Windows.Forms;
using MBXDist.Core.Model;
using MBXDist.Core.State;
namespace MBXDist.App;

/// <summary>Small native front end; all apply decisions stay in DistributionService.</summary>
public sealed class InstallerForm : Form
{
    private const string Package = "halrad.mbxhub.core";
    private readonly ReleaseIndex _releases;
    private readonly DistributionService _service;
    private readonly string _config;
    private readonly CliOptions _options;
    private readonly InstallerPresenter _presenter = new();
    private readonly ComboBox _channels = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Release channel" };
    private readonly TextBox _folder = new() { ReadOnly = true, Dock = DockStyle.Fill, AccessibleName = "Installation folder" };
    private readonly Button _browse = new() { Text = "&Browse…", AutoSize = true };
    private readonly Button _apply = new() { Text = "Install", AutoSize = true, Enabled = false };
    private readonly Label _installed = new() { AutoSize = true };
    private readonly Label _available = new() { AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(520, 0), AccessibleName = "Installation status" };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Fill, Visible = false, Style = ProgressBarStyle.Marquee };
    private InstallPlan? _plan;
    private int _revision;
    private bool _busy;
    private bool _loaded;
    public InstallerForm(ReleaseIndex releases, DistributionService service, CliOptions options)
    {
        _releases = releases; _service = service; _config = options.Config; _options = options;
        Text = "MBXHub installer"; StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(580, 420); MaximizeBox = false;
        Font = new Font("Segoe UI", 10);
        var body = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(24), ColumnCount = 2 };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var header = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, BackColor = Color.FromArgb(14, 27, 51), Padding = new Padding(12) };
        var stream = typeof(InstallerForm).Assembly.GetManifestResourceStream("MBXDist.App.Assets.mbxhub-512.png") ?? throw new InvalidDataException("embedded brand asset missing");
        using (stream) using (var image = Image.FromStream(stream))
        {
            var logo = new PictureBox { Image = new Bitmap(image), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(64, 64), AccessibleName = "MBXHub" };
            header.Controls.Add(logo); FormClosed += (_, _) => logo.Image?.Dispose();
        }
        header.Controls.Add(new Label { Text = "MBXHub", AutoSize = true, ForeColor = Color.FromArgb(232, 163, 23), Font = new Font(Font.FontFamily, 23, FontStyle.Bold), Margin = new Padding(12) });
        void Row(Control control) { body.Controls.Add(control, 0, body.RowCount++); body.SetColumnSpan(control, 2); control.Margin = new Padding(0, 8, 0, 8); }
        Row(header); Row(_installed); Row(_available); Row(new Label { Text = "Release &channel", AutoSize = true }); Row(_channels);
        Row(new Label { Text = "MusicBee Plugins folder", AutoSize = true });
        int row = body.RowCount++; body.Controls.Add(_folder, 0, row); body.Controls.Add(_browse, 1, row);
        Row(_apply); Row(_progress); Row(_status); Controls.Add(body);
        foreach (var channel in Enum.GetValues<ReleaseChannel>()) if (releases.Channels.ContainsKey(channel)) _channels.Items.Add(channel);
        _available.Text = string.Join("    ", Enum.GetValues<ReleaseChannel>().Select(c => $"{c}: {(releases.Channels.TryGetValue(c, out var catalog) ? catalog.Packages.FirstOrDefault(p => p.Id == Package)?.Version ?? "Unavailable" : "Unavailable")}"));
        _browse.Click += async (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Choose MusicBee's Plugins folder", UseDescriptionForTitle = true, SelectedPath = _presenter.Destination, ShowNewFolderButton = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            _presenter.SelectFolder(dialog.SelectedPath); _folder.Text = _presenter.Destination; await RefreshPlanAsync();
        };
        _channels.SelectedIndexChanged += async (_, _) => { if (_loaded) await RefreshPlanAsync(); };
        _apply.Click += async (_, _) => { if (_plan is null) await RefreshPlanAsync(); else await ApplyAsync(); };
        FormClosing += (_, e) => { if (_busy) { e.Cancel = true; _status.Text = "Wait for the current file operation to finish before closing."; } };
        Shown += async (_, _) =>
        {
            try
            {
                _busy = true; _browse.Enabled = false; _channels.Enabled = false;
                var startup = new List<string> { "check", "--config", _config, "--feed", _options.Feed };
                if (_options.NoSelfUpdate) startup.Add("--no-self-update");
                if (_options.Channel is not null) { startup.Add("--channel"); startup.Add(_options.Channel.Value.ToString().ToLowerInvariant()); }
                var handoff = new List<string> { "gui", "--config", _config, "--feed", _options.Feed };
                if (_options.Channel is not null) { handoff.Add("--channel"); handoff.Add(_options.Channel.Value.ToString().ToLowerInvariant()); }
                _status.Text = "Checking installer and installed packages…";
                var progress = new Progress<InstallProgress>(p => _status.Text = p.Message);
                var result = await Task.Run(() => _service.RunAsync(CliOptions.Parse(startup.ToArray()), handoff.ToArray(), progress));
                if (result.HandedOff) { _busy = false; Close(); return; }
                _busy = false; _browse.Enabled = true; _channels.Enabled = true;
                var state = new StateStore(_config).Load();
                _channels.SelectedItem = _options.Channel ?? state.PendingChannel ?? state.Channel;
                _presenter.SelectFolder(state.TargetRoots.GetValueOrDefault("musicbee-plugins")); _folder.Text = _presenter.Destination;
                _loaded = true; await RefreshPlanAsync();
            }
            catch (Exception ex) { _busy = false; _browse.Enabled = true; _channels.Enabled = true; _loaded = true; _status.Text = ex.Message; }
        };
    }
    private async Task RefreshPlanAsync()
    {
        int revision = ++_revision; _plan = null; _apply.Enabled = false;
        if (_busy) return;
        try
        {
            var state = new StateStore(_config).Load();
            _installed.Text = "Installed: " + (state.Packages.GetValueOrDefault(Package)?.Version ?? "Not installed");
            if (_channels.SelectedItem is not ReleaseChannel channel) { _status.Text = "This channel is unavailable in this installer."; return; }
            var error = InstallerPresenter.ValidateDestination(_presenter.Destination);
            if (error is not null) { _status.Text = error; return; }
            _status.Text = "Checking installation…";
            var request = new InstallRequest(Package, channel, _presenter.Destination, _config, state.Channel != channel, _options.Feed);
            var plan = await Task.Run(() => _service.PlanAsync(request));
            if (revision != _revision || IsDisposed) return;
            if (!plan.HasChanges)
            {
                _status.Text = plan.InstalledVersion == plan.TargetVersion ? "Installed files are verified and up to date." : $"Installed v{plan.InstalledVersion} is newer than {channel} v{plan.TargetVersion}. No changes planned.";
                return;
            }
            _plan = plan; _apply.Text = InstallerPresenter.ActionLabel(plan.InstalledVersion, plan.TargetVersion, channel);
            _status.Text = $"{plan.InstalledVersion ?? "Not installed"} → {plan.TargetVersion}. Nothing changes until you click {_apply.Text}.";
            _apply.Enabled = true;
        }
        catch (Exception ex) { if (revision == _revision) _status.Text = ex.Message; }
    }
    private async Task ApplyAsync()
    {
        if (_busy || _plan is null) return;
        _busy = true; _apply.Enabled = false; _channels.Enabled = false; _browse.Enabled = false; _progress.Visible = true;
        var plan = _plan; _plan = null;
        try
        {
            var progress = new Progress<InstallProgress>(p => _status.Text = p.Message);
            var result = await Task.Run(() => _service.ApplyAsync(plan, progress));
            _status.Text = result.ExitCode switch { 0 => "Installation verified and applied.", 20 => "Files are pending. Close MusicBee, then click Install again to finish.", _ => result.Text };
            _installed.Text = "Installed: " + (new StateStore(_config).Load().Packages.GetValueOrDefault(Package)?.Version ?? "Not installed");
        }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally
        {
            _busy = false; _progress.Visible = false; _channels.Enabled = true; _browse.Enabled = true;
            // A new review is required after every apply, including failed or pending operations.
            _apply.Text = "&Review installation"; _apply.Enabled = true;
            _plan = null;
        }
    }
}
