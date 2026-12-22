using System.Text.Json.Serialization;
using MBXDist.Core.Versioning;

namespace MBXDist.Core.Model;

/// <summary>Offered bytes only. Install paths, signature policy and accepted roles are defined here on the receiver.</summary>
public sealed record SourceComponent(string Id, string Version, string ProductVersion, long Size, string Sha256)
{
    public const long MaxBytes = 256L * 1024 * 1024;
    // The standalone and bundled DiffyCat builds have the same numeric version.
    public const string DiffyCatSha256 = "a8d570b8d6b90f541fb0308031b8c37741b4568d4e3e14e7e04f0e89c80f92e5";
    public const string BundledDiffyCatSha256 = "34903f4fc47658fde9108e07bf0fee98c6a04154a97ea5a2fe49e5ec1833dc46";

    // Peer offers and requests always use the original four roles.
    public static IReadOnlyList<string> Ids { get; } = Array.AsReadOnly(new[] { "hub", "shell", "cast", "go" });
    public static IReadOnlyList<string> HelperIds { get; } = Array.AsReadOnly(new[] { "essentia", "ffmpeg", "ffprobe", "fpcalc" });
    public static IReadOnlyList<string> FolderIds { get; } =
        Array.AsReadOnly<string>([.. Ids, "truedat", "diffycat", .. HelperIds]);

    [JsonIgnore]
    public string FileName => FileNameFor(Id);

    public static string FileNameFor(string id) => id switch
    {
        "hub" => "mb_MBXHub.dll",
        "shell" => "MBXHub.exe",
        "cast" => "mb_MBXCast.dll",
        "go" => "mbxgo.exe",
        "truedat" => "truedat.exe",
        "diffycat" => "diffycat.exe",
        "essentia" => "essentia_streaming_extractor_music.exe",
        "ffmpeg" => "ffmpeg.exe",
        "ffprobe" => "ffprobe.exe",
        "fpcalc" => "fpcalc.exe",
        _ => throw new InvalidDataException("Unrecognized component.")
    };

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

    private void ValidateAgainst(IReadOnlyList<string> allowed)
    {
        if (SchemaVersion != 1 || !IsLabel(HubId) || !IsLabel(Name, 32767) || !IsDigest(SnapshotId)
            || Components is null || Components.Count < 2 || Components.Count > allowed.Count)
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
