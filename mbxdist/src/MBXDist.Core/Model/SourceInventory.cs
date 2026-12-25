using System.Text.Json.Serialization;
using MBXDist.Core.Versioning;

namespace MBXDist.Core.Model;

/// <summary>Offered bytes only. Install paths, signature policy and accepted roles are defined here on the receiver.</summary>
public sealed record SourceComponent(string Id, string Version, string ProductVersion, long Size, string Sha256)
{
    public const long MaxBytes = 256L * 1024 * 1024;

    public static IReadOnlyList<string> Ids => InstallManifest.Default.PeerRoles;
    public static IReadOnlyList<string> HelperIds => InstallManifest.Default.Helpers;
    public static bool IsTrueDat(string id) => id == "truedat" || HelperIds.Contains(id);
    public static IReadOnlyList<string> FolderIds => InstallManifest.Default.Roles;

    [JsonIgnore]
    public string FileName => FileNameFor(Id);

    public static string FileNameFor(string id) => InstallManifest.Default.Resource(id).Filename;

    // Some third-party helpers have no PE version resource. Keep a recognizable
    // build label in the review without treating hash order as version order.
    public static string ProductVersionFor(string id, string? stamp, string sha256) =>
        HelperIds.Contains(id) && string.IsNullOrWhiteSpace(stamp)
            ? $"0.0.0.0+sha256-{sha256[..12]}" : stamp ?? "";
}

public sealed record SourceInventory(string HubId, string Name, string SnapshotId, IReadOnlyList<SourceComponent> Components)
{
    [JsonRequired]
    public int SchemaVersion { get; init; } = 1;

    private static bool IsDigest(string? text) =>
        text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower) && text.Any(c => c != '0');

    internal static bool IsLabel(string? value, int max = 256) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);

    public void Validate() => ValidateAgainst(SourceComponent.Ids);
    public void ValidateFolder() => ValidateAgainst(SourceComponent.FolderIds);

    // The online Hub always includes its Shell. TrueDat may supply just the
    // program or an individual missing helper, without extending peer roles.
    public void ValidateLive(bool hub, bool trueDat)
    {
        ValidateParts(folder: trueDat);
        var plugins = Components.Where(c => !SourceComponent.IsTrueDat(c.Id)).ToArray();
        if (Components.Count == 0 || hub != (plugins.Length > 0) || trueDat != (plugins.Length < Components.Count))
            throw new InvalidDataException("The downloaded files do not match the selected packages.");
        if (hub) (this with { Components = plugins }).Validate();
    }

    // Only the files selected in the comparison are in this snapshot. The
    // Hub pair stays together, but Cast, Go and each tool can update alone.
    public void ValidateComparison(IReadOnlyList<string> packageRoles, bool requirePair = true)
    {
        ValidateParts(folder: true);
        if (Components.Count == 0 || packageRoles.Count > Components.Count
            || packageRoles.Distinct().Count() != packageRoles.Count
            || packageRoles.Any(id => !Components.Any(c => c.Id == id))
            || Components.Any(c => !packageRoles.Contains(c.Id)
                && !SourceComponent.Ids.Contains(c.Id) && !SourceComponent.IsTrueDat(c.Id)))
            throw new InvalidDataException("Invalid file source in the selected update.");
        if (requirePair && Components.Any(c => c.Id is "hub" or "shell"))
            (this with { Components = Components.Where(c => c.Id is "hub" or "shell").ToArray() }).Validate();
    }

    /// <summary>Check each file on its own. Any subset is valid, including Hub without Shell.</summary>
    public void ValidateParts(bool folder) => ValidateAgainst(folder ? SourceComponent.FolderIds : SourceComponent.Ids, parts: true);

    private void ValidateAgainst(IReadOnlyList<string> allowed, bool parts = false)
    {
        if (SchemaVersion != 1 || !IsLabel(HubId) || !IsLabel(Name, 32767) || !IsDigest(SnapshotId)
            || Components is null || Components.Count < (parts ? 0 : 2) || Components.Count > allowed.Count)
            throw new InvalidDataException("Invalid distribution inventory.");

        var records = new Dictionary<string, SourceComponent>(StringComparer.Ordinal);
        foreach (var record in Components)
        {
            if (record is null || !allowed.Contains(record.Id) || !records.TryAdd(record.Id, record)
                || !IsLabel(record.Version, 64) || !IsLabel(record.ProductVersion, 512)
                || record.Size is <= 0 or > SourceComponent.MaxBytes || !IsDigest(record.Sha256))
                throw new InvalidDataException("Malformed or duplicate distribution component.");
            try { PackageVersion.Parse(record.Version); }
            catch (FormatException ex) { throw new InvalidDataException("Invalid component version.", ex); }
        }

        if (parts) return;
        if (!records.TryGetValue("hub", out var hub) || !records.TryGetValue("shell", out var shell)
            || hub.Version != shell.Version || hub.ProductVersion != shell.ProductVersion)
            throw new InvalidDataException("The source must provide a matching MBXHub plugin and Shell.");
        if (SourceComponent.HelperIds.Any(id => records.ContainsKey(id) != records.ContainsKey("truedat")))
            throw new InvalidDataException("TrueDat requires Essentia, FFmpeg, FFprobe and fpcalc together.");
    }

    internal static SourceComponent Require(SourceInventory? inventory, string id, string snapshotId)
    {
        if (inventory is null || inventory.SnapshotId != snapshotId)
            throw new InvalidDataException("Source changed. Review the current inventory again.");
        return inventory.Components.SingleOrDefault(c => c.Id == id)
            ?? throw new InvalidDataException("Component is not included in this inventory.");
    }
}
