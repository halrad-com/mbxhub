namespace MBXDist.Core.Model;

public sealed class LocalState
{
    public int SchemaVersion { get; set; } = 1;
    public ReleaseChannel Channel { get; set; } = ReleaseChannel.Stable;
    public ReplicationState? Replication { get; set; }
    public bool PendingSwitch { get; set; }
    public ReleaseChannel? PendingChannel { get; set; }
    public string ClientId { get; set; } = "";
    public Dictionary<string, string> TargetRoots { get; set; } = new();
    public Dictionary<string, PackageState> Packages { get; set; } = new();
    // Intent only: recovery verifies bytes against the embedded manifest again.
    public Dictionary<string, string> InProgress { get; set; } = new();
}

// Locally reviewed intent. Reconstruct filenames and verify every signature again on recovery.
public sealed record ReplicationState(string? HubId, string? Folder, string Name, string Destination,
    bool Cast, bool Go, string SnapshotId, List<SourceComponent> Components,
    Dictionary<string, string?> Previous, bool Pending)
{
    public ComponentFolders Folders { get; init; } = new();
    public bool TrueDat { get; init; }
    public bool DiffyCat { get; init; }
    // The host and port the Hub answered from when this build was reviewed. Null for a folder
    // and for a record saved without one.
    public string? HubAddress { get; init; }
    public string FolderFor(string id) => Folders.For(Destination, id);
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
