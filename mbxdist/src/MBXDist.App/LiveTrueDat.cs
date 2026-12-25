using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using MBXDist.Core.Model;

namespace MBXDist.App;

// The publisher lists final executable bytes and their individual downloads.
// Only the receiver chooses the host, filenames, destinations and trusted binaries.
internal sealed class LiveTrueDat
{
    private const string Site = "https://halrad.com/truedat/dist/";
    private sealed record Manifest(int SchemaVersion, Entry[] Files);
    private sealed record Entry(string FileName, string Version, string ProductVersion, long Size,
        string Sha256, DateTime ModifiedUtc, int ZipSize, string ZipSha256);

    private readonly Dictionary<string, Entry> _entries = new();
    public IReadOnlyList<SourceComponent> Components { get; }
    public string Snapshot { get; }

    // TrueDat is Authenticode signed. The third-party helpers are the exact builds
    // in TrueDat's SBOM, so neither an editable manifest nor a journal can authorize code.
    internal static void CheckHelper(SourceComponent file)
    {
        var expected = file.Id switch
        {
            "essentia" => "35b833c8958e4cfe6dcc1c71ed42ed5dcbdfe90e5b04826ff69a4cbdaa71b10d",
            "ffmpeg" => "3ab4a9c404504ebff6662d6a48661db952f88ee7fb7d5949a711cad7a763b2cf",
            "ffprobe" => "ff181a5b52664aae7a9f673c3a718440706b33511e8a3e38064ff4f21f1a7bed",
            "fpcalc" => "1fff0e00387ae96eb461f9913511e3adfd4f634cf80c67c761fc88f69027251e",
            _ => null
        };
        if (expected != null && file.Sha256 != expected)
            throw new InvalidDataException($"This MBXDist does not recognize the published {file.FileName}.");
    }

    private LiveTrueDat(byte[] bytes)
    {
        var manifest = JsonSerializer.Deserialize<Manifest>(bytes, LiveChannelSource.Json);
        var names = SourceComponent.HelperIds.Prepend("truedat").ToDictionary(SourceComponent.FileNameFor);
        if (manifest is not { SchemaVersion: 1 } || manifest.Files.Length != names.Count)
            throw new InvalidDataException("Incomplete or unsupported TrueDat manifest.");

        Snapshot = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var files = new List<SourceComponent>();
        foreach (var entry in manifest.Files)
        {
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
        var bytes = await LiveChannelSource.FetchAsync(new Uri(Site + "manifest.json"), 64 * 1024, 15, ct)
            .ConfigureAwait(false);
        var tools = new LiveTrueDat(bytes);
        Trace.TraceInformation("TrueDat offers {0} files in manifest {1}.", tools.Components.Count, tools.Snapshot);
        return tools;
    }

    public DateTime? ModifiedUtc(string id) => _entries.GetValueOrDefault(id)?.ModifiedUtc;

    public async Task StageAsync(string id, string destination, CancellationToken ct)
    {
        var file = Components.Single(f => f.Id == id);
        CheckHelper(file);
        var entry = _entries[id];
        var url = new Uri(Site + file.FileName + ".zip");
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
