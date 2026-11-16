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
        bool json = args.Any(a => string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase));
        try
        {
            var feed = new EmbeddedFeed(Assembly.GetExecutingAssembly(), AppInfo.CatalogResourceSuffix, AppInfo.ManifestResourcePrefix);
            var releases = feed.LoadReleaseIndex();
            var signature = new WindowsAuthenticodeCheck(); var policy = new PinnedThumbprintPolicy(AppInfo.PinnedThumbprints);
            var options = CliOptions.Parse(args);
            if (args.Length == 0 || options.Verb is "gui" or "ux")
            {
                // Keep the console subsystem for CLI piping and exit codes. Hide only an exclusively owned console.
                HideOwnedConsole();
                ApplicationConfiguration.Initialize();
                Application.Run(new InstallerForm(releases, new DistributionService(releases, signature, policy), options));
                return 0;
            }
            return new CliRunner(releases, signature, policy).RunAsync(options, args).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            int code = ex is VerificationException ? 30 : 1;
            if (args.Length == 0) MessageBox.Show(ex.Message, "MBXHub installer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else if (json) Console.WriteLine(JsonSerializer.Serialize(new { exitCode = code, error = ex.Message }, FeedJson.Options));
            else Console.Error.WriteLine($"error: {ex.Message}");
            return code;
        }
    }
    private static void HideOwnedConsole()
    {
        var processes = new uint[2];
        if (GetConsoleProcessList(processes, 2) == 1 && processes[0] == (uint)Environment.ProcessId)
            ShowWindow(GetConsoleWindow(), 0);
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetConsoleProcessList(uint[] processes, uint count);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
}
