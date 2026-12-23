using System.Globalization;
using MBXDist.Core.Model;
using MBXDist.Core.Versioning;
namespace MBXDist.Core.Diff;

public enum BuildChange { Absent, Identical, Newer, Older, Different, Conflict, Unavailable }

public static class BuildComparison
{
    /// <summary>Same bytes are identical. A version or build number decides when it can. Otherwise the newer file date wins.</summary>
    public static BuildChange Compare(SourceComponent? local, SourceComponent? offer,
        DateTime? localModifiedUtc = null, DateTime? offerModifiedUtc = null)
    {
        if (offer is null) return BuildChange.Unavailable;
        if (local is null) return BuildChange.Absent;
        if (local.Id != offer.Id) throw new InvalidDataException("Component roles differ.");
        if (string.Equals(local.Sha256, offer.Sha256, StringComparison.OrdinalIgnoreCase))
            return local.ProductVersion == offer.ProductVersion && local.Version == offer.Version && local.Size == offer.Size
                ? BuildChange.Identical : BuildChange.Conflict;
        bool sameStamp = local.ProductVersion == offer.ProductVersion;
        var order = sameStamp ? 0 : PackageVersion.Parse(offer.Version).CompareTo(PackageVersion.Parse(local.Version));
        if (order == 0 && Epoch(local.ProductVersion) is ulong before && Epoch(offer.ProductVersion) is ulong after)
            order = after.CompareTo(before);
        if (order == 0 && localModifiedUtc is { } installed && offerModifiedUtc is { } offered)
            order = offered.CompareTo(installed);
        if (order == 0 && sameStamp) return BuildChange.Conflict;
        return order switch { > 0 => BuildChange.Newer, < 0 => BuildChange.Older, _ => BuildChange.Different };
    }

    private static ulong? Epoch(string stamp)
    {
        const string marker = ".build-";
        int pos = Math.Max(stamp.LastIndexOf(marker, StringComparison.Ordinal),
            stamp.LastIndexOf("+build-", StringComparison.Ordinal));
        return pos >= 0 && ulong.TryParse(stamp.AsSpan(pos + marker.Length), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
