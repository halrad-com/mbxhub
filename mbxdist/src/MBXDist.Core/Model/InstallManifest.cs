using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MBXDist.Core.Model;

// A receiver owns the layout. Complete the template with measured sizes, digests and versions
// before handing a manifest to the same validator and installer as a published release.
public sealed class InstallManifest
{
    private static readonly JsonSerializerOptions Options = new(FeedJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public static InstallManifest Default { get; } = BuiltIn();

    [JsonInclude] internal Manifest Template { get; }
    private readonly InstallManifest? _builtIn;
    private readonly Dictionary<string, ResourceEntry> _byRole = new(StringComparer.Ordinal);
    [JsonIgnore] public IReadOnlyList<string> Roles { get; }
    [JsonIgnore] public IReadOnlyList<string> PeerRoles { get; }
    [JsonIgnore] public IReadOnlyList<string> Helpers { get; }
    [JsonIgnore] public string SourceFolder => Template.SourceFolder!;

    private static InstallManifest BuiltIn()
    {
        using var stream = typeof(InstallManifest).Assembly.GetManifestResourceStream("MBXDist.Core.mbxhub.manifest.json")
            ?? throw new InvalidDataException("Embedded MBXHub manifest is missing.");
        var template = JsonSerializer.Deserialize<Manifest>(stream, Options)
            ?? throw new InvalidDataException("Embedded MBXHub manifest is empty.");
        return new InstallManifest(template, null);
    }

    public static InstallManifest Load(string config)
    {
        var path = Path.GetFullPath(config) + ".manifest.json";
        if (!File.Exists(path)) return Default;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 64 * 1024) throw new InvalidDataException("Manifest exceeds 64 KiB.");
            var manifest = JsonSerializer.Deserialize<Manifest>(stream, Options)
                ?? throw new InvalidDataException("Empty manifest.");
            var layout = new InstallManifest(manifest);
            Trace.TraceInformation("Loaded receiver manifest {0}.", path);
            return layout;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Check {path}. {ex.Message}", ex);
        }
    }

    // Recovery reconstructs the reviewed layout from the journal without opening the live override.
    [JsonConstructor]
    internal InstallManifest(Manifest template) : this(template, Default) { }

    private InstallManifest(Manifest template, InstallManifest? trusted)
    {
        if (template is null || template.Resources is not { Count: > 0 } || template.Dependencies is not { Count: 0 }
            || template.Version != "" || string.IsNullOrWhiteSpace(template.SourceFolder)
            || trusted is not null && (template.Id != trusted.Template.Id || template.Resources.Count != trusted.Roles.Count))
            throw new InvalidDataException("Expected an unversioned MBXHub layout with all component roles.");
        Template = template;
        _builtIn = trusted;
        FeedValidation.Name(SourceFolder);
        FeedValidation.RelativePath(SourceFolder);
        var groups = new Dictionary<string, string>();
        foreach (var file in template.Resources)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Role) || string.IsNullOrWhiteSpace(file.Group)
                || file.Target is null || file.Target.Root is not ("musicbee-plugins" or "musicbee-library")
                || file.Size != 0 || file.Sha256 != "" || !_byRole.TryAdd(file.Role, file))
                throw new InvalidDataException("Invalid or duplicate component in the receiver manifest.");
            if (trusted is not null)
            {
                var expected = trusted.Resource(file.Role);
                if (file.Filename != expected.Filename || file.Group != expected.Group || file.Target.Root != expected.Target.Root
                    || file.Authenticode != expected.Authenticode || file.Locked != expected.Locked
                    || file.Group == "hub" && (file.Target.Path != expected.Target.Path || file.Url != expected.Url)
                    || file.Role != "diffycat" && file.FallbackUrl is not null)
                    throw new InvalidDataException($"The manifest cannot redefine the identity or policy of {file.Role}.");
            }
            CheckName(file.Url, file.Filename);
            if (file.FallbackUrl is not null) CheckName(file.FallbackUrl, file.Filename);
            CheckName(file.Target.Path, file.Filename);
            var directory = DirectoryPart(file.Target.Path);
            if (groups.TryGetValue(file.Group, out var existing) && !string.Equals(existing, directory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Files in {file.Group} must be installed together.");
            groups[file.Group] = directory;
        }
        if (_byRole.Keys.Any(id => PartOf(id) is { } parent && parent != template.Id
            && (!_byRole.ContainsKey(parent) || PartOf(parent) is not null)))
            throw new InvalidDataException("A component can only be part of this package or of a top-level component.");
        Roles = Array.AsReadOnly(_byRole.Keys.ToArray());
        PeerRoles = Array.AsReadOnly(Roles.Where(IsPlugin).ToArray());
        Helpers = Array.AsReadOnly(Roles.Where(id => Group(id) == "truedat" && id != "truedat").ToArray());
    }

    private static void CheckName(string path, string filename)
    {
        FeedValidation.RelativePath(path);
        if (path.Replace('\\', '/').Split('/').Last() != filename)
            throw new InvalidDataException($"A component path must end with {filename}.");
    }

    private static string DirectoryPart(string path) =>
        Path.GetDirectoryName(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)) ?? "";

    internal ResourceEntry Resource(string id) => _byRole.TryGetValue(id, out var resource)
        ? resource : throw new InvalidDataException($"Unknown component role '{id}'.");

    public bool SameLayout(InstallManifest other) => ReferenceEquals(this, other) ||
        SourceFolder == other.SourceFolder && Strict == other.Strict && Roles.All(id =>
        {
            var left = Resource(id);
            var right = other.Resource(id);
            return left.Url == right.Url && left.FallbackUrl == right.FallbackUrl && left.Target.Path == right.Target.Path;
        });

    public string Group(string id) => Resource(id).Group!;
    [JsonIgnore] public string Id => Template.Id;
    [JsonIgnore] public bool Strict => Template.Strict == true;
    public bool IsSigned(string id) => Resource(id).Authenticode;
    public string? PartOf(string id) => id == Template.Id ? null : Listing(id).PartOf;
    public string DisplayName(string id) => id == Template.Id ? Template.DisplayName : Listing(id).DisplayName ?? id;
    // An entry without a displayName keeps the built-in name and place.
    private ResourceEntry Listing(string id) => Resource(id).DisplayName is null && _builtIn is not null
        ? _builtIn.Resource(id) : Resource(id);
    internal bool IsPlugin(string id) => Resource(id).Target.Root == "musicbee-plugins";

    public string DefaultFolder(string plugins, string? library, string id)
    {
        var root = IsPlugin(id) ? plugins : library ?? Path.Combine(ComponentFolders.MusicBeeRoot(plugins), "Library");
        return Path.Combine(root, DirectoryPart(Resource(id).Target.Path));
    }

    public Manifest Bind(IReadOnlyList<SourceComponent> selected)
    {
        var manifest = new Manifest
        {
            Id = Template.Id, DisplayName = Template.DisplayName,
            Version = (selected.FirstOrDefault(c => c.Id == "hub") ?? selected[0]).Version
        };
        foreach (var component in selected)
        {
            var file = Resource(component.Id);
            manifest.Resources.Add(new ResourceEntry
            {
                Role = component.Id, Group = file.Group, Filename = file.Filename, Url = file.Url,
                Size = component.Size, Sha256 = component.Sha256, Locked = file.Locked, Authenticode = file.Authenticode,
                // Directory choices have already been resolved by the receiver. Each group has one root.
                Target = new TargetRef { Root = file.Group!, Path = file.Filename }
            });
        }
        return manifest;
    }
}
