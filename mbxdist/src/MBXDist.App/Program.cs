using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;
using MBXDist.Core.Embedded;
using MBXDist.Core.Model;
using MBXDist.Core.Verify;
using MBXDist.Platform.Windows;
namespace MBXDist.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // A GUI apphost displays the Desktop Runtime prompt before managed startup.
        // Keep redirected handles intact for CLI callers and packaging scripts.
        if (args.Length > 0 && !args[0].Equals("gui", StringComparison.OrdinalIgnoreCase)
            && GetStdHandle(-11) == IntPtr.Zero && GetStdHandle(-12) == IntPtr.Zero)
            AttachConsole(uint.MaxValue);
        bool json = args.Any(a => string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase));
        try
        {
            var feed = new EmbeddedFeed(Assembly.GetExecutingAssembly(), AppInfo.CatalogResourceSuffix, AppInfo.ManifestResourcePrefix);
            // Standalone internal builds deliberately omit the public channel index.
            ReleaseIndex releases;
            try { releases = feed.LoadReleaseIndex(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Trace.TraceWarning("Published channels disabled: {0}", ex.Message);
                releases = new ReleaseIndex();
            }
            var signature = new WindowsAuthenticodeCheck(); var policy = new PinnedThumbprintPolicy(AppInfo.PinnedThumbprints);
            var options = CliOptions.Parse(args);
            if (options.Ppe) UpdateSources.EnablePpe();
            if (args.Length == 0 || options.Verb is "gui" or "ux")
            {
                ApplicationConfiguration.Initialize();
                Application.SetColorMode(SystemColorMode.System); // Follow the Windows light or dark app theme.
                Application.Run(new InstallerForm(releases, new DistributionService(releases, signature, policy), options));
                return 0;
            }
            return new CliRunner(releases, signature, policy).RunAsync(options, args).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            int code = ex is VerificationException ? 30 : 1;
            if (!json && (args.Length == 0 || args[0].Equals("gui", StringComparison.OrdinalIgnoreCase)
                || args.Length == 1 && args[0].Equals("--ppe", StringComparison.OrdinalIgnoreCase)))
                InstallerDialog.Inform(null, "MBXDist couldn’t start", ex.Message);
            else if (json) Console.WriteLine(JsonSerializer.Serialize(new { exitCode = code, error = ex.Message }, FeedJson.Options));
            else Console.Error.WriteLine($"error: {ex.Message}");
            return code;
        }
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int id);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool AttachConsole(uint processId);
}
