using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.Verify;
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MBXDist.Platform.Windows.Tests")]
namespace MBXDist.App;
/// <summary>One file in a review. Signature is what the check found on the offered file, or null when the
/// file has not been read yet, as with a file another Hub will send.</summary>
public sealed record ReplicationItem(string Id, string Installed, string Offered, string Action, bool Selected,
    SignatureState? Signature = null);

public sealed class ReplicationPlan
{
    public IReadOnlyList<ReplicationItem> Items { get; }
    public bool HasChanges { get; }
    public string? Warning { get; }
    public string? Blocker { get; }
    internal string Config { get; }
    internal string Fingerprint { get; }
    internal IReplicationSource Source { get; }
    internal ReplicationState Intent { get; }
    internal ReplicationPlan(string config, string fingerprint, IReplicationSource source, ReplicationState intent,
        List<ReplicationItem> items, bool changes, string? warning, string? blocker)
    {
        Config = config;
        Fingerprint = fingerprint;
        Source = source;
        Intent = intent;
        Items = items.AsReadOnly();
        HasChanges = changes && blocker is null;
        Warning = warning;
        Blocker = blocker;
    }
}

public sealed record InstallProgress(string Stage, string Message);
public sealed record DistributionResult(int ExitCode, object Value, string Text, ReleaseChannel Channel, bool HandedOff = false);
public sealed record InstallRequest(string PackageId, ReleaseChannel Channel, string Destination, string Config, bool SwitchChannel, string Feed = AppInfo.DefaultFeedBaseUrl);
public sealed record InstallPlan(InstallRequest Request, string? InstalledVersion, string TargetVersion, string StateFingerprint, bool HasChanges);
public sealed record InstallPreview(bool DryRun, IReadOnlyList<string> Packages, ReleaseChannel Channel);
