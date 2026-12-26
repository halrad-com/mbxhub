using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MBXDist.Core.Diff;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.Versioning;

namespace MBXDist.App;

internal sealed record LiveRelease(ReleaseChannel Channel, string Version, string Stage, string Build,
    Uri BundleUrl, long Size, string Sha256)
{
    private string DisplayVersion => Stage.Length == 0 ? Version : $"{Version}-{Stage}";
    public string Label => $"{DisplayVersion} · {Build.ToUpperInvariant()}";

    // Missing metadata identifies a legacy list. An empty object explicitly offers neither file.
    internal IReadOnlyDictionary<string, (SourceComponent File, DateTime ModifiedUtc)>? Components { get; init; }
    public bool HasCompanions => Components is not null;
    public SourceComponent? Companion(string id) => Components?.TryGetValue(id, out var item) == true ? item.File : null;
    public DateTime? ModifiedUtc(string id) => Components?.TryGetValue(id, out var item) == true ? item.ModifiedUtc : null;

    // The four-part version can stay the same across many builds. The signed
    // product stamp ends in +build-HEX or +src-COMMIT.build-HEX.
    public BuildChange Compare(SourceComponent? installed)
    {
        if (installed is null) return BuildChange.Absent;
        int order;
        try { order = PackageVersion.Parse(Version).CompareTo(PackageVersion.Parse(installed.Version)); }
        catch (FormatException) { return BuildChange.Different; }
        if (order == 0)
        {
            var stamp = installed.ProductVersion;
            int plus = stamp.IndexOf('+');
            int marker = Math.Max(stamp.LastIndexOf(".build-", StringComparison.Ordinal),
                stamp.LastIndexOf("+build-", StringComparison.Ordinal));
            if (plus < 0 || marker < plus ||
                !ulong.TryParse(stamp.AsSpan(marker + 7), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var current) ||
                !ulong.TryParse(Build, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var offered))
                return BuildChange.Different;
            order = offered.CompareTo(current);
            if (order == 0) return stamp[..plus] == DisplayVersion ? BuildChange.Identical : BuildChange.Different;
        }
        return order > 0 ? BuildChange.Newer : BuildChange.Older;
    }
}

// The online list describes a ZIP. The receiver owns the filenames, target paths
// and publisher policy, and only offers files verified from that exact ZIP.
internal sealed class LiveChannelSource : IReplicationSource
{
    private static Uri ChannelListUri => UpdateSources.Current.HubChannels;
    private const int MaxListBytes = 64 * 1024;
    private const int MaxZipBytes = 64 * 1024 * 1024;
    private const int MaxExpandedBytes = 128 * 1024 * 1024;
    private static readonly HttpClient Http = new(new UpdateSources.Handler(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, Credentials = null, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10), MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }))
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { UserAgent = { AppInfo.UserAgent } }
    };

    private sealed record Bundle(Uri Url, long Size, string Sha256);
    private sealed record Entry(string Version, string Stage, string Build, Bundle Bundle, JsonElement Components = default);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record CompanionEntry(string Version, string ProductVersion, long Size, string Sha256, DateTime ModifiedUtc);
    private sealed record Channels(Entry? Stable = null, Entry? Preview = null);
    private sealed record ChannelList(int SchemaVersion, Channels Channels);
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 8, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    public LiveRelease? Release { get; }
    private readonly LiveTrueDat? _tools;
    public bool IncludesTrueDat => _tools is not null;
    public string? TrueDatProof => _tools?.Proof;
    public SourceInventory Inventory { get; }
    private readonly Dictionary<string, byte[]> _files;
    private readonly Dictionary<string, DateTime> _modified;

    private LiveChannelSource(LiveRelease release, List<SourceComponent> components,
        Dictionary<string, byte[]> files, Dictionary<string, DateTime> modified)
    {
        Release = release;
        _modified = modified;
        _files = files;
        Inventory = new SourceInventory("online-" + release.Channel.ToString().ToLowerInvariant(),
            $"{release.Channel} {release.Label}", release.Sha256, components.AsReadOnly());
        Inventory.Validate();
    }

    // A TrueDat-only update never needs a Hub ZIP or a channel change.
    private LiveChannelSource(LiveChannelSource? hub, LiveTrueDat tools, IReadOnlyList<SourceComponent> changes)
    {
        Release = hub?.Release;
        _files = hub?._files ?? new();
        _modified = hub?._modified ?? new();
        _tools = tools;
        if (changes.Count == 0 || changes.Any(file => !tools.Components.Contains(file)))
            throw new InvalidDataException("Review the published TrueDat files again.");

        var files = hub?.Inventory.Components.ToList() ?? new List<SourceComponent>();
        files.AddRange(changes);
        var snapshot = hub is null ? tools.Snapshot : Convert.ToHexStringLower(SHA256.HashData(
            System.Text.Encoding.ASCII.GetBytes(hub.Inventory.SnapshotId + tools.Snapshot)));
        Inventory = new SourceInventory("online", hub is null ? "TrueDat" : hub.Inventory.Name + " and TrueDat",
            snapshot, files.AsReadOnly());
        Inventory.ValidateLive(hub is not null, true);
    }

    public static LiveChannelSource WithTrueDat(LiveChannelSource? hub, LiveTrueDat tools,
        IReadOnlyList<SourceComponent> changes) => new(hub, tools, changes);

    public DateTime? ModifiedUtc(string id) =>
        _modified.TryGetValue(id, out var date) ? date : _tools?.ModifiedUtc(id);

    private static void Validate(LiveRelease release)
    {
        var url = release.BundleUrl;
        if (!Enum.IsDefined(release.Channel) ||
            !Version.TryParse(release.Version, out var version) || version.Revision < 0 || version.ToString() != release.Version ||
            release.Stage.Length > 64 || !release.Stage.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ||
            release.Build.Length is < 8 or > 16 || !release.Build.All(char.IsAsciiHexDigit) ||
            release.Size is <= 0 or > MaxZipBytes ||
            release.Sha256.Length != 64 || !release.Sha256.All(char.IsAsciiHexDigitLower) || release.Sha256.All(c => c == '0'))
            throw new InvalidDataException("Invalid build details in the MBXHub channel list.");

        // Require a literal site path. Exclude credentials, alternate ports, escaped
        // path segments, query strings, fragments and redirects.
        var directory = new Uri(ChannelListUri, ".");
        if (!url.IsAbsoluteUri || url.OriginalString != directory.GetLeftPart(UriPartial.Authority) + url.AbsolutePath ||
            !url.AbsolutePath.StartsWith(directory.AbsolutePath, StringComparison.Ordinal) ||
            !url.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            !url.AbsolutePath.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_'))
            throw new InvalidDataException("The channel must point to a ZIP under the selected download directory.");
    }

    private static IReadOnlyDictionary<string, (SourceComponent File, DateTime ModifiedUtc)>? ReadCompanions(Entry entry)
    {
        if (entry.Components.ValueKind == JsonValueKind.Undefined) return null;
        if (entry.Components.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid components in the MBXHub channel list.");

        var files = new Dictionary<string, (SourceComponent File, DateTime ModifiedUtc)>(StringComparer.Ordinal);
        foreach (var property in entry.Components.EnumerateObject())
        {
            var id = property.Name;
            if (id is not ("cast" or "go") || files.ContainsKey(id))
                throw new InvalidDataException("Unexpected or duplicate role in the MBXHub channel list.");
            CompanionEntry? info;
            try { info = property.Value.Deserialize<CompanionEntry>(Json); }
            catch (JsonException ex) { throw new InvalidDataException($"Invalid {id} entry in the MBXHub channel list.", ex); }
            if (info is null || !Version.TryParse(info.Version, out var v) || v.Revision < 0 || v.ToString() != info.Version ||
                info.ModifiedUtc.Kind != DateTimeKind.Utc || info.ModifiedUtc.Year is < 1980 or > 2107)
                throw new InvalidDataException($"Invalid version or ZIP timestamp for {id}.");
            files.Add(id, (new SourceComponent(id, info.Version, info.ProductVersion, info.Size, info.Sha256), info.ModifiedUtc));
        }
        if (files.Values.Any(item => item.File.Size is <= 0 or > MaxExpandedBytes) ||
            files.Values.Sum(item => item.File.Size) > MaxExpandedBytes)
            throw new InvalidDataException("The listed components exceed the MBXHub ZIP limits.");
        new SourceInventory("online", "MBXHub", entry.Bundle.Sha256.ToLowerInvariant(),
            files.Values.Select(item => item.File).ToArray()).ValidateParts(folder: false);
        return files;
    }

    public static async Task<IReadOnlyDictionary<ReleaseChannel, LiveRelease>> CheckAsync(CancellationToken ct)
    {
        var bytes = await FetchAsync(ChannelListUri, MaxListBytes, 15, ct).ConfigureAwait(false);
        return Parse(bytes);
    }

    internal static IReadOnlyDictionary<ReleaseChannel, LiveRelease> Parse(byte[] bytes)
    {
        if (bytes.Length > MaxListBytes) throw new InvalidDataException("Oversized MBXHub channel list.");
        ChannelList? list;
        try { list = JsonSerializer.Deserialize<ChannelList>(bytes, Json); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid MBXHub channel list.", ex); }
        if (list is not { SchemaVersion: 1 })
            throw new InvalidDataException("Unsupported MBXHub channel list.");

        var result = new Dictionary<ReleaseChannel, LiveRelease>();
        void Add(ReleaseChannel channel, Entry? entry)
        {
            if (entry is null) return;
            var release = new LiveRelease(channel, entry.Version, entry.Stage, entry.Build,
                entry.Bundle.Url, entry.Bundle.Size, entry.Bundle.Sha256.ToLowerInvariant())
            {
                Components = ReadCompanions(entry)
            };
            Validate(release);
            result.Add(channel, release);
            Trace.TraceInformation("Online {0} offers {1}.", channel, release.Label);
            if (release.Components is { } files)
                foreach (var item in files.Values)
                    Trace.TraceInformation("Online {0} lists {1} {2}.", channel, item.File.FileName, item.File.ProductVersion);
        }
        Add(ReleaseChannel.Stable, list.Channels.Stable);
        Add(ReleaseChannel.Preview, list.Channels.Preview);
        if (result.Count == 0) throw new InvalidDataException("No MBXHub channels are available.");
        return result;
    }

    internal static async Task<byte[]> FetchAsync(Uri url, int limit, int seconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        Trace.TraceInformation("GET {0}", url);
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException($"MBXHub returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("MBXHub download exceeds the size limit.");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var data = new byte[limit];
            int read = await input.ReadAtLeastAsync(data, limit, false, timeout.Token).ConfigureAwait(false);
            if (read == limit && await input.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("MBXHub download exceeds the size limit.");
            return read == limit ? data : data[..read];
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The MBXHub download timed out.", ex);
        }
    }

    public static async Task<LiveChannelSource> DownloadAsync(LiveRelease release,
        Func<string, string, SourceComponent> readSigned, CancellationToken ct)
    {
        Validate(release);
        var bytes = await FetchAsync(release.BundleUrl, (int)release.Size, 120, ct).ConfigureAwait(false);
        return await FromBundleAsync(release, bytes, readSigned, ct).ConfigureAwait(false);
    }

    internal static async Task<LiveChannelSource> FromBundleAsync(LiveRelease release, byte[] bytes,
        Func<string, string, SourceComponent> readSigned, CancellationToken ct)
    {
        Validate(release);
        if (bytes.Length != release.Size || Convert.ToHexStringLower(SHA256.HashData(bytes)) != release.Sha256)
            throw new InvalidDataException("The ZIP differs from the selected build. Check online again.");

        using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (zip.Entries.Count > 128) throw new InvalidDataException("Too many entries in the MBXHub ZIP.");
        var roles = SourceComponent.Ids.ToDictionary(SourceComponent.FileNameFor, id => id, StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, byte[]>();
        var modified = new Dictionary<string, DateTime>();
        var components = new List<SourceComponent>();
        long remaining = MaxExpandedBytes;
        var scratch = Directory.CreateTempSubdirectory("mbxdist-");
        try
        {
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Length < 0 || entry.Length > remaining)
                    throw new InvalidDataException("The expanded MBXHub ZIP is too large.");
                remaining -= entry.Length;
                if (!roles.TryGetValue(entry.FullName, out var id)) continue;
                if (entry.Length == 0 || files.ContainsKey(id))
                    throw new InvalidDataException($"Empty or duplicate {SourceComponent.FileNameFor(id)} in the MBXHub ZIP.");

                var data = new byte[(int)entry.Length];
                await using (var input = entry.Open())
                {
                    await input.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                    if (await input.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
                        throw new InvalidDataException("A file in the MBXHub ZIP exceeds its declared size.");
                }

                // WinVerifyTrust needs a path. Never use an archive entry as a path.
                var path = Path.Combine(scratch.FullName, SourceComponent.FileNameFor(id));
                SourceComponent signed;
                await WriteNewAsync(path, data, ct).ConfigureAwait(false);
                try { signed = readSigned(id, path); }
                finally { File.Delete(path); }
                bool companion = id is "cast" or "go";
                bool matches = companion && release.HasCompanions
                    ? signed == release.Companion(id)
                    : signed.Version == release.Version && (id == "cast" || release.Compare(signed) == BuildChange.Identical);
                if (!matches || signed.Id != id || signed.Size != data.Length ||
                    signed.Sha256 != Convert.ToHexStringLower(SHA256.HashData(data)))
                    throw new InvalidDataException($"{SourceComponent.FileNameFor(id)} does not match the selected {release.Channel} build.");
                Trace.TraceInformation("Verified online {0} {1}.", signed.FileName, signed.ProductVersion);
                components.Add(signed);
                files.Add(id, data);
                // ZIP wall-clock times have no zone. Keep the published UTC tiebreaker
                // consistent from the online comparison through the installation.
                if (companion) modified[id] = release.ModifiedUtc(id) ?? entry.LastWriteTime.UtcDateTime;
            }
        }
        finally { scratch.Delete(); }
        ct.ThrowIfCancellationRequested();
        if (release.Components is { } expected && expected.Keys.Any(id => !files.ContainsKey(id)))
            throw new InvalidDataException("A listed component is missing from the MBXHub ZIP. Check online again.");
        return new LiveChannelSource(release, components, files, modified);
    }

    public Task<SourceInventory> ReadInventoryAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Inventory);
    }

    public Task StageAsync(string componentId, string snapshotId, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (snapshotId != Inventory.SnapshotId)
            throw new InvalidDataException("The download changed. Check online again.");
        if (_tools is not null && Inventory.Components.Any(file => file.Id == componentId)
            && SourceComponent.IsTrueDat(componentId))
            return _tools.StageAsync(componentId, destination, ct);
        if (!_files.TryGetValue(componentId, out var bytes))
            throw new InvalidDataException("The selected file is not part of the reviewed online build.");
        return WriteNewAsync(destination, bytes, ct);
    }

    private static async Task WriteNewAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        try
        {
            await using (output)
                await output.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }
}
