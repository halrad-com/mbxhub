using System.Diagnostics;
using MBXDist.Core.Net;
using MBXDist.Core.Verify;
using MBXDist.Core.Versioning;

namespace MBXDist.Core.Orchestration;

public enum SelfUpdateStatus
{
    UpToDate,       // marker version <= running version
    Staged,         // newer MBXDist downloaded + verified, ready to swap
    VerifyFailed,   // newer MBXDist downloaded but its signature or identity was rejected — fail closed
    CheckFailed,    // marker unreachable/unreadable — proceed with the running version
    Available       // marker only, no executable downloaded yet
}

public sealed record SelfUpdateResult(SelfUpdateStatus Status, string? LatestVersion, string? StagedPath, string? Error);

/// <summary>The program and the version a file names itself as in its version resource.</summary>
public sealed record ClientIdentity(string? Product, string? OriginalFilename, string? Version = null);

/// <summary>Self-update check-and-stage: read the well-known version marker, and if it names a newer
/// version, download that signed MBXDist and verify it (Authenticode + pinned thumbprint, then that the
/// file names itself as MBXDist of that version) before reporting it staged. The actual swap + re-exec
/// is the caller's job (process-level, not testable here).
/// A missing/unreachable marker is CheckFailed, not fatal — the running version proceeds.</summary>
public sealed class SelfUpdater
{
    public const string DefaultMarkerUrl = "mbxdist/latest.txt";

    /// <summary>The largest client that is downloaded. It bounds the disk space one feed response can fill.
    /// A real client is a few megabytes.</summary>
    public const long MaxClientBytes = 64L * 1024 * 1024;

    /// <summary>The product name and original file name in the version resource of every MBXDist client.</summary>
    public const string Product = "mbxdist";
    public const string OriginalFilename = "mbxdist.dll";

    private readonly IFeedClient _feed;
    private readonly ISignatureCheck _sig;
    private readonly PinnedThumbprintPolicy _policy;
    private readonly string _markerUrl;
    private readonly Func<string, ClientIdentity> _identity;

    // Tests supply the identity of a fixture file that has no version resource.
    public SelfUpdater(IFeedClient feed, ISignatureCheck sig, PinnedThumbprintPolicy policy, string markerUrl = DefaultMarkerUrl,
        Func<string, ClientIdentity>? identity = null)
    {
        _feed = feed;
        _sig = sig;
        _policy = policy;
        _markerUrl = markerUrl;
        _identity = identity ?? ReadIdentity;
    }

    private static ClientIdentity ReadIdentity(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return new(info.ProductName, info.OriginalFilename,
            info.FileVersion is null ? null : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}");
    }

    /// <summary>Check a downloaded client before it may replace the running one. A pinned signature is not
    /// enough: every HALRAD program carries one, and so does every earlier MBXDist. The file must also name
    /// itself as MBXDist, and as <paramref name="version"/>, the version it was published as.
    /// Returns null, or the reason it is refused.</summary>
    public string? Verify(string path, string version)
    {
        if (!_policy.IsAcceptable(_sig.Check(path)))
            return "downloaded mbxdist failed signature/thumbprint verification";
        var found = _identity(path);
        if (found.Product != Product || found.OriginalFilename != OriginalFilename)
            return "downloaded file is not mbxdist";
        if (!SameVersion(found.Version, version))
            return $"downloaded mbxdist says it is version {(string.IsNullOrWhiteSpace(found.Version) ? "unknown" : found.Version)}, not {version}";
        return null;
    }

    private static bool SameVersion(string? stamped, string published)
    {
        try { return stamped is not null && PackageVersion.Parse(stamped).CompareTo(PackageVersion.Parse(published)) == 0; }
        catch (FormatException) { return false; }
    }

    public async Task<SelfUpdateResult> CheckAndStageAsync(string currentVersion, string stagingDir, CancellationToken ct = default)
    {
        var check = await CheckAsync(currentVersion, ct);
        return check.Status == SelfUpdateStatus.Available
            ? await StageAsync(currentVersion, check.LatestVersion!, stagingDir, ct)
            : check;
    }

    /// <summary>Read the version marker without requesting an executable.</summary>
    public async Task<SelfUpdateResult> CheckAsync(string currentVersion, CancellationToken ct = default)
    {
        string latest;
        try
        {
            latest = await _feed.GetTextAsync(_markerUrl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new SelfUpdateResult(SelfUpdateStatus.CheckFailed, null, null, ex.Message);
        }

        return Compare(currentVersion, latest);
    }

    private static SelfUpdateResult Compare(string currentVersion, string latest)
    {
        try
        {
            var newer = PackageVersion.Parse(latest).CompareTo(PackageVersion.Parse(currentVersion)) > 0;
            return new SelfUpdateResult(newer ? SelfUpdateStatus.Available : SelfUpdateStatus.UpToDate, latest, null, null);
        }
        catch (FormatException ex)
        {
            return new SelfUpdateResult(SelfUpdateStatus.CheckFailed, latest, null, $"bad marker version: {ex.Message}");
        }
    }

    /// <summary>Download only the approved version, even if the marker has moved since the check.</summary>
    public async Task<SelfUpdateResult> StageAsync(string currentVersion, string latest, string stagingDir, CancellationToken ct = default)
    {
        var check = Compare(currentVersion, latest);
        if (check.Status != SelfUpdateStatus.Available) return check;
        var staged = Path.Combine(stagingDir, "mbxdist-" + latest + ".exe");
        try
        {
            await _feed.DownloadToAsync($"mbxdist/{latest}/mbxdist.exe", staged, MaxClientBytes, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new SelfUpdateResult(SelfUpdateStatus.CheckFailed, latest, null, ex.Message);
        }

        string? refused;
        try { refused = Verify(staged, latest); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = ex.Message; }
        if (refused is not null)
        {
            Trace.TraceWarning("Discarded the downloaded client {0}. {1}", latest, refused);
            try { File.Delete(staged); } catch { /* best effort */ }
            return new SelfUpdateResult(SelfUpdateStatus.VerifyFailed, latest, null, refused);
        }

        return new SelfUpdateResult(SelfUpdateStatus.Staged, latest, staged, null);
    }
}
