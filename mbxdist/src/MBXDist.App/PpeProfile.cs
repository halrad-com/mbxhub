using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MBXDist.Core.Model;

namespace MBXDist.App;

// The signed settings authorize one local test copy, one MusicBee tree and a loopback port.
// They cannot supply trust anchors, executable names, arbitrary URLs or redirects.
internal sealed class PpeProfile
{
    private sealed record Envelope(JsonElement Settings, JsonElement Signature);
    private sealed record Settings(int SchemaVersion, string Purpose, DateTime IssuedUtc, DateTime ExpiresUtc,
        string ClientDirectory, string MusicBeeRoot, int Port);

    private const string FileName = "mbxdist.ppe.json";
    internal static string StatePath => FeedValidation.UnderRoot(AppContext.BaseDirectory, "ppe-state.json");
    internal string Plugins { get; }
    internal UpdateSources Sources { get; }
    private readonly string _musicBeeRoot;
    private readonly DateTime _expiresUtc;
    private readonly DateTime _issuedUtc;

    private PpeProfile(Settings settings)
    {
        if (settings.SchemaVersion != 1 || settings.Purpose != "MBXDist.PPE" || settings.Port is < 1024 or > 65535 ||
            settings.IssuedUtc.Kind != DateTimeKind.Utc || settings.ExpiresUtc.Kind != DateTimeKind.Utc ||
            settings.ExpiresUtc <= settings.IssuedUtc || settings.ExpiresUtc - settings.IssuedUtc > TimeSpan.FromDays(7))
            throw new InvalidDataException("Invalid MBXDist PPE authorization.");
        _issuedUtc = settings.IssuedUtc;
        _expiresUtc = settings.ExpiresUtc;
        EnsureCurrent();

        string client = LocalFolder(settings.ClientDirectory);
        if (!string.Equals(client, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The PPE authorization belongs to a different MBXDist folder.");
        _musicBeeRoot = LocalFolder(settings.MusicBeeRoot);
        Plugins = FeedValidation.UnderRoot(_musicBeeRoot, "Plugins");

        var root = new Uri($"http://127.0.0.1:{settings.Port}/");
        Sources = new UpdateSources(1, new Uri(root, "downloads/channels.json"),
            new Uri(root, "truedat/dist/manifest.json"), new Uri(root, "downloads/offline.zip"),
            ReleaseChannel.Preview, root, "mbxdist/latest.txt");
        Trace.TraceInformation("MBXDist PPE enabled for {0}, target {1}, expires {2:O}.", root, Plugins, _expiresUtc);
    }

    private static string LocalFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':')
            throw new InvalidDataException("PPE requires an absolute local folder.");
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetPathRoot(folder) == folder || new DriveInfo(Path.GetPathRoot(folder)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException("PPE requires a dedicated local folder.");
        return folder;
    }

    internal static PpeProfile Load()
    {
        var path = FeedValidation.UnderRoot(AppContext.BaseDirectory, FileName);
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 65536) throw new InvalidDataException("Invalid PPE file size.");
            var json = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 5,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
                RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
            };
            var envelope = JsonSerializer.Deserialize<Envelope>(input, json)
                ?? throw new InvalidDataException("Missing PPE authorization.");
            PublisherSignature.Verify(envelope.Settings, envelope.Signature, "MBXDist PPE configuration");
            var settings = envelope.Settings.Deserialize<Settings>(json)
                ?? throw new InvalidDataException("Missing PPE settings.");
            return new PpeProfile(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or CryptographicException or ArgumentException or InvalidOperationException or FormatException)
        {
            Trace.TraceWarning("Rejected PPE configuration {0}. {1}", path, ex.Message);
            throw new VerificationException($"Cannot use the PPE configuration at {path}. {ex.Message}");
        }
    }

    internal void EnsureCurrent()
    {
        var now = DateTime.UtcNow;
        if (now < _issuedUtc || now >= _expiresUtc)
            throw new VerificationException("The PPE authorization is expired or not yet valid. Sign a new configuration.");
    }

    internal void AuthorizeRequest(Uri? uri)
    {
        EnsureCurrent();
        if (uri is not { IsAbsoluteUri: true } || uri.Scheme != Uri.UriSchemeHttp ||
            uri.Host != "127.0.0.1" || uri.Port != Sources.InstallerFeed.Port ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new VerificationException("The request is outside the authorized PPE server.");
    }

    internal void RequireFolder(string folder) => RequireTarget(Path.Combine(folder, "mb_MBXHub.dll"));

    internal void RequireTarget(string path)
    {
        EnsureCurrent();
        // UnderRoot also rejects reparse points and paths on a different volume.
        try { FeedValidation.UnderRoot(_musicBeeRoot, Path.GetRelativePath(_musicBeeRoot, path)); }
        catch (InvalidDataException ex)
        {
            Trace.TraceWarning("Rejected PPE destination {0}. {1}", path, ex.Message);
            throw new VerificationException($"PPE can install only in local folders under {_musicBeeRoot}.");
        }
    }
}
