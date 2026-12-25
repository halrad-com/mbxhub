namespace MBXDist.Core.Model;

public sealed class LocalState
{
    public int SchemaVersion { get; set; } = 1;
    public ReleaseChannel Channel { get; set; } = ReleaseChannel.Stable;
    // Keep an explicit subscription across later folder and peer installs.
    public ReleaseChannel? LiveChannel { get; set; }

    public ReplicationState? Replication { get; set; }
    // While files are staged, keep the previous installation independent of the reviewed changes.
    public ReplicationState? BeforePending { get; set; }
    public bool PendingSwitch { get; set; }
    public ReleaseChannel? PendingChannel { get; set; }
    public string ClientId { get; set; } = "";
    public Dictionary<string, string> TargetRoots { get; set; } = new();
    public Dictionary<string, PackageState> Packages { get; set; } = new();
    // Intent only: recovery verifies bytes against the embedded manifest again.
    public Dictionary<string, string> InProgress { get; set; } = new();

    public ReleaseChannel? InstalledChannel()
    {
        if (LiveChannel is { } chosen) return chosen;
        if (Replication is { Pending: true } staged) return staged.LiveChannel;
        // Channel defaults to Stable even on a new PC. Only a published install owns it.
        return Replication is null && Packages.ContainsKey(InstallManifest.Default.Id) ? Channel : null;
    }
}

// Locally reviewed intent. Reconstruct filenames and verify every signature again on recovery.
public sealed record ReplicationState(string? HubId, string? Folder, string Name, string Destination,
    bool Cast, bool Go, string SnapshotId, List<SourceComponent> Components,
    Dictionary<string, string?> Previous, bool Pending)
{
    public ReleaseChannel? LiveChannel { get; init; }
    // A TrueDat-only download follows no Hub channel.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LiveTrueDat { get; init; }
    public string? TrueDatProof { get; init; }
    // A comparison records the source of each file. An empty list means all
    // selected files came from the web. Null keeps the single-source rules.
    public List<string>? PackageRoles { get; init; }
    public bool FromPackage(string id) => Folder is not null && (PackageRoles?.Contains(id) ?? true);
    public bool FromOnline(string id) => PackageRoles is null ? LiveChannel is not null || LiveTrueDat : !FromPackage(id);
    public ComponentFolders Folders { get; init; } = new();
    public bool TrueDat { get; init; }
    public bool DiffyCat { get; init; }
    // The host and port the Hub answered from when this build was reviewed. Null for a folder
    // and for a record saved without one.
    public string? HubAddress { get; init; }
    // Files an earlier update installed and verified that this one leaves out. They stay recorded,
    // so a verify still checks them.
    public List<KeptFile> Kept { get; init; } = new();
    // A null list in a pending record means placement was interrupted before the progress checkpoint.
    public List<string>? Waiting { get; init; }
    public IEnumerable<SourceComponent> WaitingFiles() => Components.Where(file => Pending &&
        (Waiting?.Contains(file.Id) ?? (Previous[file.Id] != file.Sha256)));
    public string FolderFor(string id) => Folders.For(Destination, id);
}

// One file from an earlier update: the build that was verified, and the folder it is in.
public sealed record KeptFile(SourceComponent File, string Folder)
{
    // A later update can use a different source. Repair still follows the original file's rules.
    public string? SourceFolder { get; init; }
    public string? SourceHubId { get; init; }
    public string? TrueDatProof { get; init; }
    public InstallManifest? Layout { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Path => FeedValidation.UnderRoot(Folder, File.FileName);
}

// Store the receiver's choices, never a path supplied by a build or a peer.
// A null override follows the selected installation or library.
public sealed record ComponentFolders(string? Cast = null, string? Go = null, string? TrueDat = null,
    string? DiffyCat = null, string? Library = null)
{
    // Save the reviewed layout with the receiver's overrides. A pending operation must never be
    // redirected by a subsequent edit to the receiver manifest.
    public InstallManifest? Layout { get; init; }

    public static string MusicBeeRoot(string plugins)
    {
        var path = Path.TrimEndingDirectorySeparator(plugins);
        return string.Equals(Path.GetFileName(path), "Plugins", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(path) ?? path : path;
    }

    public string For(string plugins, string id)
    {
        var layout = Layout ?? InstallManifest.Default;
        string? custom = layout.Group(id) switch
        {
            "cast" => Cast,
            "go" => Go,
            "truedat" => TrueDat,
            "diffycat" => DiffyCat,
            _ => null
        };
        return custom ?? layout.DefaultFolder(plugins, Library, id);
    }

    public void Validate()
    {
        foreach (var path in new[] { Cast, Go, TrueDat, DiffyCat, Library })
            if (path is not null && (!Path.IsPathFullyQualified(path) || path.Contains('\0')))
                throw new InvalidDataException("Each component destination must be an absolute folder.");
    }
}

public sealed class PackageState
{
    public string Version { get; set; } = "";
    public string InstalledAt { get; set; } = "";
    public List<ResourceState> Resources { get; set; } = new();
}

public sealed class ResourceState
{
    public string Filename { get; set; } = "";
    public string Target { get; set; } = "";
    public string Sha256 { get; set; } = "";
}
