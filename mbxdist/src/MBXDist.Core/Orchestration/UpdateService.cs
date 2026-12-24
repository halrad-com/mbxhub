using MBXDist.Core.Apply;
using MBXDist.Core.Integrity;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.Verify;
namespace MBXDist.Core.Orchestration;

public sealed record ResourceOutcome(string Filename, string TargetPath, ApplyOutcome? Applied, string? Error, bool VerificationFailed = false);
public sealed record PackageUpdateResult(string Id, string Version, IReadOnlyList<ResourceOutcome> Resources)
{
    public bool AnyPending => Resources.Any(r => r.Applied == ApplyOutcome.StagedPending);
    public bool AnyFailed => Resources.Any(r => r.Error is not null);
    public bool AllApplied => Resources.Count > 0 && Resources.All(r => r.Applied == ApplyOutcome.Applied);
}

/// <summary>Resolves every destination before acquisition and applies only verified, prepared files.</summary>
public sealed class ManifestPlan
{
    private readonly string _id;
    private readonly string _version;
    private readonly IReadOnlyDictionary<string, string> _roots;
    private readonly ResourceEntry[] _resources;
    private readonly Dictionary<ResourceEntry, string> _paths = new();

    public ManifestPlan(Manifest manifest, IReadOnlyDictionary<string, string> roots)
        : this(manifest, roots, null) { }

    // The published feed reports all target errors separately from manifest verification failures.
    internal ManifestPlan(Manifest manifest, IReadOnlyDictionary<string, string> roots, List<ResourceOutcome>? errors)
    {
        FeedValidation.Manifest(manifest);
        _id = manifest.Id;
        _version = manifest.Version;
        _roots = roots;
        _resources = manifest.Resources.ToArray();
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in _resources)
        {
            try
            {
                var target = ResolveTarget(resource, roots);
                if (!distinct.Add(target) || !distinct.Add(target + ".pending"))
                    throw new InvalidDataException("duplicate resolved target or pending path");
                _paths.Add(resource, target);
            }
            catch (Exception ex) when (errors is not null)
            {
                errors.Add(new(resource.Filename, "", null, ex.Message));
            }
        }
        if (_paths.Count != _resources.Length)
            throw new InvalidDataException("One or more installation targets are invalid.");
    }

    internal static string ResolveTarget(ResourceEntry resource, IReadOnlyDictionary<string, string> roots)
    {
        if (!roots.TryGetValue(resource.Target.Root, out var root) || string.IsNullOrWhiteSpace(root))
            throw new InvalidDataException($"no install target configured for root '{resource.Target.Root}'");
        var target = FeedValidation.UnderRoot(root, resource.Target.Path);
        FeedValidation.UnderRoot(root, resource.Target.Path + ".pending");
        return target;
    }

    public string Target(ResourceEntry resource)
    {
        if (!_paths.TryGetValue(resource, out var target) || ResolveTarget(resource, _roots) != target)
            throw new InvalidDataException($"The installation target changed for {resource.Filename}.");
        return target;
    }

    public PackageUpdateResult Apply(Updater updater, Func<ResourceEntry, string, string> preparedPath,
        Func<ResourceEntry, string, string?> verify, CancellationToken ct = default, bool stopOnPending = false,
        Action<string, string>? log = null)
    {
        var outcomes = new List<ResourceOutcome>();
        foreach (var resource in _resources)
        {
            ct.ThrowIfCancellationRequested();
            var target = _paths[resource];
            try
            {
                var source = preparedPath(resource, Target(resource));
                var error = verify(resource, source);
                var applied = ApplyOutcome.Applied;
                if (error is null)
                {
                    // Preparation can copy a large file. Recheck the destination before replacing anything.
                    ct.ThrowIfCancellationRequested();
                    Target(resource);
                    if (source != target)
                    {
                        applied = updater.ApplyStaged(source, target).Outcome;
                        var placed = applied == ApplyOutcome.StagedPending ? target + ".pending" : target;
                        error = verify(resource, placed);
                    }
                    else if (File.Exists(target + ".pending")) File.Delete(target + ".pending");
                }
                if (error is not null)
                {
                    outcomes.Add(new(resource.Filename, target, null, error, true));
                    break;
                }
                if (source != target && applied == ApplyOutcome.Applied)
                    log?.Invoke("Information", $"Installed {resource.Filename} in {Path.GetDirectoryName(target)}.");
                else log?.Invoke("Debug", $"{_id}/{resource.Filename}: {applied}");
                outcomes.Add(new(resource.Filename, target, applied, null));
                if (stopOnPending && applied == ApplyOutcome.StagedPending) break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (!stopOnPending)
            {
                outcomes.Add(new(resource.Filename, target, null, ex.Message));
                break;
            }
        }
        return new(_id, _version, outcomes);
    }
}

/// <summary>Prepares and verifies the whole package, then applies recoverably. State is never a trust root.</summary>
public sealed class UpdateService
{
    private readonly IFeedClient _feed;
    private readonly ISignatureCheck _sig;
    private readonly PinnedThumbprintPolicy _policy;
    private readonly Updater _updater;
    private readonly string _stagingDir;
    private readonly IReadOnlyDictionary<string, string> _targetRoots;
    private readonly Action<string, string>? _log;
    public UpdateService(IFeedClient feed, ISignatureCheck sig, PinnedThumbprintPolicy policy, Updater updater, string stagingDir,
        IReadOnlyDictionary<string, string> targetRoots, Action<string, string>? log = null)
    { _feed = feed; _sig = sig; _policy = policy; _updater = updater; _stagingDir = stagingDir; _targetRoots = targetRoots; _log = log; }

    public string ResolveTarget(ResourceEntry resource) => ManifestPlan.ResolveTarget(resource, _targetRoots);

    public string? VerifyFile(ResourceEntry resource, string path)
    {
        try
        {
            if (!File.Exists(path)) return "file missing";
            if (new FileInfo(path).Length != resource.Size) return "size mismatch";
            if (!Sha256.Verify(path, resource.Sha256)) return "sha256 mismatch";
            if (resource.Authenticode && !_policy.IsAcceptable(_sig.Check(path))) return "signature not trusted or thumbprint not pinned";
            return null;
        }
        catch (IOException ex) { return $"file cannot be verified: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { return $"file cannot be verified: {ex.Message}"; }
    }

    public async Task<PackageUpdateResult> ApplyPackageAsync(Manifest manifest, LocalState state, string nowIso,
        CancellationToken ct = default, Action? persist = null)
    {
        var outcomes = new List<ResourceOutcome>();
        var ready = new Dictionary<ResourceEntry, (string Target, string Source)>();
        ManifestPlan plan;
        try { plan = new ManifestPlan(manifest, _targetRoots, outcomes); }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            if (outcomes.Count == 0) outcomes.Add(new("manifest", "", null, ex.Message, true));
            return new(manifest.Id, manifest.Version, outcomes);
        }

        foreach (var resource in manifest.Resources)
        {
            ct.ThrowIfCancellationRequested();
            var target = "";
            try
            {
                target = plan.Target(resource);
                if (VerifyFile(resource, target) is null)
                { ready.Add(resource, (target, target)); continue; }
                var source = target + ".pending";
                if (!File.Exists(source) || VerifyFile(resource, source) is not null)
                {
                    source = FeedValidation.UnderRoot(_stagingDir, manifest.Id + "/" + manifest.Version + "/" + resource.Filename);
                    if (VerifyFile(resource, source) is not null)
                    {
                        _log?.Invoke("Debug", $"download {manifest.Id} {resource.Url}");
                        // The feed may send no more than the manifest states. A longer body is refused while it arrives.
                        try { await _feed.DownloadToAsync(resource.Url, source, resource.Size, ct); }
                        catch (InvalidDataException)
                        {
                            _log?.Invoke("Warning", $"verification refused {manifest.Id}/{resource.Filename}: size mismatch");
                            outcomes.Add(new(resource.Filename, target, null, "size mismatch", true));
                            continue;
                        }
                    }
                    else _log?.Invoke("Debug", $"reuse verified staging for {manifest.Id}/{resource.Filename}");
                }
                var error = VerifyFile(resource, source);
                if (error is not null)
                {
                    _log?.Invoke("Warning", $"verification refused {manifest.Id}/{resource.Filename}: {error}");
                    outcomes.Add(new(resource.Filename, target, null, error, true));
                }
                else
                { _log?.Invoke("Debug", $"verified {manifest.Id}/{resource.Filename}"); ready.Add(resource, (target, source)); }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { outcomes.Add(new(resource.Filename, target, null, ex.Message)); }
        }
        if (outcomes.Count > 0) return new(manifest.Id, manifest.Version, outcomes);

        state.InProgress[manifest.Id] = manifest.Version;
        persist?.Invoke(); // journal intent before the first target changes
        var result = plan.Apply(_updater, (resource, _) => ready[resource].Source, VerifyFile, ct, log: _log);
        if (result.AllApplied && result.Resources.Count == manifest.Resources.Count)
        {
            state.Packages[manifest.Id] = new PackageState
            {
                Version = manifest.Version,
                InstalledAt = nowIso,
                Resources = ready.Select(r => new ResourceState { Filename = r.Key.Filename, Target = r.Value.Target, Sha256 = r.Key.Sha256 }).ToList()
            };
            state.InProgress.Remove(manifest.Id);
        }
        persist?.Invoke();
        return result;
    }
}
