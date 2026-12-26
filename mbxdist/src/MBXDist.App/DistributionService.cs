using System.Text.Json;
using MBXDist.Core.Apply;
using MBXDist.Core.Diff;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.Orchestration;
using MBXDist.Core.State;
using MBXDist.Core.Verify;
using MBXDist.Core.Versioning;
namespace MBXDist.App;

public sealed class VerificationException(string message) : Exception(message);
public sealed record Inspection(string Id, string? InstalledVersion, string RecommendedVersion, string Status, string? Detail = null);

/// <summary>One command invocation. Embedded metadata and signature policy remain the trust authority.</summary>
public sealed partial class DistributionService
{
    private readonly Catalog _catalog;
    private readonly Func<string, Manifest> _manifest;
    private readonly ISignatureCheck _signature;
    private readonly PinnedThumbprintPolicy _policy;
    private static readonly HttpClient FeedHttp = new(new UpdateSources.Handler(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = UpdateSources.Ppe is null
    }))
    {
        DefaultRequestHeaders = { UserAgent = { AppInfo.UserAgent } }
    };
    private readonly Func<string, IFeedClient> _client;
    public DistributionService(Catalog catalog, Func<string, Manifest> manifest, ISignatureCheck signature, PinnedThumbprintPolicy policy,
        Func<string, IFeedClient>? client = null)
    {
        _catalog = catalog;
        _manifest = id =>
        {
            var result = manifest(id);
            var entry = catalog.Packages.Single(p => p.Id == id);
            if (result.Id != entry.Id || result.Version != entry.Version) throw new InvalidDataException("catalog/manifest identity or version mismatch");
            return result;
        };
        _signature = signature; _policy = policy; _client = client ?? (url => new HttpFeedClient(url, FeedHttp));
    }

    private readonly ReleaseIndex? _releases;
    private ReleaseChannel _channel;
    public DistributionService(ReleaseIndex releases, ISignatureCheck signature, PinnedThumbprintPolicy policy, Func<string, IFeedClient>? client = null)
        : this(new Catalog(), _ => throw new InvalidOperationException(), signature, policy, client) { _releases = releases; }

    public async Task<DistributionResult> RunAsync(CliOptions options, string[] originalArgs, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        // One invocation owns its selected catalog; concurrent callers never mutate service fields.
        if (options.Verb is "version" or "help")
            return await ExecuteAsync(options, originalArgs, progress, ct);
        var state = options.Verb == "validate-feed" ? new LocalState() : new StateStore(options.Config).Load();
        if (state.Replication is { } local)
        {
            if (options.Verb == "status")
            {
                var status = new { state.Packages, state.TargetRoots, state.Replication };
                return new(0, status, JsonSerializer.Serialize(status, FeedJson.Options), state.Channel);
            }
            if (options.Verb is "verify" or "repair")
            {
                if (options.Words.Any(id => id != CoreId))
                    throw new ArgumentException("Verify or repair the recorded replication as a unit.");
                if (options.Verb == "verify" || options.DryRun)
                    return InspectReplication(options.Config, state, local, options.DryRun);
                // An elevated run shares its state file with programs that are not elevated. A command has no
                // review to show the pending folder record in, so it does not place that record's files.
                if (InstallerPresenter.ResumeNeedsReview(local, Elevated))
                {
                    const string refused = "This run has administrator rights and the pending update comes from a folder, so repair does not finish it. Open MBXDist, review the update and click Finish update, or run repair without administrator rights.";
                    progress?.Report(new("Warning", refused));
                    System.Diagnostics.Trace.TraceWarning("Elevated repair refused. The pending update is from {0}.", local.Folder);
                    throw new InvalidOperationException(refused);
                }
                return await ReplicateAsync(options.Config, null, progress, ct, repair: true);
            }
            GuardLocalSource(options, local);
        }
        if (_releases is null || (_releases.Channels.Count == 0 && options.Verb is "init" or "status"))
            return await ExecuteAsync(options, originalArgs, progress, ct);
        var channel = options.Verb is "verify" or "repair" ? state.PendingChannel ?? state.Channel : options.Channel ?? state.PendingChannel ?? state.Channel;
        var catalog = _releases.LoadCatalog(channel);
        if (options.Verb is "verify" or "repair")
            catalog = new Catalog { Packages = catalog.Packages.Select(p => new CatalogEntry { Id = p.Id, Version = state.Packages.TryGetValue(p.Id, out var installed) ? installed.Version : p.Version }).ToList() };
        Manifest ManifestOf(string id)
        {
            try { return _releases.LoadManifest(id, catalog.Packages.Single(p => p.Id == id).Version); }
            catch (InvalidDataException ex) when (options.Verb is "verify" or "repair") { throw new VerificationException(ex.Message); }
        }
        var selected = new DistributionService(catalog, ManifestOf, _signature, _policy, _client);
        selected._channel = channel;
        return await selected.ExecuteAsync(options, originalArgs, progress, ct);
    }

    private static void GuardLocalSource(CliOptions options, ReplicationState local)
    {
        if (options.Verb == "list" || options.Verb == "check" && options.Channel is not null) return;
        if (!local.Pending && options.Verb == "update" && options.Channel is not null && options.SwitchChannel) return;
        throw new InvalidOperationException(local.Pending
            ? "A local replication is pending. Use repair or open MBXDist to review it."
            : $"This installation follows {local.Name}. Open MBXDist to replicate or select a published --channel explicitly and use --switch-channel for updates.");
    }

    private static string Fingerprint(string config)
    {
        var state = new StateStore(config).Load();
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, FeedJson.Options))));
    }
    private static string[] Arguments(InstallRequest request, bool dryRun)
    {
        var args = new List<string> { "update", request.PackageId, "--channel", request.Channel.ToString().ToLowerInvariant(), "--destination", request.Destination, "--config", request.Config, "--no-self-update" };
        if (request.SwitchChannel) args.Add("--switch-channel");
        if (dryRun) args.Add("--dry-run");
        return args.ToArray();
    }
    public async Task<InstallPlan> PlanAsync(InstallRequest request, CancellationToken ct = default)
    {
        if (_releases is null) throw new InvalidOperationException("a release index is required");
        var fingerprint = Fingerprint(request.Config);
        var args = Arguments(request, true);
        var preview = await RunAsync(CliOptions.Parse(args), args, ct: ct);
        if (fingerprint != Fingerprint(request.Config)) throw new IOException("installation state changed; review it again");
        var state = new StateStore(request.Config).Load();
        var target = _releases.LoadCatalog(request.Channel).Packages.Single(p => p.Id == request.PackageId).Version;
        return new(request, state.Packages.GetValueOrDefault(request.PackageId)?.Version, target, fingerprint, ((InstallPreview)preview.Value).Packages.Count > 0);
    }
    public async Task<DistributionResult> ApplyAsync(InstallPlan plan, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        // ExecuteAsync checks this again under the config lock.
        var args = Arguments(plan.Request, false);
        var options = CliOptions.Parse(args);
        options.ExpectedState = plan.StateFingerprint;
        return await RunAsync(options, args, progress, ct);
    }

    private async Task<DistributionResult> ExecuteAsync(CliOptions options, string[] originalArgs, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var store = new StateStore(options.Config);
        var directory = Path.GetDirectoryName(options.Config)!;
        // Every config owns its staging and diagnostics, even when two configs share a directory.
        var working = options.Config + ".work";
        void Log(string level, string message)
        {
            if (options.DryRun) return;
            progress?.Report(new(level, message));
            try
            {
                Directory.CreateDirectory(working);
                var path = Path.Combine(working, "operations.jsonl");
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Move(path, path + ".previous", true);
                File.AppendAllText(path, JsonSerializer.Serialize(new { timestamp = DateTime.UtcNow, level, message }) + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        DistributionResult Output(int code, object value, string? text = null) => new(code, value, text ?? JsonSerializer.Serialize(value, FeedJson.Options), _channel);
        foreach (var id in options.Verb is "init" ? Enumerable.Empty<string>() : options.Words)
            if (!_catalog.Packages.Any(p => p.Id == id)) throw new ArgumentException($"unknown package '{id}'");

        switch (options.Verb)
        {
            case "version": return Output(0, new { version = AppInfo.Version }, $"MBXDist {AppInfo.Version}");
            case "help":
                return Output(0, new { commands = new[] { "gui", "check", "update [id...]", "verify [id...]", "repair [id...]", "status", "list", "init <root> <absolute-path>", "version", "validate-feed --feed-root <path>" } },
                "MBXDist: gui | check | update [id...] | verify [id...] | repair [id...] | status | list | init <root> <absolute-path> | version\nOptions: --channel stable|preview --switch-channel --destination <folder> --config <state-file> | --ppe (signed local test configuration) --json --yes --no-self-update --dry-run\nUpdate without IDs updates installed packages only; select an ID to install it. Dry-run never changes files.");
            case "list": return Output(0, new { channel = _channel, packages = _catalog.Packages }, string.Join(Environment.NewLine, _catalog.Packages.Select(p => $"{p.Id}  {p.Version}")));
            case "validate-feed":
                try
                {
                    FeedValidation.Catalog(_catalog, _manifest);
                    var feedClient = new HttpFeedClient(options.Feed, FeedHttp);
                    var verifier = new UpdateService(feedClient, _signature, _policy, new Updater(), working, new Dictionary<string, string>());
                    foreach (var package in _catalog.Packages)
                        foreach (var resource in _manifest(package.Id).Resources)
                        {
                            var error = verifier.VerifyFile(resource, FeedValidation.UnderRoot(options.FeedRoot!, resource.Url));
                            if (error is not null) throw new InvalidDataException($"{package.Id}/{resource.Filename}: {error}");
                        }
                    return Output(0, new { valid = true }, "Feed verified.");
                }
                catch (Exception ex) { throw new VerificationException(ex.Message); }
        }

        // Dry-run bypasses all locks, identity writes, diagnostics and self-update.
        if (!options.DryRun && !options.NoSelfUpdate && options.Verb is "check" or "update" or "ux")
        {
            if (IsStandalone()) // only the published carrier can replace itself
            {
                using var ownLock = new FileStream(Environment.ProcessPath + ".update-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                SelfSwap.Cleanup(Environment.ProcessPath!);
                var transport = _client(options.InstallerFeed);
                try
                {
                    var updater = new SelfUpdater(transport, _signature, _policy, UpdateSources.Current.InstallerMarker);
                    var result = await updater.CheckAndStageAsync(AppInfo.Version, Path.Combine(working, "self"), ct);
                    Log("Debug", $"self-update: {result.Status}; {result.Error}");
                    if (result.Status == SelfUpdateStatus.VerifyFailed) throw new VerificationException(result.Error!);
                    if (result.Status == SelfUpdateStatus.Staged)
                    {
                        progress?.Report(new("Information", $"Updating MBXDist to {result.LatestVersion}..."));
                        try
                        {
                            // The staged file is checked again while the swap holds it, so the file that starts is the one that passed.
                            return new DistributionResult(await SelfSwap.RunAsync(result.StagedPath!, Environment.ProcessPath!,
                                originalArgs.Concat(new[] { "--no-self-update" }),
                                path => updater.Verify(path, result.LatestVersion!)), new { handedOff = true }, "", _channel, true);
                        }
                        catch (VerificationException ex)
                        {
                            Log("Warning", $"self-update: refused; {ex.Message}");
                            throw;
                        }
                    }
                }
                finally { (transport as IDisposable)?.Dispose(); }
            }
        }

        // The window checks only for a client handoff before applying a reviewed public plan.
        // Saving client state here would invalidate that plan on the very first installation.
        if (options.Verb == "check" && originalArgs.FirstOrDefault() == "gui")
            return Output(0, new { handedOff = false }, "");

        using var stateLock = options.DryRun ? null : store.AcquireLock();
        var state = store.Load();
        if (state.Replication is { } local) GuardLocalSource(options, local);
        if (options.ExpectedState is not null && options.ExpectedState != Fingerprint(options.Config))
            throw new IOException("installation state changed; review the new plan before installing");
        if (options.Channel is null && (state.PendingChannel ?? state.Channel) != _channel)
            throw new InvalidDataException("channel changed while planning; retry the operation");
        if (state.PendingChannel is not null && state.PendingChannel != _channel && options.Verb is "update" or "repair")
            throw new InvalidDataException($"finish the interrupted {state.PendingChannel} operation before switching channels");
        bool switching = (options.SwitchChannel && (state.Channel != _channel || state.Replication is not null)) || (state.PendingSwitch && state.PendingChannel == _channel);
        if (options.Destination is not null)
        {
            var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Destination));
            FeedValidation.UnderRoot(destination, "mb_MBXHub.dll");
            if ((state.Packages.Count > 0 || state.InProgress.Count > 0) && state.TargetRoots.TryGetValue("musicbee-plugins", out var existing)
                && !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(existing)), destination, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("this config already owns an installation in another folder; use a separate config for a new installation");
            state.TargetRoots["musicbee-plugins"] = destination;
        }
        if (!options.DryRun)
        { StateStore.EnsureClientId(state); store.Save(state); Log("Information", $"{options.Verb} channel={_channel} client={state.ClientId}"); }
        var network = _client(options.Feed);
        try
        {
            var service = new UpdateService(network, _signature, _policy, new Updater(), Path.Combine(working, "staging"), state.TargetRoots, Log);
            switch (options.Verb)
            {
                case "status": return Output(0, new { state.Packages, state.InProgress, state.TargetRoots, channel = state.Channel, state.PendingChannel });
                case "init":
                    if (options.Words.Count == 2)
                    {
                        FeedValidation.Name(options.Words[0]);
                        if (!Path.IsPathFullyQualified(options.Words[1])) throw new ArgumentException("install path must be absolute");
                        state.TargetRoots[options.Words[0]] = Path.GetFullPath(options.Words[1]); store.Save(state);
                    }
                    return Output(0, state.TargetRoots);
                case "check":
                case "ux":
                    var inspections = Inspect(state, service);
                    bool actionable = inspections.Any(p => p.Status is "updateAvailable" or "corrupt" or "pending");
                    return Output(actionable ? 10 : 0, new { packages = inspections, channel = _channel }, string.Join(Environment.NewLine, inspections.Select(p => $"{p.Id}: {p.Status} {p.Detail}")));
                case "verify":
                    var checks = VerifySelected(options.Words, state, service);
                    int verifyCode = checks.Any(p => p.Status != "verified") ? 30 : 0;
                    return Output(verifyCode, new { packages = checks }, string.Join(Environment.NewLine, checks.Select(p => $"{p.Id}: {p.Status} {p.Detail}")));
            }

            bool repair = options.Verb == "repair";
            var selected = options.Words.Count > 0 ? options.Words.Distinct().ToList()
                : _catalog.Packages.Where(p => state.Packages.ContainsKey(p.Id) || state.InProgress.ContainsKey(p.Id)).Select(p => p.Id).ToList();
            // Walk the full trusted graph before pruning packages whose own files are healthy.
            var roots = new List<string>();
            foreach (var id in selected)
            {
                var manifest = _manifest(id);
                if (state.InProgress.TryGetValue(id, out var pendingVersion) && pendingVersion != manifest.Version)
                    throw new InvalidDataException($"{id}: interrupted version {pendingVersion} is not in this client's trusted metadata");
                if (state.Packages.TryGetValue(id, out var installed))
                {
                    int comparison = PackageVersion.Parse(installed.Version).CompareTo(PackageVersion.Parse(manifest.Version));
                    if (repair && comparison != 0) throw new VerificationException($"{id}: trusted metadata for installed version {installed.Version} is unavailable; use update for a newer recommendation");
                    if (comparison > 0 && !switching) continue;
                }
                else if (repair) throw new InvalidDataException($"{id} is not recorded as installed; use update <id>");
                roots.Add(id);
            }
            var graph = new DependencyResolver(_manifest).ResolveClosure(roots, new LocalState());
            var order = new List<string>();
            foreach (var id in graph)
            {
                var manifest = _manifest(id);
                if (state.InProgress.TryGetValue(id, out var pendingVersion) && pendingVersion != manifest.Version)
                    throw new InvalidDataException($"{id}: interrupted version {pendingVersion} is not in this client's trusted metadata");
                if (state.Packages.TryGetValue(id, out var installed))
                {
                    int comparison = PackageVersion.Parse(installed.Version).CompareTo(PackageVersion.Parse(manifest.Version));
                    if ((comparison > 0 && !switching) || (repair && comparison != 0))
                        throw new VerificationException($"{id}: trusted metadata for installed dependency version {installed.Version} is unavailable");
                }
                try { FeedValidation.Manifest(manifest); }
                catch (Exception ex) { throw new VerificationException($"{id}: {ex.Message}"); }
                if (!state.Packages.TryGetValue(id, out installed) || installed.Version != manifest.Version
                    || state.InProgress.ContainsKey(id) || CheckManifest(manifest, service) is not null) order.Add(id);
            }
            var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Reserve(string owner, string target)
            {
                foreach (var path in new[] { Path.GetFullPath(target), Path.GetFullPath(target) + ".pending" })
                {
                    if (owners.TryGetValue(path, out var existing) && existing != owner)
                        throw new InvalidDataException($"packages '{owner}' and '{existing}' have overlapping install targets");
                    owners[path] = owner;
                }
            }
            // Recorded paths reserve ownership only; they never authorize installation or verification.
            foreach (var installed in state.Packages)
                foreach (var resource in installed.Value.Resources) Reserve(installed.Key, resource.Target);
            foreach (var id in state.InProgress.Keys.Union(graph))
            {
                var manifest = _manifest(id);
                if (state.InProgress.TryGetValue(id, out var pendingVersion) && pendingVersion != manifest.Version)
                    throw new InvalidDataException($"{id}: interrupted version {pendingVersion} is not in this client's trusted metadata");
                var packageTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var resource in manifest.Resources)
                {
                    var target = service.ResolveTarget(resource);
                    if (!packageTargets.Add(target) || !packageTargets.Add(target + ".pending"))
                        throw new InvalidDataException($"{id}: resources overlap target or pending paths");
                    Reserve(id, target);
                }
            }
            if (state.Replication is not null)
            {
                if (!graph.Contains(CoreId)) throw new InvalidDataException("Select the core package to switch to a public channel.");
                if (!order.Contains(CoreId)) order.Add(CoreId);
                CheckPublicSwitch(state.Replication);
            }
            bool coreSwitch = graph.Contains(CoreId) && (switching || options.SwitchChannel);
            if (graph.Contains(CoreId) && !coreSwitch && state.InstalledChannel() is { } current && current != _channel)
                throw new InvalidDataException($"This installation follows {current}. Use --switch-channel to change Hub channels.");
            using var destinationLocks = options.DryRun ? null : AcquireDestinationLocks(owners.Keys);
            if (coreSwitch) CheckCatalogSwitch(state, service);
            if (options.DryRun) return Output(0, new InstallPreview(true, order, _channel), order.Count == 0 ? "No changes." : "Would apply: " + string.Join(", ", order));
            // Another config may have changed files since inspection. Recompute under destination locks.
            order = graph.Where(id => !state.Packages.TryGetValue(id, out var installed) || installed.Version != _manifest(id).Version
                || state.InProgress.ContainsKey(id) || CheckManifest(_manifest(id), service) is not null).ToList();
            if (state.Replication is { } previous)
            {
                CheckPublicSwitch(previous);
                state.Replication = null;
            }
            state.PendingChannel = _channel;
            state.PendingSwitch = switching || coreSwitch;
            // Journal the complete intended operation before the first package can change.
            foreach (var id in order) state.InProgress[id] = _manifest(id).Version;
            store.Save(state);
            var results = new List<PackageUpdateResult>();
            var blocked = new HashSet<string>();
            foreach (var id in graph)
            {
                var manifest = _manifest(id);
                var failedDependency = manifest.Dependencies.FirstOrDefault(dep => blocked.Contains(dep.Id) || state.InProgress.ContainsKey(dep.Id)
                    || !state.Packages.TryGetValue(dep.Id, out var package) || !PackageVersion.Parse(package.Version).Satisfies(PackageVersion.Parse(dep.MinVersion)));
                if (failedDependency is not null)
                {
                    blocked.Add(id); results.Add(new(id, manifest.Version, new[] { new ResourceOutcome("dependency", "", null, $"required package '{failedDependency.Id}' is not available") })); continue;
                }
                if (!order.Contains(id)) continue;
                var result = await service.ApplyPackageAsync(manifest, state, DateTime.UtcNow.ToString("o"), ct: ct, persist: () => store.Save(state));
                results.Add(result); if (!result.AllApplied) blocked.Add(id);
            }
            int exit = results.Any(p => p.Resources.Any(r => r.VerificationFailed)) ? 30 : results.Any(p => p.AnyFailed) ? 1 : results.Any(p => p.AnyPending) ? 20 : 0;
            if (exit == 0 && state.InProgress.Count == 0)
            {
                if (order.Count > 0 || switching) state.Channel = _channel;
                if (coreSwitch) state.LiveChannel = _channel;
                state.PendingChannel = null;
                state.PendingSwitch = false;
                store.Save(state);
            }
            Log(exit == 0 ? "Information" : "Warning", $"{options.Verb} exit={exit}");
            return Output(exit, new { packages = results, channel = _channel }, results.Count == 0 ? "No changes." : string.Join(Environment.NewLine, results.SelectMany(p => p.Resources.Select(r => $"{p.Id}/{r.Filename}: {r.Error ?? r.Applied?.ToString()}"))));
        }
        catch (Exception ex) { Log("Error", ex.Message); throw; }
        finally { (network as IDisposable)?.Dispose(); }
    }


    // The embedded catalog has no build stamp. An equal version is safe only for the exact published files.
    private void CheckCatalogSwitch(LocalState state, UpdateService service)
    {
        var manifest = _manifest(CoreId);
        var offered = PackageVersion.Parse(manifest.Version);
        if (state.Packages.TryGetValue(CoreId, out var prior) && offered.CompareTo(PackageVersion.Parse(prior.Version)) < 0)
            throw new VerificationException($"{_channel} {manifest.Version} is older than the installed MBXHub {prior.Version}.");

        foreach (string id in new[] { "hub", "shell" })
        {
            var name = SourceComponent.FileNameFor(id);
            var resource = manifest.Resources.SingleOrDefault(r => string.Equals(r.Filename, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new VerificationException($"The {_channel} catalog is missing {name}.");
            var path = service.ResolveTarget(resource);
            if (File.Exists(path + ".pending") && (!state.InProgress.ContainsKey(CoreId) || service.VerifyFile(resource, path + ".pending") is not null))
                throw new VerificationException($"Resolve the pending copy of {name} before switching channels.");
            if (service.VerifyFile(resource, path) is null) continue;
            var actual = ReadOnlineDestination(id, path);
            if (actual is null && prior is null && state.InstalledChannel() is null) continue;
            if (actual is null || offered.CompareTo(PackageVersion.Parse(actual.Version)) <= 0)
                throw new VerificationException($"Cannot confirm {_channel} offers the same or a newer {name}. Use Check online to compare builds.");
        }
    }

    private sealed class HeldLocks(List<FileStream> streams) : IDisposable
    { public void Dispose() { foreach (var stream in streams) stream.Dispose(); } }
    internal static IDisposable AcquireDestinationLocks(IEnumerable<string> targets)
    {
        var streams = new List<FileStream>();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MBXDist", "target-locks");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var target in targets.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                UpdateSources.Ppe?.RequireTarget(target);
                var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target.ToUpperInvariant())));
                streams.Add(new FileStream(Path.Combine(root, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            return new HeldLocks(streams);
        }
        catch (Exception ex)
        {
            foreach (var stream in streams) stream.Dispose();
            if (ex is VerificationException or InvalidDataException) throw;
            throw new IOException("another operation owns an installation target", ex);
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "An empty Location deliberately identifies bundled assemblies; it is never used as a filesystem path.")]
    private static bool IsStandalone() => string.IsNullOrEmpty(typeof(AppInfo).Assembly.Location);

    private string? CheckManifest(Manifest manifest, UpdateService service)
    {
        try
        {
            FeedValidation.Manifest(manifest);
            foreach (var resource in manifest.Resources)
            { var error = service.VerifyFile(resource, service.ResolveTarget(resource)); if (error is not null) return $"{resource.Filename}: {error}"; }
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }
    private List<Inspection> Inspect(LocalState state, UpdateService service) => _catalog.Packages.Select(entry =>
    {
        state.Packages.TryGetValue(entry.Id, out var installed);
        string status = installed is null ? "missing" : PackageVersion.Parse(installed.Version).CompareTo(PackageVersion.Parse(entry.Version)) switch
        { < 0 => "updateAvailable", > 0 => "ahead", _ => "upToDate" };
        string? detail = null;
        if (state.InProgress.ContainsKey(entry.Id)) status = "pending";
        else if (status == "upToDate" && (detail = CheckManifest(_manifest(entry.Id), service)) is not null) status = "corrupt";
        return new Inspection(entry.Id, installed?.Version, entry.Version, status, detail);
    }).ToList();
    private List<Inspection> VerifySelected(List<string> selected, LocalState state, UpdateService service)
    {
        // A package whose install or update never finished is checked with the installed ones: it fails the verify.
        var ids = selected.Count > 0 ? selected : state.Packages.Keys.Union(state.InProgress.Keys).ToList();
        const string unfinished = "package has an interrupted or pending update";
        return ids.Select(id =>
        {
            state.Packages.TryGetValue(id, out var installed);
            bool pending = state.InProgress.ContainsKey(id);
            if (!_catalog.Packages.Any(p => p.Id == id))
                return new Inspection(id, installed?.Version, "", pending ? "pending" : "unavailable",
                    pending ? unfinished + "; the package is not in this client's catalog" : "package not in this client's catalog");
            var manifest = _manifest(id);
            if (installed is null) return new Inspection(id, null, manifest.Version, pending ? "pending" : "missing", pending ? unfinished : null);
            if (installed.Version != manifest.Version) return new Inspection(id, installed.Version, manifest.Version, "unavailable", "trusted metadata for installed version unavailable");
            var error = CheckManifest(manifest, service);
            if (pending) error = unfinished;
            return new Inspection(id, installed.Version, manifest.Version, error is null ? "verified" : "corrupt", error);
        }).ToList();
    }
}
