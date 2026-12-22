using System.Text.Json.Serialization;
using MBXDist.Core.Versioning;

namespace MBXDist.Core.Model;

/// <summary>Offered bytes only. Install paths, signature policy and accepted roles are defined here on the receiver.</summary>
public sealed record SourceComponent(string Id, string Version, string ProductVersion, long Size, string Sha256)
{
    public const long MaxBytes = 256L * 1024 * 1024;
    public static IReadOnlyList<string> Ids { get; } = Array.AsReadOnly(new[] { "hub", "shell", "cast", "go" });

    [JsonIgnore]
    public string FileName => FileNameFor(Id);

    public static string FileNameFor(string id) => id switch
    {
        "hub" => "mb_MBXHub.dll",
        "shell" => "MBXHub.exe",
        "cast" => "mb_MBXCast.dll",
        "go" => "mbxgo.exe",
        _ => throw new InvalidDataException("Unrecognized component.")
    };
}

public sealed record SourceInventory(string HubId, string Name, string SnapshotId, IReadOnlyList<SourceComponent> Components)
{
    [JsonRequired]
    public int SchemaVersion { get; init; } = 1;

    private static bool IsDigest(string? text) =>
        text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower) && text.Any(c => c != '0');

    internal static bool IsLabel(string? value, int max = 256) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);

    public void Validate()
    {
        if (SchemaVersion != 1 || !IsLabel(HubId) || !IsLabel(Name, 32767) || !IsDigest(SnapshotId)
            || Components is null || Components.Count is < 2 or > 4)
            throw new InvalidDataException("Invalid distribution inventory.");

        var records = new Dictionary<string, SourceComponent>(StringComparer.Ordinal);
        foreach (var record in Components)
        {
            if (record is null || !SourceComponent.Ids.Contains(record.Id) || !records.TryAdd(record.Id, record)
                || !IsLabel(record.Version, 64) || !IsLabel(record.ProductVersion, 512)
                || record.Size is <= 0 or > SourceComponent.MaxBytes || !IsDigest(record.Sha256))
                throw new InvalidDataException("Malformed or duplicate distribution component.");
            try { PackageVersion.Parse(record.Version); }
            catch (FormatException ex) { throw new InvalidDataException("Invalid component version.", ex); }
        }

        if (!records.TryGetValue("hub", out var hub) || !records.TryGetValue("shell", out var shell)
            || hub.Version != shell.Version || hub.ProductVersion != shell.ProductVersion)
            throw new InvalidDataException("The source must provide a matching MBXHub plugin and Shell.");
    }

    internal static SourceComponent Require(SourceInventory? inventory, string id, string snapshotId)
    {
        if (inventory is null || inventory.SnapshotId != snapshotId)
            throw new InvalidDataException("Source changed. Review the current inventory again.");
        return inventory.Components.SingleOrDefault(c => c.Id == id)
            ?? throw new InvalidDataException("Component is not included in this inventory.");
    }
}
