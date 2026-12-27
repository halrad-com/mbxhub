using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using MBXDist.Core.Model;
using MBXDist.Core.Net;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    // The graph projects the active review. Only the presenter can authorize an apply.
    private enum Step { Finding, Target, Source, Checking, UpdatingInstaller, Incomplete, Current, Review, Saved, Applying, Verifying, Finished, Recovery, Unavailable }
    private Step _step;
    private bool _playerFound;
    private string? _reopenRoot;
    private string? _restartNote;
    private bool _installingFresh;
    private readonly LinkLabel _restartResult = Link("");
    private readonly Button _viewSwitch = new() { Text = "&Advanced", AutoSize = true, Anchor = AnchorStyles.Right,
        Margin = new Padding(10), UseVisualStyleBackColor = true, ForeColor = SystemColors.ControlText };
    private readonly Panel _advanced = new() { Dock = DockStyle.Fill, Visible = false, AutoScroll = true };
    private readonly TableLayoutPanel _overview = new() { Dock = DockStyle.Top, AutoSize = true,
        ColumnCount = 1, Padding = new Padding(12, 12, 12, 6) };
    private readonly Label _heading = Note("Next step");
    private readonly Label _target = Note("Installation destination");
    private readonly Label _description = Note("Installation details");
    private readonly Steps _steps = new();
    private readonly Button _primary = new() { AutoSize = true, MinimumSize = new Size(144, 40),
        FlatStyle = FlatStyle.Flat, Padding = new Padding(12, 2, 12, 2) };
    private readonly FlowLayoutPanel _quickActions = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
    private readonly LinkLabel _changeTarget = Link("Change");
    private readonly LinkLabel _chooseFolder = Link("Choose folder…");
    private readonly LinkLabel _getPlayer = Link("Download MusicBee");
    private readonly LinkLabel _localFiles = Link("Use local files");
    private readonly LinkLabel _online = Link("Check online");
    private readonly LinkLabel _editSelection = Link("Choose components…");
    private readonly LinkLabel _fileDetails = Link("View file details");
    private readonly LinkLabel _offline = Link("");
    private Func<Task>? _next;

    private static LinkLabel Link(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(12, 6, 4, 6),
        LinkColor = SystemInformation.HighContrast ? SystemColors.HotTrack : Shade(Color.FromArgb(16, 82, 158), Color.LightSkyBlue)
    };

    private void AddBootstrap(Control brand, Panel body, TableLayoutPanel footer)
    {
        var header = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top, BackColor = brand.BackColor };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(brand);
        header.Controls.Add(_viewSwitch);
        _viewSwitch.Click += (_, _) => ShowAdvanced(!_advanced.Visible);

        var headingFont = new Font(Font.FontFamily, 17, FontStyle.Bold);
        _heading.Font = headingFont;
        Disposed += (_, _) => headingFont.Dispose();
        _heading.Margin = new Padding(3, 4, 3, 4);
        _description.Margin = new Padding(3, 6, 3, 6);
        _target.Anchor = AnchorStyles.Left;
        _overview.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _overview.Controls.Add(_heading);
        _overview.Controls.Add(Line(_target, _runningTarget, _changeTarget));
        _runningTarget.SelectionChangeCommitted += async (_, _) =>
        {
            if (_runningTarget.SelectedItem is DestinationChoice copy)
            {
                await SelectMusicBeeAsync(copy.Path);
                if (!IsDisposed && _runningTarget.Visible && !SameFolder(copy.Path, _presenter.Destination))
                    SetRunningTargets(true);
            }
        };
        _overview.Controls.Add(_steps);
        _overview.Controls.Add(_description);
        _fileDetails.Margin = new Padding(3, 2, 3, 4);
        _fileDetails.LinkClicked += (_, _) =>
        {
            ShowSettings(false);
            ShowAdvanced(true);
            _summary.Focus();
        };
        _overview.Controls.Add(_fileDetails);
        _overview.ClientSizeChanged += (_, _) =>
        {
            int width = Math.Max(260, _overview.ClientSize.Width - _overview.Padding.Horizontal - 10);
            _description.MaximumSize = _heading.MaximumSize = new Size(width, 0);
            _target.MaximumSize = new Size(Math.Max(200, width - _changeTarget.PreferredWidth - 20), 0);
        };
        _advanced.Controls.AddRange([_summary, _inputs, _locations]);
        _pages.Controls.AddRange([_advanced, _overview, _copyLocations, _copies]);
        body.Controls.AddRange([_pages, header]);

        _primary.FlatAppearance.BorderSize = 0;
        _primary.BackColor = SystemInformation.HighContrast ? SystemColors.Highlight : Shade(Color.FromArgb(15, 74, 146), Color.FromArgb(244, 178, 49));
        _primary.ForeColor = SystemInformation.HighContrast ? SystemColors.HighlightText : Shade(Color.White, Color.FromArgb(14, 27, 51));
        _primary.Click += async (_, _) =>
        {
            if (_next is { } action && (_actions.Enabled || _step == Step.Unavailable) && !_presenter.Busy)
                await action();
        };
        _offline.Text = _offlinePackage.Text;
        _offline.LinkClicked += (_, _) => GetOfflinePackage();
        _changeTarget.LinkClicked += async (_, _) => await BrowseMusicBeeAsync();
        _chooseFolder.LinkClicked += async (_, _) => await BrowseMusicBeeAsync();
        _getPlayer.LinkClicked += (_, _) => DownloadMusicBee();
        _localFiles.LinkClicked += async (_, _) => await UseLocalAsync();
        _online.LinkClicked += async (_, _) => await CheckOnlineAsync();
        _editSelection.LinkClicked += (_, _) => ShowAdvanced(true, settings: true);
        _quickActions.Controls.AddRange([_primary, _chooseFolder, _getPlayer, _editSelection, _online, _localFiles, _offline]);
        _actions.Visible = false;
        _actions.EnabledChanged += (_, _) => _quickActions.Enabled = _changeTarget.Enabled = _restartResult.Enabled = _actions.Enabled;
        _restartResult.LinkClicked += async (_, _) => await ReopenAsync();
        footer.Controls.Add(_quickActions);
        Shown += (_, _) => QueueOverviewFit();
        DpiChanged += (_, _) => QueueOverviewFit();
        _overview.VisibleChanged += (_, _) => QueueOverviewFit();
        footer.SizeChanged += (_, _) => QueueOverviewFit();
        ResizeBegin += (_, _) => _resizing = true;
        ResizeEnd += (_, _) => _resizing = false;
        ShowStep(Step.Finding);
    }

    private bool _resizing;
    private bool _overviewFitQueued;

    // Let the status, actions and results wrap before measuring the space left for Overview.
    private void QueueOverviewFit()
    {
        if (_overviewFitQueued || _resizing || !IsHandleCreated || !_overview.Visible || Disposing || IsDisposed) return;
        _overviewFitQueued = true;
        BeginInvoke(new Action(() =>
        {
            _overviewFitQueued = false;
            if (Disposing || IsDisposed || _resizing || !_overview.Visible || WindowState != FormWindowState.Normal) return;

            // Count any warnings above the overview, even when scrolled. Only grow, so
            // removing the scrollbar or showing a shorter step cannot shrink the window.
            int extra = _overview.Bottom - _pages.AutoScrollPosition.Y - _pages.ClientSize.Height;
            if (extra > 0) AdjustWindowHeight(extra + LogicalToDeviceUnits(6));
        }));
    }

    private void ShowAdvanced(bool open, bool settings = false)
    {
        // Visibility is the only thing that changes. In particular, don't reselect
        // a source, cancel an active check, or rediscover peers on a view switch.
        _overview.Visible = _quickActions.Visible = !open;
        _advanced.Visible = _actions.Visible = open;
        _viewSwitch.Text = open ? "&Overview" : "&Advanced";
        ShowRestartResult();
        if (open)
        {
            if (settings || _step is Step.Source or Step.Target) ShowSettings(true);
            else if (_inputs.Visible) ShowLibraryPicker();
            FitWindow();
        }
        else if (_primary.Visible) _primary.Focus();
        Trace.TraceInformation("Installer view changed to {0}.", open ? "Advanced" : "Overview");
    }

    private async Task FindPlayerAsync()
    {
        _actions.Enabled = _inputs.Enabled = false;
        ShowStep(Step.Finding);
        try
        {
            await DiscoverDestinationAsync(CancellationToken.None);
            if (IsDisposed) return;
            RememberSelection();
            _status.Text = "";
            ShowStep(_playerFound ? Step.Source : Step.Target);
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            _status.Text = ex.Message;
            ShowStep(Step.Target);
        }
        finally { if (!IsDisposed) _actions.Enabled = _inputs.Enabled = true; }
    }

    private async Task UseLocalAsync()
    {
        if (!CanCheckOnline || _presenter.Busy) return;
        _rescan = true;
        SelectOnlineSource(null);
        RememberSelection();
        await ChangeSourceAsync();
        if (!IsDisposed && _step == Step.Incomplete && _presenter.SourceFolder.Length == 0 && !IsOnline && !IsPeer)
            await BrowseSourceAsync();
    }

    private Task RetryCheckAsync()
    {
        _rescan = true;
        if (IsOnline && CanCheckOnline) return CheckOnlineAsync();
        if (IsPeer && Selection is null) return ScanAsync();
        return ReviewAsync();
    }

    // Keep the restart outcome visible even when a follow-up check finds more updates.
    private void ShowRestartResult()
    {
        const string retry = "Open MusicBee";
        bool link = _reopenRoot is not null && (_advanced.Visible || _step != Step.Finished);
        _restartResult.Text = link ? $"{_restartNote}    {retry}" : _restartNote ?? "";
        _restartResult.LinkArea = link ? new LinkArea(_restartResult.Text.Length - retry.Length, retry.Length) : new LinkArea(0, 0);
        _restartResult.Visible = _restartNote is not null;
    }

    private Task ReopenAsync()
    {
        if (_reopenRoot is { } root)
        {
            var error = MusicBeeRestart.TryReopen(root);
            _restartNote = error ?? "MusicBee reopened.";
            if (error is null) _reopenRoot = null;
            if (_step == Step.Finished) ShowStep(Step.Finished, _finished);
            else ShowRestartResult();
        }
        return Task.CompletedTask;
    }

    private string? _finished;

    private void ShowStep(Step step, string? detail = null, bool fresh = false)
    {
        if (IsDisposed) return;
        Trace.TraceInformation("Installer step {0} -> {1}.", _step, step);
        _step = step;
        _downloadAddress.Visible = false;
        if (step == Step.Unavailable)
        {
            _inputs.Enabled = _actions.Enabled = _viewSwitch.Enabled = false;
            if (_advanced.Visible) ShowAdvanced(false);
            _quickActions.Enabled = true;
        }
        ShowRestartResult();
        var path = _presenter.Destination;
        var hub = _disk.Copies("hub").FirstOrDefault(file => SameFolder(file.Folder, path));
        bool choose = step == Step.Target;
        bool source = step == Step.Source;
        bool ready = step is Step.Review or Step.Current or Step.Incomplete;
        bool online = CanCheckOnline && _playerFound;
        bool peer = IsPeer && !source;
        bool multiple = choose && _running.Length > 1 && InstallerPreferences.OwnedDestination(_state) is null;
        var channel = (_sources.SelectedItem as OnlineChoice)?.Release?.Channel ?? _state.InstalledChannel() ?? _options.Channel;
        string installed = hub is null ? "" : $"Installed    MBXHub {BuildLabel(hub.Version)}\n";
        string check = channel is null ? "MBXHub and TrueDat" : $"MBXHub {channel} and TrueDat";

        _overview.SuspendLayout();
        _quickActions.SuspendLayout();
        bool change = (source || ready) && InstallerPreferences.OwnedDestination(_state) is null;
        bool picker = multiple || change && _running.Any(p => !SameFolder(p, path));
        SetRunningTargets(picker);
        _target.Text = picker ? "MusicBee" : path.Length == 0 ? "" :
            (_running.Any(p => SameFolder(p, path)) ? "MusicBee running    " : "Destination    ") + path;
        _target.Visible = picker || path.Length > 0;
        _changeTarget.Visible = change;
        _changeTarget.Text = picker ? "Browse…" : "Change";
        _getPlayer.Visible = _chooseFolder.Visible = choose;
        _fileDetails.Visible = ready && _summary.Rows.Count > 0;
        _editSelection.Visible = ready || step == Step.Recovery;
        _editSelection.Text = step is Step.Incomplete or Step.Recovery ? "Review settings…" : "Choose components…";
        _localFiles.Visible = online && (source || (ready || step == Step.Recovery) && (IsOnline || peer));
        _online.Visible = online && (step == Step.Review || (step is Step.Current or Step.Incomplete or Step.Recovery) && !IsOnline);
        _online.Text = IsOnline ? "Check online again" : "Check online";
        _offline.Visible = choose || source || step is Step.Current or Step.Incomplete;
        _next = null;
        void Action(string text, Func<Task> next)
        {
            _primary.Text = text;
            _next = next;
        }

        _heading.Text = step switch
        {
            Step.Finding => "Finding MusicBee…",
            Step.Target => multiple ? "Choose a running MusicBee" : "Find MusicBee",
            Step.Source => hub is null ? "Install MBXHub" : "Check for updates",
            Step.Checking => "Checking available versions…",
            Step.UpdatingInstaller => "Updating MBXDist…",
            Step.Incomplete => "Some files couldn’t be checked",
            Step.Current => "Up to date for this source",
            Step.Review => fresh ? "Review your installation" : "Review updates",
            Step.Saved => "Finish your saved update",
            Step.Applying => "Installing and verifying files…",
            Step.Verifying => "Verifying installed files…",
            Step.Finished => "Installed and verified",
            Step.Unavailable => "MBXDist couldn’t load this installation",
            _ => "The update needs attention"
        };
        switch (step)
        {
            case Step.Unavailable:
                Action("Close", () => { Close(); return Task.CompletedTask; });
                break;
            case Step.Target:
                detail = multiple ? "Select the copy you want to use." :
                    "Start MusicBee and check again, or choose the folder containing MusicBee.exe.";
                if (multiple) Action("Choose MusicBee…", OpenRunningTargetsAsync);
                else Action("Check again", FindPlayerAsync);
                break;
            case Step.Source:
                detail = installed + $"Check {check} online, or compare the files in a local package.\nYou’ll review changes before anything is installed.";
                Action("Check online", CheckOnlineAsync);
                break;
            case Step.UpdatingInstaller:
                detail = "MBXDist will restart and check MBXHub and TrueDat for updates. MusicBee will stay open.";
                break;
            case Step.Checking:
                detail = "Comparing available files with this installation. No files will change during the check.";
                break;
            case Step.Current:
            case Step.Incomplete:
            case Step.Recovery:
                if (peer && Selection is null)
                    Action("Choose a Hub…", () => { ShowAdvanced(true, settings: true); return Task.CompletedTask; });
                else if (!IsOnline && !peer && _sources.SelectedItem is string && _presenter.SourceFolder.Length == 0)
                    Action("Choose source…", BrowseSourceAsync);
                else Action(IsOnline ? "Check online again" : "Check again", RetryCheckAsync);
                break;
            case Step.Review:
                _installingFresh = fresh;
                Action(_state.PendingChannel.HasValue ? "Finish update" : fresh ? "Install" : "Update",
                    () => RunOperationAsync(Operation.Apply));
                break;
            case Step.Saved:
                var saved = _state.Replication!;
                detail = $"{saved.LiveChannel?.ToString() ?? saved.Name}    {ComponentNames(saved.WaitingFiles().Select(f => f.Id))}\n" +
                    "MBXDist will recheck the files and ask before closing MusicBee or the Shell.";
                Action("Finish update", () => RunOperationAsync(Operation.Resume));
                break;
            case Step.Finished:
                _finished = detail;
                if (_reopenRoot is not null) Action("Open MusicBee", ReopenAsync);
                else Action("Done", () => { Close(); return Task.CompletedTask; });
                break;
        }
        _description.Text = detail ?? "";
        _steps.Visible = step != Step.Unavailable;
        _steps.ShowProgress(step, step is Step.Applying or Step.Verifying or Step.Finished ? _installingFresh : fresh || hub is null);
        _primary.Visible = _next is not null;
        _quickActions.ResumeLayout();
        _overview.ResumeLayout();
        QueueOverviewFit();
    }

    private string InstalledSummary(ReplicationState intent, bool resume)
    {
        var changed = resume ? intent.WaitingFiles()
            : intent.Components.Where(file => intent.Previous.GetValueOrDefault(file.Id) != file.Sha256);
        var folders = changed.GroupBy(file => intent.FolderFor(file.Id), StringComparer.OrdinalIgnoreCase)
            .Select(group => $"{ComponentNames(group.Select(file => file.Id))}    {group.Key}").ToArray();
        return folders.Length == 0 ? "Selected files verified." : string.Join("\n", folders);
    }

    private string ComponentNames(IEnumerable<string> ids) => string.Join(", ", ids.Select(id =>
        _listing.Group(id) == "hub" ? "MBXHub + Shell" : SourceComponent.IsTrueDat(id) ?
            _listing.DisplayName("truedat") : _listing.DisplayName(id)).Distinct());

    private static string Transfer(long? bytes, string action) => bytes switch
    {
        null => $"{action} size unknown",
        0 => "No download needed",
        < 1024 * 1024 => $"{action} up to {Math.Ceiling(bytes.Value / 1024d):N0} KB",
        _ => $"{action} up to {Math.Ceiling(bytes.Value / 1048576d * 10) / 10:0.#} MB"
    };

    private void ShowComparisonStep(string source, string[] ids, string transfer, bool incomplete, bool fresh, bool locked = false)
    {
        if (!_apply.Enabled)
        {
            ShowStep(incomplete ? Step.Incomplete : Step.Current, source);
            return;
        }

        var lines = new List<string> { source };
        if (ids.Length > 0) lines.Add("Changes    " + ComponentNames(ids));
        if (_onlineReview is { DownloadPair: true, Release.HasCompanions: false })
            lines.Add("Cast and Go will be checked with the Hub download.");
        foreach (var id in ids.Select(_listing.Group).Distinct())
        {
            var folder = TargetLabel(id);
            if (!SameFolder(folder, _presenter.Destination))
                lines.Add($"{_listing.DisplayName(id)}    {folder}");
        }
        bool plugin = ids.Any(id => id is "hub" or "shell" or "cast" or "go");
        string restart = locked ? "Files in use. You’ll be asked before MusicBee or the Shell closes."
            : plugin ? "MBXDist will ask if a restart is needed." : "No MusicBee restart needed.";
        lines.Add($"{transfer}    ·    {restart}");
        ShowStep(Step.Review, string.Join("\n", lines), fresh);
    }

    private void ShowOnlineStep(OnlineChoice choice, FolderSource? package, bool incomplete)
    {
        var review = _onlineReview;
        var source = choice.Release is { } release ? $"Online    {release.Channel}    MBXHub {release.Label}" : "MBXHub unavailable online";
        if (choice.Tools is not null && _trueDat.Checked)
            source += "    ·    TrueDat " + BuildLabel(choice.Tools.Components.Single(file => file.Id == "truedat").ProductVersion);
        if (package is not null)
        {
            source += "\nPackage    " + package.Root;
            if (review is not null)
                foreach (var pick in review.Changes.Where(pick => pick.Packaged && pick.File.Id is ("hub" or "truedat")))
                    source += $"    ·    {_listing.DisplayName(pick.File.Id)} {BuildLabel(pick.File.ProductVersion)}";
        }
        var ids = new List<string>();
        // The bundle is one download even when only Cast or Go needs it. A local
        // file contributes no bytes. Missing compressed sizes propagate as unknown.
        long? bytes = review?.Download?.Size ?? 0;
        if (review is not null)
        {
            if (review.DownloadPair) ids.AddRange(["hub", "shell"]);
            foreach (var pick in review.Changes)
            {
                ids.Add(pick.File.Id);
                if (!pick.Packaged && SourceComponent.IsTrueDat(pick.File.Id))
                    bytes += review.Tools?.ZipSize(pick.File.Id);
            }
        }
        ShowComparisonStep(source, [.. ids], Transfer(bytes, "Download"), incomplete,
            ids.Contains("hub") && review?.Installed["hub"].File is null);
    }

    // One non-interactive, screen-reader-labeled progress graphic. Steps cannot
    // be clicked to skip a comparison, approval or verification.
    private sealed class Steps : Control
    {
        private string[] _labels = [];
        private int _position;

        internal Steps()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            TabStop = false;
            AccessibleRole = AccessibleRole.Graphic;
            Dock = DockStyle.Top;
            Margin = new Padding(0, 14, 0, 12);
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            Height = Font.Height * 4;
        }

        internal void ShowProgress(Step step, bool fresh)
        {
            string action = fresh ? "Install" : "Update";
            (_labels, _position) = step switch
            {
                Step.Current => (new[] { "MusicBee", "Check", "Up to date" }, 3),
                Step.Saved => (new[] { "Saved files", "Finish update", "Verify" }, 1),
                Step.Recovery or Step.Unavailable => (new[] { "Review", "Retry", "Verify" }, 0),
                Step.Verifying => (new[] { "MusicBee", "Check", "Review", action, "Verify" }, 4),
                _ => (new[] { "MusicBee", "Check", "Review", action, "Verify" }, step switch
                {
                    Step.Finding or Step.Target => 0,
                    Step.Source or Step.Checking or Step.UpdatingInstaller or Step.Incomplete => 1,
                    Step.Review => 2,
                    Step.Applying => 3,
                    _ => 5
                })
            };
            Height = Font.Height * 4;
            AccessibleName = _position == _labels.Length ? _labels[^1] + " complete" :
                $"Step {_position + 1} of {_labels.Length}. {_labels[_position]}.";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_labels.Length == 0 || Width == 0) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int unit = Width / _labels.Length, radius = Math.Max(8, Font.Height * 4 / 5), y = radius + 3;
            Color dim = SystemInformation.HighContrast ? ForeColor : Shade(Color.SlateGray, Color.LightSlateGray);
            Color accent = SystemInformation.HighContrast ? SystemColors.Highlight : Shade(Color.FromArgb(15, 74, 146), Color.LightSkyBlue);
            Color ink = SystemInformation.HighContrast ? SystemColors.HighlightText : Shade(Color.White, Color.FromArgb(14, 27, 51));
            using var line = new Pen(dim, Math.Max(2, Font.Height / 9));
            using var fill = new SolidBrush(accent);
            using var tick = new Pen(ink, line.Width) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            for (int i = 0; i < _labels.Length; i++)
            {
                int x = unit * i + unit / 2;
                bool done = i < _position, active = i == _position;
                var node = new Rectangle(x - radius, y - radius, radius * 2, radius * 2);
                line.Color = done || active ? accent : dim;
                if (i > 0) g.DrawLine(line, x - unit + radius + 5, y, x - radius - 5, y);
                if (active || done) g.FillEllipse(fill, node);
                else g.DrawEllipse(line, node);
                const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
                if (done)
                {
                    g.DrawLine(tick, x - radius / 2, y, x - radius / 8, y + radius / 3);
                    g.DrawLine(tick, x - radius / 8, y + radius / 3, x + radius / 2, y - radius / 3);
                }
                else TextRenderer.DrawText(g, (i + 1).ToString(), Font, node, active ? ink : ForeColor, center);
                TextRenderer.DrawText(g, _labels[i], Font, new Rectangle(i * unit, y + radius + 3, unit, Font.Height + 6),
                    active && !SystemInformation.HighContrast ? accent : ForeColor, center | TextFormatFlags.EndEllipsis);
            }
        }
    }
}
