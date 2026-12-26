using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    private readonly Panel _pages = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly Panel _copyLocations = new() { Dock = DockStyle.Top, Visible = false };
    private readonly ComboBox _runningTarget = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Running MusicBee installation", Width = 436
    };
    private readonly TextBox _downloadAddress = new()
    {
        AccessibleName = "Download address", ReadOnly = true, Visible = false, Dock = DockStyle.Top
    };
    private TaskCompletionSource<string?>? _decision;

    // The current review stays alive behind this page. Only its own buttons can
    // complete the decision. Never run a second message loop or replace a plan.
    private async Task<string?> ChooseInlineAsync(string heading, string message, string defaultChoice,
        string[] choices, (string Label, string Value)[]? fields = null, string? warning = null, Control? details = null)
    {
        if (_decision is not null || IsDisposed || Disposing) return null;
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var page = new InstallerPrompt(Font, heading, message, details, defaultChoice, choices, fields, warning,
            value => answer.TrySetResult(value));
        var body = _pages.Parent!;
        var footer = _actions.Parent!;
        var focus = ActiveControl;
        var previousDefault = AcceptButton;
        bool switchEnabled = _viewSwitch.Enabled;
        _decision = answer;
        try
        {
            Trace.TraceInformation("Showing installer choice. {0}", heading);
            _viewSwitch.Enabled = _pages.Visible = footer.Visible = false;
            body.Controls.Add(page);
            body.Controls.SetChildIndex(page, 0);
            if (details is not null)
            {
                void FitReview()
                {
                    int room = Math.Max(page.Height / 3, page.Height - page.Actions.Height - Font.Height * 6);
                    page.Intro.Height = Math.Min(page.Copy.GetPreferredSize(new Size(page.Width, 0)).Height, room);
                }
                page.SizeChanged += (_, _) => FitReview();
                FitReview();
            }
            AcceptButton = page.DefaultButton;
            page.DefaultButton?.Focus();
            return await answer.Task;
        }
        finally
        {
            _decision = null;
            if (!IsDisposed && !Disposing)
            {
                AcceptButton = previousDefault;
                body.Controls.Remove(page);
                _viewSwitch.Enabled = switchEnabled;
                _pages.Visible = footer.Visible = true;
                if (focus?.CanFocus == true) focus.Focus();
            }
        }
    }

    private async Task<bool> ConfirmInlineAsync(string heading, string message, string action,
        string cancel = "Cancel", (string Label, string Value)[]? fields = null,
        string? warning = null, Control? details = null)
        => await ChooseInlineAsync(heading, message, cancel, [action, cancel], fields, warning, details) == action;

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape || _decision is null) return base.ProcessCmdKey(ref msg, keyData);
        _decision.TrySetResult(null);
        return true;
    }

    private void SetRunningTargets(bool show)
    {
        _runningTarget.Visible = show;
        if (!show) return;
        _runningTarget.BeginUpdate();
        try
        {
            _runningTarget.Items.Clear();
            if (_folder.SelectedIndex < 0) _runningTarget.Items.Add("Select a running copy of MusicBee…");
            foreach (DestinationChoice item in _folder.Items) _runningTarget.Items.Add(item);
            _runningTarget.SelectedIndex = Math.Max(0, _folder.SelectedIndex);
            _runningTarget.DropDownWidth = Math.Max(_runningTarget.Width, _folder.DropDownWidth);
        }
        finally { _runningTarget.EndUpdate(); }
    }

    private Task OpenRunningTargetsAsync()
    {
        _runningTarget.Focus();
        _runningTarget.DroppedDown = true;
        return Task.CompletedTask;
    }

    private void ShowDownloadAddress(string link)
    {
        _status.Text = "Couldn’t open the browser. Copy this address into your browser.";
        _downloadAddress.Text = link;
        _downloadAddress.Visible = true;
        _downloadAddress.Focus();
        _downloadAddress.SelectAll();
    }
}
