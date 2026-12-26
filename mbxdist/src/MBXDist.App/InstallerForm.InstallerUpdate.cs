using System.Diagnostics;
using System.Windows.Forms;
using MBXDist.Core.Orchestration;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    private string? _installerUpdateNote;
    // Keep the offer in the main window. Only the process that continues will query the products.
    private async Task<bool> OfferInstallerUpdateAsync(string latest, CancellationToken token)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var version = Note("Installer update");
        version.Text = $"MBXDist {AppInfo.Version}    →    {latest} available";
        version.Anchor = AnchorStyles.Left;
        var update = new Button { Text = "Update and restart MBXDist", AutoSize = true };
        var later = Link("Later");
        update.Click += (_, _) => decision.TrySetResult(true);
        later.LinkClicked += (_, _) => decision.TrySetResult(false);
        using var banner = Line(version, update, later);
        banner.Dock = DockStyle.Top;
        _progress.Visible = false;
        _heading.Text = "An MBXDist update is available";
        _description.Text = "After restarting, MBXDist will check MBXHub and TrueDat for updates.";
        _status.Text = "Choose Later to check for product updates with the current version of MBXDist.";
        _pages.Controls.Add(banner);
        bool accepted = await decision.Task.WaitAsync(token);
        Trace.TraceInformation("MBXDist {0} update {1}.", latest, accepted ? "accepted" : "deferred");
        return accepted;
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

    private async Task<bool> InstallOfferedVersionAsync(string latest)
    {
        if (!CanCheckOnline || !_presenter.TryBeginOperation()) return false;
        try
        {
            _progress.Visible = true;
            ShowStep(Step.UpdatingInstaller);
            _status.Text = $"Downloading and verifying MBXDist {latest}…";
            await Task.Run(() => _service.UpdateInstallerAsync(_options, latest, CancellationToken.None));
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("MBXDist update failed. {0}", ex.Message);
            _installerUpdateNote = $"Could not update MBXDist. Continuing with {AppInfo.Version}.";
            return false;
        }
        finally { _presenter.EndApply(); }
    }
}
