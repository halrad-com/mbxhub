using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MBXDist.Core.Model;

namespace MBXDist.App;

// The publisher lists final executable bytes and their individual downloads.
// Only the receiver chooses the host, filenames, destinations and trusted binaries.
internal sealed class LiveTrueDat
{
    private const int ManifestLimit = 64 * 1024;
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Manifest(int SchemaVersion, JsonElement Files)
    {
        public JsonElement Signature { get; init; }
    }
    private sealed record Entry(string FileName, string Version, string ProductVersion, long Size,
        string Sha256, DateTime ModifiedUtc, int ZipSize, string ZipSha256);

    private readonly Dictionary<string, Entry> _entries = new();
    public IReadOnlyList<SourceComponent> Components { get; }
    public string Snapshot { get; }

    // Save the signed list alongside the exact file when an update is interrupted.
    // The journal itself cannot authorize new third-party executables.
    public string? Proof { get; }

    internal static void CheckHelper(SourceComponent file, string? proof = null)
    {
        if (!SourceComponent.HelperIds.Contains(file.Id)) return;
        if (proof is not null)
        {
            if (proof.Length > ManifestLimit) throw new InvalidDataException("Oversized TrueDat proof.");
            var verified = Parse(Encoding.UTF8.GetBytes(proof));
            if (verified.Proof is null || !verified.Components.Contains(file))
                throw new InvalidDataException($"The signed TrueDat list does not authorize {file.FileName}.");
            return;
        }

        // Legacy unsigned lists can offer only the exact helpers from the original SBOM.
        var expected = file.Id switch
        {
            "essentia" => "35b833c8958e4cfe6dcc1c71ed42ed5dcbdfe90e5b04826ff69a4cbdaa71b10d",
            "ffmpeg" => "3ab4a9c404504ebff6662d6a48661db952f88ee7fb7d5949a711cad7a763b2cf",
            "ffprobe" => "ff181a5b52664aae7a9f673c3a718440706b33511e8a3e38064ff4f21f1a7bed",
            "fpcalc" => "1fff0e00387ae96eb461f9913511e3adfd4f634cf80c67c761fc88f69027251e",
            _ => null
        };
        if (expected is null || file.Sha256 != expected)
            throw new InvalidDataException($"This MBXDist does not recognize the published {file.FileName}.");
    }

    private static LiveTrueDat Parse(byte[] bytes)
    {
        if (bytes.Length > ManifestLimit) throw new InvalidDataException("Oversized TrueDat manifest.");
        try { return new LiveTrueDat(bytes); }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException
            or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("The TrueDat file list or its signature is invalid.", ex);
        }
    }

    private static void VerifySignature(JsonElement files, JsonElement signature)
    {
        // The signature covers the original UTF-8 array, including its punctuation
        // and escapes. Never reconstruct a signed payload from parsed values.
        if (signature.ValueKind != JsonValueKind.String || !signature.TryGetBytesFromBase64(out var encoded))
            throw new InvalidDataException("Invalid TrueDat signature.");
        var envelope = new SignedCms();
        envelope.Decode(encoded);
        if (envelope.ContentInfo.Content.Length != 0 || envelope.ContentInfo.ContentType.Value != "1.2.840.113549.1.7.1")
            throw new InvalidDataException("Expected a detached TrueDat signature.");

        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(files.GetRawText())), detached: true);
        cms.Decode(encoded);
        if (cms.SignerInfos.Count != 1 || cms.SignerInfos[0].DigestAlgorithm.Value != "2.16.840.1.101.3.4.2.1"
            || cms.SignerInfos[0].Certificate is not { } certificate
            || !AppInfo.PinnedThumbprints.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256),
                StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The TrueDat list must be signed by a trusted publisher using SHA-256.");
        // The pinned signing certificate is the trust anchor, including during offline recovery.
        cms.CheckSignature(verifySignatureOnly: true);
    }

    private LiveTrueDat(byte[] bytes)
    {
        var manifest = JsonSerializer.Deserialize<Manifest>(bytes, LiveChannelSource.Json);
        var names = SourceComponent.HelperIds.Prepend("truedat").ToDictionary(SourceComponent.FileNameFor);
        if (manifest is not { SchemaVersion: 1 } || manifest.Files.ValueKind != JsonValueKind.Array
            || manifest.Files.GetArrayLength() != names.Count)
            throw new InvalidDataException("Incomplete or unsupported TrueDat manifest.");
        if (manifest.Signature.ValueKind != JsonValueKind.Undefined)
        {
            VerifySignature(manifest.Files, manifest.Signature);
            Proof = Encoding.UTF8.GetString(bytes);
        }

        Snapshot = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var files = new List<SourceComponent>();
        foreach (var value in manifest.Files.EnumerateArray())
        {
            var entry = value.Deserialize<Entry>(LiveChannelSource.Json);
            if (entry is null || !names.TryGetValue(entry.FileName, out var id) || !_entries.TryAdd(id, entry)
                || entry.ModifiedUtc.Kind != DateTimeKind.Utc || entry.ModifiedUtc < DateTime.UnixEpoch
                || entry.ZipSize is <= 0 or > 128 * 1024 * 1024
                || entry.ZipSha256.Length != 64 || !entry.ZipSha256.All(char.IsAsciiHexDigitLower)
                || entry.Sha256.Length != 64)
                throw new InvalidDataException("Invalid TrueDat download details.");
            var stamp = SourceComponent.ProductVersionFor(id, entry.ProductVersion, entry.Sha256);
            files.Add(new SourceComponent(id, entry.Version, stamp, entry.Size, entry.Sha256));
        }
        Components = files.AsReadOnly();
        new SourceInventory("online", "TrueDat", Snapshot, Components).ValidateLive(false, true);
    }

    public static async Task<LiveTrueDat> CheckAsync(CancellationToken ct)
    {
        var bytes = await LiveChannelSource.FetchAsync(UpdateSources.Current.TrueDatManifest, ManifestLimit, 15, ct)
            .ConfigureAwait(false);
        var tools = Parse(bytes);
        Trace.TraceInformation("TrueDat offers {0} files in manifest {1}.", tools.Components.Count, tools.Snapshot);
        return tools;
    }

    public DateTime? ModifiedUtc(string id) => _entries.GetValueOrDefault(id)?.ModifiedUtc;
    public int? ZipSize(string id) => _entries.GetValueOrDefault(id)?.ZipSize;

    public async Task StageAsync(string id, string destination, CancellationToken ct)
    {
        var file = Components.Single(f => f.Id == id);
        CheckHelper(file, Proof);
        var entry = _entries[id];
        var url = new Uri(UpdateSources.Current.TrueDatManifest, file.FileName + ".zip");
        var bytes = await LiveChannelSource.FetchAsync(url, entry.ZipSize, 300, ct).ConfigureAwait(false);
        if (bytes.Length != entry.ZipSize || Convert.ToHexStringLower(SHA256.HashData(bytes)) != entry.ZipSha256)
            throw new InvalidDataException($"The download for {file.FileName} changed. Check online again.");

        using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (zip.Entries.Count != 1 || zip.Entries[0].FullName != file.FileName || zip.Entries[0].Length != file.Size)
            throw new InvalidDataException($"Expected only {file.FileName} in its ZIP.");

        // Write only to the private staging file. The replication service verifies
        // its digest, product and signature before any installed files are changed.
        await using var input = zip.Entries[0].Open();
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[65536];
        long remaining = file.Size;
        while (remaining > 0)
        {
            var count = (int)Math.Min(buffer.Length, remaining);
            await input.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            remaining -= count;
        }
        if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
            throw new InvalidDataException($"{file.FileName} exceeds the published size.");
    }
}
