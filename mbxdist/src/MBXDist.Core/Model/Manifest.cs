namespace MBXDist.Core.Model;

public sealed class Manifest
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string DisplayName { get; set; } = "";
    // Optional discovery hint on a receiver's loose-file manifest.
    public string? SourceFolder { get; set; }
    // On a receiver's manifest, true refuses a folder file that HALRAD signs when it does not carry that signature.
    // A resource marked authenticode false is third-party and is taken unsigned either way.
    public bool? Strict { get; set; }
    public List<Dependency> Dependencies { get; set; } = new();
    public List<ResourceEntry> Resources { get; set; } = new();
}

public sealed class Dependency
{
    public string Id { get; set; } = "";
    public string MinVersion { get; set; } = "";
}

public sealed class ResourceEntry
{
    // Only local manifest templates define these. Network offers supply bytes, never roles or paths.
    public string? Role { get; set; }
    public string? Group { get; set; }
    // How the component is listed. PartOf names the manifest itself or another role, and nests the row under it.
    public string? DisplayName { get; set; }
    public string? PartOf { get; set; }
    public string? FallbackUrl { get; set; }
    public string Filename { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public TargetRef Target { get; set; } = new();
    public bool Locked { get; set; }

    /// <summary>True (default) = the file must carry a valid Authenticode signature from the pinned cert.
    /// False = third-party binary we do not sign (ffmpeg, essentia): integrity rides on Sha256 alone,
    /// which is trustworthy because this manifest ships inside the signed client.</summary>
    public bool Authenticode { get; set; } = true;
}

public sealed class TargetRef
{
    public string Root { get; set; } = "";
    public string Path { get; set; } = "";
}
