using System.Diagnostics;
using System.Windows.Forms;
using MBXDist.Core.Orchestration;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    private string? _installerUpdateNote;
    private readonly FlowLayoutPanel _installerBanner = new() { AutoSize = true, Dock = DockStyle.Top, Visible = false };
    private readonly Label _installerVersion = Note("Installer update");

    private void AddInstallerOffer()
    {
        var update = new Button { Text = "Update and restart MBXDist", AutoSize = true };
        var later = Link("Later");
        _installerVersion.Anchor = AnchorStyles.Left;
        _installerBanner.Controls.AddRange([_installerVersion, update, later]);
        update.Click += async (_, _) => await InstallOfferedVersionAsync();
        later.LinkClicked += (_, _) =>
        {
            if (_sources.SelectedItem is OnlineChoice choice) choice.InstallerVersion = null;
            _installerBanner.Visible = false;
            Trace.TraceInformation("Installer update deferred.");
        };
    }

    // A marker is an offer for this comparison, never permission to restart.
    private void ShowInstallerOffer(Step step)
    {
        if (step is (Step.Review or Step.Current or Step.Incomplete or Step.Finished or Step.Recovery) &&
            CanCheckOnline && !_presenter.Busy && _sources.SelectedItem is OnlineChoice { InstallerVersion: { } latest })
        {
            _installerVersion.Text = $"MBXDist {AppInfo.Version}    →    {latest} available";
            _installerBanner.Visible = true;
        }
        else _installerBanner.Visible = false;
    }

    private async Task<(string? Version, string? Note)> CheckInstallerOfferAsync(CancellationToken token)
    {
        if (_options.NoSelfUpdate || _options.DryRun) return default;
        try
        {
            var check = await _service.CheckInstallerUpdateAsync(_options.InstallerFeed, token);
            token.ThrowIfCancellationRequested();
            if (check is null) return default;
            if (check.Status == SelfUpdateStatus.Available) return (check.LatestVersion, null);
            if (check.Status != SelfUpdateStatus.CheckFailed) return default;
            Trace.TraceWarning("MBXDist update check failed. {0}", check.Error);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { Trace.TraceWarning("MBXDist update check failed. {0}", ex.Message); }
        return (null, "Could not check for an MBXDist update.");
    }

    private async Task InstallOfferedVersionAsync()
    {
        if (!_installerBanner.Visible || !_actions.Enabled || !CanCheckOnline ||
            _sources.SelectedItem is not OnlineChoice { InstallerVersion: { } latest } ||
            !_presenter.TryBeginOperation()) return;

        CancelScan();
        CancelReview();
        _actions.Enabled = _inputs.Enabled = false;
        _progress.Visible = true;
        ShowStep(Step.UpdatingInstaller);
        _status.Text = $"Downloading and verifying MBXDist {latest}…";
        bool handedOff = false;
        try
        {
            // The online check has finished. Its cancellation token belongs to the old review.
            await Task.Run(() => _service.UpdateInstallerAsync(_options, latest, CancellationToken.None));
            handedOff = true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("MBXDist update failed. {0}", ex.Message);
            _installerUpdateNote = $"Could not update MBXDist. Continuing with {AppInfo.Version}.";
        }
        finally
        {
            _presenter.EndApply();
            _progress.Visible = false;
        }
        if (handedOff) { Close(); return; }

        // Rebuild the approval from the same offers. No second online check.
        _inputs.Enabled = _actions.Enabled = true;
        await ReviewAsync();
    }
}
