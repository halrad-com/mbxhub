using System.Text.Json;
using MBXDist.Core.Model;

namespace MBXDist.App;

// Production uses the embedded sources. Only an explicit, verified PPE launch can replace the set.
internal sealed record UpdateSources(int SchemaVersion, Uri HubChannels, Uri TrueDatManifest,
    Uri OfflinePackage, ReleaseChannel OfflineChannel, Uri InstallerFeed, string InstallerMarker)
{
    private static readonly Lazy<UpdateSources> Embedded = new(Load);
    internal static PpeProfile? Ppe { get; private set; }
    public static UpdateSources Current => Ppe?.Sources ?? Embedded.Value;

    // Called once at process startup, before constructing any window or running a command.
    internal static void EnablePpe()
    {
        if (Ppe is not null) throw new InvalidOperationException("PPE was already selected.");
        Ppe = PpeProfile.Load();
    }

    // Check each request, including downloads started long after the review.
    internal sealed class Handler(SocketsHttpHandler transport) : DelegatingHandler(transport)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Ppe?.AuthorizeRequest(request.RequestUri);
            return base.SendAsync(request, token);
        }
    }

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
