using System.Text.Json;
using MBXDist.Core.Model;

namespace MBXDist.App;

// Only the manifest embedded in this installer defines its online sources.
internal sealed record UpdateSources(int SchemaVersion, Uri HubChannels, Uri TrueDatManifest,
    Uri OfflinePackage, ReleaseChannel OfflineChannel, Uri InstallerFeed, string InstallerMarker)
{
    private static readonly Lazy<UpdateSources> Embedded = new(Load);
    public static UpdateSources Current => Embedded.Value;

    private static UpdateSources Load()
    {
        using var stream = typeof(UpdateSources).Assembly.GetManifestResourceStream("MBXDist.App.Embedded.updates.json")
            ?? throw new InvalidDataException("The embedded update sources are missing.");
        var options = new JsonSerializerOptions(FeedJson.Options)
        {
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowDuplicateProperties = false
        };
        var sources = JsonSerializer.Deserialize<UpdateSources>(stream, options);
        if (sources is not { SchemaVersion: 1 } || !Enum.IsDefined(sources.OfflineChannel))
            throw new InvalidDataException("Unsupported update sources or offline channel.");

        foreach (var url in new[] { sources.HubChannels, sources.TrueDatManifest, sources.OfflinePackage, sources.InstallerFeed })
            if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || url.Host.Length == 0
                || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
                throw new InvalidDataException("An embedded update source has an invalid HTTPS address.");
        FeedValidation.RelativePath(sources.InstallerMarker);
        return sources;
    }
}
