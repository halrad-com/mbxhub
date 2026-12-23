using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MBXDist.Core.Diff;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.Versioning;
using System.Globalization;
namespace MBXDist.App;

public sealed class InstallerPresenter
{
    public const string Peer = "Peer (Local network)";
    public const string Internal = "Internal (Folder)";

    public static object? InitialSource(ReleaseIndex releases, LocalState state, ReleaseChannel? requested)
    {
        if (requested is null && state.Replication is { } saved)
            return saved.Folder is null ? Peer : Internal;
        var channel = requested ?? state.PendingChannel ?? state.Channel;
        if (releases.Channels.ContainsKey(channel)) return channel;
        return requested is null && releases.Channels.Count == 0 ? Internal : null;
    }

    public static DiscoveredHub? PreferredHub(IEnumerable<DiscoveredHub> hubs, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var matches = hubs.Where(h => string.Equals(h.HubId, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 && !matches[0].Conflict ? matches[0] : null;
    }

    public static bool VisibleHub(DiscoveredHub hub, bool sharingOnly) => !sharingOnly || hub.Advertised;

    public static string PeerStatus(DiscoveredHub hub, bool inventoryValidated)
        => hub.Advertised && inventoryValidated ? "Available" : hub.Status;

    public static (string Column, string Details) TrueDat(DiscoveredHub hub, DateTimeOffset now)
    {
        if (hub.Scan is not { } data) return (hub.ScanStatus, hub.ScanStatus);
        if (!data.Ready) return (data.Freshness == "Scanning" ? "Scanning" : "Not ready", "No published data yet");
        static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        var source = data.Source switch { "store" => "Store", "catalog" => "Catalog", _ => "Source unknown" };
        var scanned = data.ScannedTracks is long n ? Count(n) : "Unknown";
        var total = data.TotalTracks is long m ? Count(m) : "unknown";
        var column = data.ScannedTracks is null ? "Count unknown" : $"{scanned} scanned";
        var details = $"{source} · {scanned} of {total} tracks scanned · {data.Freshness}";
        if (data.ScanKind == "scan-list") details += " · partial scan";
        if (data.ScanFinishedUtc is not { } finish)
            return ($"{column} · {data.Freshness}", $"{details} · Scan time unknown");

        var elapsed = now - finish;
        var age = elapsed.TotalDays >= 1 ? $"{elapsed.Days} day{(elapsed.Days == 1 ? "" : "s")} ago"
            : elapsed.TotalHours >= 1 ? $"{elapsed.Hours} hr ago"
            : elapsed.TotalMinutes >= 1 ? $"{elapsed.Minutes} min ago" : "just now";
        var summary = elapsed < TimeSpan.Zero || data.Freshness != "Current" ? data.Freshness : age;
        if (elapsed >= TimeSpan.Zero) details += $" · {age}";
        var local = finish.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        return ($"{column} · {summary}", $"{details} · {local}");
    }

    // Review numbers belong to this window. A result from an old source can never arm Apply.
    private int _revision;
    private bool _canApply;
    public bool Busy { get; private set; }

    public int BeginReview() { _canApply = false; return ++_revision; }
    public bool CurrentReview(int revision) => !Busy && revision == _revision;
    public bool AcceptReview(int revision, bool hasChanges, string? blocker = null)
    {
        if (!CurrentReview(revision)) return false;
        return _canApply = hasChanges && blocker is null;
    }

    public bool TryBeginApply(bool resumePending = false)
        => (_canApply || resumePending) && TryBeginOperation();

    public bool TryBeginOperation()
    {
        if (Busy) return false;
        BeginReview();
        Busy = true;
        return true;
    }

    public void EndApply() => Busy = false;

    public string SourceFolder { get; private set; } = "";
    public void SelectSourceFolder(string? folder) { if (folder is not null) SourceFolder = folder; }
    public string Destination { get; private set; } = "";
    public void SelectFolder(string? folder) { if (folder is not null) Destination = folder; }
    // A second window can switch sources between opening this window and refreshing its offer.
    internal static bool CanUpdateDirectly(ReplicationPlan plan, LocalState state) =>
        InstallerPreferences.StateKey(state) == plan.Fingerprint && IsRoutineUpdate(plan, state.Replication);

    // The folder comparison has verified both files. A first update of an existing installation
    // needs no extra prompt when every replacement is strictly newer and no target is moving.
    internal static bool CanApplyFromSummary(ReplicationPlan plan, LocalState state)
    {
        if (CanUpdateDirectly(plan, state)) return true;
        if (plan.Source is not FolderSource || !plan.HasChanges || plan.Blocker is not null
            || state.Replication?.Pending == true || state.Packages.Count != 0 && state.Replication is null
            || InstallerPreferences.StateKey(state) != plan.Fingerprint) return false;
        var next = plan.Intent;
        if (state.Replication is { } saved &&
            (!string.Equals(saved.Folder, next.Folder, StringComparison.OrdinalIgnoreCase)
            || next.Components.Any(file => !string.Equals(saved.FolderFor(file.Id), next.FolderFor(file.Id),
                StringComparison.OrdinalIgnoreCase)))) return false;
        var selected = plan.Items.Where(item => item.Selected);
        return selected.Any(item => item.Action.StartsWith("Update", StringComparison.Ordinal))
            && selected.All(item => item.Action is "Update" or "Update (locked)" or "Up to date");
    }

    internal static string ComponentName(string id) => id switch
    {
        "hub" => "MBXHub", "shell" => "MBXHub Shell", "cast" => "MBXCast", "go" => "MBXGo",
        "truedat" => "TrueDat", "diffycat" => "DiffyCat", _ => id
    };

    internal static string ResultFor(IEnumerable<ReplicationItem> group)
    {
        var actions = group.Select(item => item.Action).ToArray();
        if (actions.Any(action => action.Contains("(locked)", StringComparison.Ordinal))) return "Update available · Restart needed";
        if (actions.Contains("Conflicting build")) return "Conflicting builds";
        if (actions.Contains("Downgrade")) return "Installed version is newer";
        if (actions.Contains("Replace")) return "Cannot confirm a newer build";
        if (actions.Contains("Update")) return "Update available";
        if (actions.Contains("Install")) return "Ready to install";
        return actions.Length > 0 && actions.All(a => a == "Up to date") ? "Up to date" : "Could not compare";
    }

    internal static bool IsRoutineUpdate(ReplicationPlan plan, ReplicationState? saved)
    {
        var next = plan.Intent;
        if (saved is null || saved.Pending || !plan.HasChanges || plan.Blocker is not null || plan.Warning is not null
            || plan.Source is PeerSource { Hub.Conflict: true } || saved.HubId != next.HubId
            || !string.Equals(saved.Folder, next.Folder, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(saved.Destination, next.Destination, StringComparison.OrdinalIgnoreCase)
            || saved.TrueDat != next.TrueDat || saved.DiffyCat != next.DiffyCat
            || saved.Cast != next.Cast || saved.Go != next.Go || saved.Components.Count != next.Components.Count)
            return false;

        bool newer = false;
        foreach (var file in next.Components)
        {
            var installed = saved.Components.SingleOrDefault(c => c.Id == file.Id);
            if (installed is null || next.Previous.GetValueOrDefault(file.Id) != installed.Sha256
                || !string.Equals(saved.FolderFor(file.Id), next.FolderFor(file.Id), StringComparison.OrdinalIgnoreCase)) return false;
            var change = BuildComparison.Compare(installed, file);
            if (change == BuildChange.Newer) newer = true;
            else if (change != BuildChange.Identical) return false;
        }
        return newer;
    }

    public static string PublishedSwitchNotice(ReplicationState local, InstallPlan plan)
    {
        var current = local.Components.FirstOrDefault(c => c.Id == "hub")?.ProductVersion ?? plan.InstalledVersion ?? "unknown";
        return $"Switch from {local.Name} ({current}) to {plan.Request.Channel} v{plan.TargetVersion} in {plan.Request.Destination}?"
            + "\n\nThis replaces the local source preference. The published build may be a downgrade.";
    }

    public static string ActionLabel(string? installed, string target, ReleaseChannel channel)
        => $"{(installed is not null && PackageVersion.Parse(installed).CompareTo(PackageVersion.Parse(target)) < 0 ? "Update to" : "Install")} {channel} v{target}";
    public static string? ValidateDestination(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return "Choose the MusicBee folder or its Plugins folder to install into.";
            if (File.Exists(Path.Combine(path, "MusicBee.exe")))
                return "Choose a MusicBee installation with an existing Plugins folder.";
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
