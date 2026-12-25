using System.Diagnostics;
using System.Windows.Forms;
using MBXDist.Core.Orchestration;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    private string? _installerUpdateNote;

    // Called only after the user has chosen to check online.
    private async Task<bool> OfferInstallerUpdateAsync(CancellationToken token)
    {
        _installerUpdateNote = null;
        if (_options.NoSelfUpdate || _options.DryRun) return false;

        bool accepted = false;
        try
        {
            _status.Text = "Checking for an MBXDist update…";
            var check = await _service.CheckInstallerUpdateAsync(_options.InstallerFeed, token);
            token.ThrowIfCancellationRequested();
            if (check is null || IsDisposed) return false;
            if (check.Status == SelfUpdateStatus.CheckFailed)
            {
                Trace.TraceWarning("MBXDist update check failed. {0}", check.Error);
                _installerUpdateNote = "Could not check for an MBXDist update.";
                return false;
            }
            if (check.Status != SelfUpdateStatus.Available || check.LatestVersion is not { } latest)
                return false;

            var update = new TaskDialogButton("Update MBXDist");
            var offline = new TaskDialogButton($"Get offline package ({UpdateSources.Current.OfflineChannel})");
            var keep = new TaskDialogButton("Continue");
            var answer = TaskDialog.ShowDialog(this, new TaskDialogPage
            {
                Caption = Text,
                Heading = $"Update MBXDist from {AppInfo.Version} to {latest}?",
                Text = "Updating restarts only the installer. It will then check for MBXHub and TrueDat updates. " +
                    "Choose Continue to check with this version instead.",
                Buttons = { update, offline, keep },
                DefaultButton = keep,
                AllowCancel = true
            });
            if (answer != update)
            {
                if (answer == offline) GetOfflinePackage();
                Trace.TraceInformation("Continuing without the MBXDist {0} update.", latest);
                return false;
            }

            // The ordinary busy guard also keeps the window open during replacement.
            if (!_presenter.TryBeginOperation()) return false;
            accepted = true;
            _status.Text = $"Downloading and verifying MBXDist {latest}…";
            await Task.Run(() => _service.UpdateInstallerAsync(_options, latest, token), token);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Trace.TraceWarning("MBXDist update failed. {0}", ex.Message);
            _installerUpdateNote = accepted
                ? $"Could not update MBXDist. Continuing with {AppInfo.Version}."
                : "Could not check for an MBXDist update.";
            return false;
        }
        finally
        {
            if (accepted) _presenter.EndApply();
        }
    }
}
