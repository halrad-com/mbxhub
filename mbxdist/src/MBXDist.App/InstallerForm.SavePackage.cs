using System.Diagnostics;
using System.Windows.Forms;

namespace MBXDist.App;

public sealed partial class InstallerForm
{
    private readonly Button _offlinePackage = new()
    {
        Text = $"Get offline package ({UpdateSources.Current.OfflineChannel})", AutoSize = true, Visible = false
    };

    // The site points this link to the current all-in-one archive. Let the
    // browser save it. This does not install anything or select a channel.
    private void GetOfflinePackage()
    {
        var url = UpdateSources.Current.OfflinePackage.AbsoluteUri;
        try
        {
            Trace.TraceInformation("Opening the offline package download at the user's request.");
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("Could not open the package download. {0}", ex.Message);
            InstallerDialog.Inform(this, "Get the offline package", "Open this address in your browser to save the package.",
                fields: [("Download link", url)]);
        }
    }
}
