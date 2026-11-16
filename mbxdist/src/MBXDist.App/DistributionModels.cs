using MBXDist.Core.Model;
namespace MBXDist.App;
public sealed record InstallProgress(string Stage, string Message);
public sealed record DistributionResult(int ExitCode, object Value, string Text, ReleaseChannel Channel, bool HandedOff = false);
public sealed record InstallRequest(string PackageId, ReleaseChannel Channel, string Destination, string Config, bool SwitchChannel, string Feed = AppInfo.DefaultFeedBaseUrl);
public sealed record InstallPlan(InstallRequest Request, string? InstalledVersion, string TargetVersion, string StateFingerprint, bool HasChanges);
public sealed record InstallPreview(bool DryRun, IReadOnlyList<string> Packages, ReleaseChannel Channel);
