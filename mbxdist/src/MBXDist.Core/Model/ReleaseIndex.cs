namespace MBXDist.Core.Model;

/// <summary>Trusted metadata carried in the signed client, independent of mutable install state.</summary>
public sealed class ReleaseIndex
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<ReleaseChannel, Catalog> Channels { get; set; } = new();
    public List<Manifest> Manifests { get; set; } = new();
    public Catalog LoadCatalog(ReleaseChannel channel) => Channels.TryGetValue(channel, out var catalog)
        ? catalog : throw new InvalidDataException($"{channel} is unavailable in this client");
    public Manifest LoadManifest(string id, string version)
    {
        var matches = Manifests.Where(m => m.Id == id && m.Version == version).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException($"trusted metadata for {id} {version} is missing or ambiguous");
    }
    public void Validate()
    {
        if (SchemaVersion != 1 || Channels is null || Manifests is null || Channels.Count == 0)
            throw new InvalidDataException("invalid release index");
        foreach (var channel in Channels.Keys)
        {
            if (!Enum.IsDefined(channel)) throw new InvalidDataException("unknown channel");
            var catalog = LoadCatalog(channel);
            FeedValidation.Catalog(catalog, id => LoadManifest(id, catalog.Packages.Single(p => p.Id == id).Version));
        }
        foreach (var manifest in Manifests) { FeedValidation.Manifest(manifest); LoadManifest(manifest.Id, manifest.Version); }
    }
}
