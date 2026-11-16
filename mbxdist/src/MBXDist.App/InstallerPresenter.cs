using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MBXDist.Core.Model;
using MBXDist.Core.Versioning;
namespace MBXDist.App;

public sealed class InstallerPresenter
{
    public string Destination { get; private set; } = "";
    public void SelectFolder(string? folder) { if (folder is not null) Destination = folder; }
    public static string ActionLabel(string? installed, string target, ReleaseChannel channel)
        => $"{(installed is not null && PackageVersion.Parse(installed).CompareTo(PackageVersion.Parse(target)) < 0 ? "Update to" : "Install")} {channel} v{target}";
    public static string? ValidateDestination(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return "Choose an existing installation folder.";
            FeedValidation.UnderRoot(path, "mb_MBXHub.dll");
            // Request directory add-file access without creating a probe or installation file.
            using var handle = CreateFile(path, 2, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid) return "This folder is not writable. Choose a folder you can write to.";
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
