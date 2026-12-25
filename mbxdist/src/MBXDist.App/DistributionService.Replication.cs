using System.Text.Json;
using MBXDist.Core.Apply;
using MBXDist.Core.Diff;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.Orchestration;
using MBXDist.Core.State;
using MBXDist.Core.Verify;
using MBXDist.Platform.Windows;

namespace MBXDist.App;

public sealed partial class DistributionService
{
    private const string RootId = "musicbee-plugins";
    private const string CoreId = "halrad.mbxhub.core";

    // Tests supply fixture identities without requiring the signing token.
    internal Func<string, string, SourceComponent>? FixtureReader { private get; init; }

    // Whether this run has administrator rights. Tests set it; nothing else does.
    internal bool Elevated { private get; init; } = Environment.IsPrivilegedProcess;

    // Files from another Hub must be signed. Files from the user's own folder are taken as they are.
    private SourceComponent Read(string id, string path, ReplicationState intent)
    {
        if (FixtureReader is { } reader) return reader(id, path);
        var identity = new ComponentIdentity(_signature, _policy);
        return intent.Folder is not null ? identity.ReadFromFolder(id, path) : identity.Read(id, path);
    }

    private SourceComponent ReadInstalled(string id, string path)
        => FixtureReader?.Invoke(id, path) ?? new ComponentIdentity(_signature, _policy).ReadInstalled(id, path);

    // A peer offers bytes. Only the receiver turns the selected roles into an installation manifest.
    private sealed class ReplicationPackage
    {
        private readonly ReplicationState _intent;
        private readonly Dictionary<string, ResourceEntry> _entries;
        public ManifestPlan Plan { get; }

        public ReplicationPackage(ReplicationState intent)
        {
            _intent = intent;
            var inventory = new SourceInventory(intent.HubId ?? "folder", intent.Name, intent.SnapshotId, intent.Components);
            inventory.ValidateParts(intent.Folder is not null);
            intent.Folders.Validate();
            if (!Directory.Exists(intent.Destination))
                throw new DirectoryNotFoundException("The installation folder is no longer available.");

            _entries = new();
            Plan = null!;
            if (intent.Components.Count == 0) return; // Nothing to place. Only the target paths are needed.
            var manifest = (intent.Folders.Layout ?? InstallManifest.Default).Bind(intent.Components);
            _entries = manifest.Resources.ToDictionary(r => r.Role!);
            var roots = manifest.Resources.GroupBy(r => r.Target.Root)
                .ToDictionary(group => group.Key, group => intent.FolderFor(group.First().Role!));
            Plan = new ManifestPlan(manifest, roots);
        }

        public string Target(string id)
        {
            if (_entries.TryGetValue(id, out var entry)) return Plan.Target(entry);
            // Inspect unselected files and retire previously pending components without installing them.
            var root = _intent.FolderFor(id);
            var name = SourceComponent.FileNameFor(id);
            FeedValidation.UnderRoot(root, name + ".pending");
            return FeedValidation.UnderRoot(root, name);
        }
    }

    private static void CheckOwnership(LocalState state, ReplicationState intent, ReplicationPackage packagePlan)
    {
        var root = intent.Destination;
        var folders = intent.Folders;
        if (state.PendingChannel is not null || state.InProgress.Count > 0)
            throw new InvalidOperationException("Finish the pending published installation first.");
        if ((state.Replication is not null || state.Packages.Count != 0)
            && state.TargetRoots.TryGetValue(RootId, out var existing)
            && !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(existing)), root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This config already owns another installation folder.");
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var source = intent.Folder is null ? null : new FolderSource(intent.Folder, folders.Layout);
        if (state.Replication is { Pending: true } old && old.Components.Any(file =>
            !string.Equals(old.FolderFor(file.Id), folders.For(root, file.Id), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Finish the pending files before changing component destinations.");
        foreach (var file in intent.Components)
        {
            var folder = intent.FolderFor(file.Id);
            var path = packagePlan.Target(file.Id);
            if (source?.IsSourcePath(file.Id, path) == true)
                throw new InvalidDataException($"Choose a different destination for {file.FileName}. This is the source file.");
            if (!Directory.Exists(folder))
            {
                // Only a default tools subfolder may be created at installation time.
                var layout = folders.Layout ?? InstallManifest.Default;
                var defaultPath = layout.DefaultFolder(root, folders.Library, file.Id);
                if (!string.Equals(folder, defaultPath, StringComparison.OrdinalIgnoreCase) || File.Exists(folder)
                    || !layout.PeerRoles.Contains(file.Id) && folders.Library is not null && !Directory.Exists(folders.Library))
                    throw new DirectoryNotFoundException($"Destination unavailable for {file.FileName}. Check {folder}.");
            }
            reserved.Add(path);
            reserved.Add(path + ".pending");
        }
        foreach (var (package, installed) in state.Packages)
        {
            if (package == CoreId) continue;
            foreach (var entry in installed.Resources)
                if (reserved.Contains(Path.GetFullPath(entry.Target)) || reserved.Contains(Path.GetFullPath(entry.Target) + ".pending"))
                    throw new InvalidOperationException($"Another package owns this target ({package}).");
        }
    }

    // Later reads only accept the exact bytes that passed here.
    internal void VerifyFolderFiles(FolderSource source)
    {
        bool strict = source.Layout.Strict;
        System.Diagnostics.Trace.TraceInformation("Checking folder files. Strict {0}.", strict);
        source.VerifyFile = (id, path) =>
        {
            if (FixtureReader is { } reader) return (reader(id, path), null);
            var (file, found) = new ComponentIdentity(_signature, _policy).ReadOffered(id, path, folder: true, strict);
            System.Diagnostics.Trace.TraceInformation("{0}: {1}.", file.FileName, InstallerPresenter.SignatureLabel(found));
            return (file, found);
        };
    }

    // What the signature is on the copy the install would use, for the review that finishes a pending file.
    // The install takes the cached copy, then the pending file, and only one that is the recorded build.
    // A copy that is not gets no label: its signature says nothing about the file that will be installed.
    private SignatureState? PendingSignature(string config, SourceComponent file, string target, ReplicationState intent)
    {
        if (FixtureReader is not null) return null;
        foreach (var copy in new[] { CachePath(config, file), target + ".pending" })
        {
            if (!File.Exists(copy)) continue;
            try
            {
                if (Read(file.Id, copy, intent) == file) return _policy.Describe(_signature.Check(copy));
                System.Diagnostics.Trace.TraceWarning("{0} is not the recorded build of {1}. Its signature is not shown.", copy, file.FileName);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                System.Diagnostics.Trace.TraceWarning("Cannot read {0}. Its signature is not shown. {1}", copy, ex.Message);
            }
        }
        return null;
    }

    public ReplicationPlan PlanReplication(string config, string destination, IReplicationSource source,
        SourceInventory inventory, bool cast, bool go, ComponentFolders? folders = null, bool trueDat = false, bool diffyCat = false)
        => PlanReplication(config, destination, source, inventory, cast, go, folders, trueDat, diffyCat, null);

    // What stays recorded from the saved installation when the next update leaves a file out. A file that is
    // gone from its folder is dropped. One from an update that never finished counts only if it is in place.
    private List<KeptFile> KeptAfter(ReplicationState? saved, List<SourceComponent> chosen)
    {
        var kept = new List<KeptFile>();
        if (saved is null) return kept;
        var earlier = saved.Components.Select(file => (Entry: new KeptFile(file, saved.FolderFor(file.Id)), Proven: !saved.Pending))
            .Concat(saved.Kept.Select(entry => (Entry: entry, Proven: true)));
        foreach (var (entry, proven) in earlier)
        {
            if (chosen.Any(file => file.Id == entry.File.Id)) continue;
            bool there = false;
            try { there = File.Exists(entry.Path) && (proven || ReadInstalled(entry.File.Id, entry.Path) == entry.File); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                System.Diagnostics.Trace.TraceWarning("Cannot read {0}. {1}", entry.Path, ex.Message);
            }
            if (there) kept.Add(entry);
            else System.Diagnostics.Trace.TraceInformation("{0} is not in this update and is not at {1}. It is no longer recorded.",
                entry.File.FileName, entry.Folder);
        }
        if (kept.Count > 0)
            System.Diagnostics.Trace.TraceInformation("Still recorded from an earlier update: {0}.", string.Join(", ", kept.Select(k => k.File.FileName)));
        return kept;
    }

    // replacePending: the saved update is set aside for this comparison. Its own pending copies are retired
    // when the new plan is applied. A pending file it did not save is left where it is.
    internal ReplicationPlan PlanReplication(string config, string destination, IReplicationSource source,
        SourceInventory inventory, bool cast, bool go, ComponentFolders? folders, bool trueDat, bool diffyCat,
        Dictionary<string, string>? excluded, bool replacePending = false)
    {
        folders ??= new();
        var layout = (source as FolderSource)?.Layout ?? folders.Layout ?? InstallManifest.Default;
        folders = folders with { Layout = layout };
        folders.Validate();
        if (excluded is not null) inventory.ValidateParts(source is FolderSource);
        else if (source is FolderSource) inventory.ValidateFolder();
        else inventory.Validate();
        // The window keeps requested options in its preferences. Record only verified files in the journal.
        if (excluded is not null)
        {
            cast &= !excluded.ContainsKey("cast");
            go &= !excluded.ContainsKey("go");
            trueDat &= inventory.Components.Any(c => layout.Group(c.Id) == "truedat" && !excluded.ContainsKey(c.Id));
            diffyCat &= inventory.Components.Any(c => c.Id == "diffycat" && !excluded.ContainsKey(c.Id));
        }
        else if (trueDat && !inventory.Components.Any(f => f.Id == "truedat") ||
            diffyCat && !inventory.Components.Any(f => f.Id == "diffycat"))
            throw new InvalidDataException("The selected tools are missing from the build.");
        if (!Path.IsPathFullyQualified(destination) || !Directory.Exists(destination))
            throw new DirectoryNotFoundException("Choose an existing Plugins folder.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var folder = (source as FolderSource)?.Root;
        if (string.Equals(root, folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose different source and destination folders.");
        string? hubId = folder is null ? inventory.HubId : null;
        var fingerprint = Fingerprint(config);
        var state = new StateStore(config).Load();
        var saved = state.Replication;
        if (excluded is not null && saved?.Pending == true && !replacePending)
            throw new InvalidOperationException("Finish the pending files before starting a new update.");
        // Every file is listed, compared, installed and verified on its own. One held file never holds another.
        bool Wanted(string id) => excluded?.ContainsKey(id) != true && layout.Group(id) switch
        {
            "hub" => true,
            "cast" => cast,
            "go" => go,
            "diffycat" => diffyCat,
            "truedat" => trueDat,
            _ => throw new InvalidDataException($"Unknown installation group for {id}.")
        };
        var chosen = inventory.Components.Where(c => Wanted(c.Id)).ToList();
        var before = new Dictionary<string, string?>();
        var intent = new ReplicationState(hubId, folder, inventory.Name, root, cast, go, inventory.SnapshotId, chosen, before, true)
        {
            Folders = folders, TrueDat = trueDat, DiffyCat = diffyCat, HubAddress = (source as PeerSource)?.Hub.Address,
            Kept = KeptAfter(saved, chosen)
        };
        if (excluded is not null)
        {
            // Check each destination before admitting the file into the operation.
            var core = chosen.Where(c => layout.Group(c.Id) == "hub").ToList();
            foreach (var file in chosen.Except(core))
            {
                var probe = intent with { Components = [.. core, file] };
                try { CheckOwnership(state, probe, new ReplicationPackage(probe)); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                {
                    excluded[file.Id] = "Check destination in Settings";
                    System.Diagnostics.Trace.TraceWarning("Cannot update {0}. {1}", file.Id, ex.Message);
                }
            }
            if (chosen.Any(c => excluded.ContainsKey(c.Id)))
                return PlanReplication(config, destination, source, inventory, cast, go, folders, trueDat, diffyCat, excluded, replacePending);
        }
        var package = new ReplicationPackage(intent);
        CheckOwnership(state, intent, package);
        var items = new List<ReplicationItem>();
        var warnings = new List<string>();
        var adopting = new List<string>();
        string? blocker = null;
        // The Hub plugin is only in use while MusicBee runs. The restart prompt closes MusicBee, the Shell and MBXGO.
        bool musicBeeRunning = FileLock.IsLocked(package.Target("hub")) || FileLock.IsLocked(package.Target("shell"));
        bool changed = saved is null || saved.HubId != hubId || saved.Folder != folder
            || saved.Cast != cast || saved.Go != go || saved.Pending || saved.TrueDat != trueDat
            || saved.DiffyCat != diffyCat;
        if (saved is not null && chosen.Any(f => !string.Equals(saved.FolderFor(f.Id), folders.For(root, f.Id), StringComparison.OrdinalIgnoreCase)))
        {
            changed = true;
            warnings.Add("The destination changed. Existing files in the old folder will be left in place.");
        }
        if (saved?.Pending == true)
            warnings.Add("Replace the unfinished operation with this selection and retire its pending copies?");
        foreach (var id in SourceComponent.Ids.Concat(chosen.Select(file => file.Id)).Distinct())
        {
            var group = layout.Group(id);
            bool independent = excluded is not null;
            var offered = inventory.Components.SingleOrDefault(x => x.Id == id);
            var selected = Wanted(id) && offered is not null;
            var file = SourceComponent.FileNameFor(id);
            string localLabel = "Absent";
            string action = offered is null ? "Unavailable" : "Keep";
            if (Wanted(id) && offered is null && saved is not null && (id == "cast" ? saved.Cast : saved.Go))
                warnings.Add($"{file} is unavailable. Keep its local copy and preference?");
            try
            {
                var path = package.Target(id);
                var installed = File.Exists(path) ? ReadInstalled(id, path) : null;
                localLabel = installed?.ProductVersion ?? "Absent";
                if (selected)
                {
                    before[id] = installed?.Sha256;
                    var difference = BuildComparison.Compare(installed, offered,
                        installed is null ? null : File.GetLastWriteTimeUtc(path), source.ModifiedUtc(id));
                    System.Diagnostics.Trace.TraceInformation("Compared {0}. Installed {1:o}. Source {2:o}. {3}.", file,
                        installed is null ? null : File.GetLastWriteTimeUtc(path), source.ModifiedUtc(id), difference);
                    if (id == "diffycat" && difference != BuildChange.Identical
                        && source is FolderSource { DiffyCatNotice: { } notice }) warnings.Add(notice);
                    action = difference switch
                    {
                        BuildChange.Absent => "Install",
                        BuildChange.Identical => "Up to date",
                        BuildChange.Newer => "Update",
                        BuildChange.Older => "Downgrade",
                        BuildChange.Conflict => "Conflicting build",
                        _ => "Replace"
                    };
                    if (independent && difference is (BuildChange.Older or BuildChange.Different or BuildChange.Conflict))
                    {
                        // The same build can differ only by its signature. Keep the installed copy.
                        excluded![id] = difference != BuildChange.Older ? "Cannot confirm a newer build"
                            : installed!.ProductVersion == offered!.ProductVersion ? "Up to date" : "Installed version is newer";
                        continue;
                    }
                    if (difference == BuildChange.Conflict)
                        blocker = $"{file} has conflicting build metadata or bytes. Choose another build.";
                    if (difference is BuildChange.Older or BuildChange.Different)
                        warnings.Add($"Replace {file} {localLabel} with {offered!.ProductVersion}?");
                    if (installed is not null && saved?.Components.Any(c => c.Id == id && c.Sha256 == installed.Sha256) != true)
                        adopting.Add(file);
                    if (File.Exists(path + ".pending"))
                    {
                        var pending = Read(id, path + ".pending", intent);
                        // A copy the saved update staged is retired or reused when that update is replaced.
                        if (independent && !(replacePending && saved?.Pending == true && saved.Components.Contains(pending)))
                        {
                            excluded![id] = "Pending file needs attention";
                            continue;
                        }
                        if (saved?.Pending != true || !saved.Components.Contains(pending))
                            blocker = $"An unrecognized pending file exists for {file}. Resolve it first.";
                    }
                    if (difference != BuildChange.Identical)
                    {
                        changed = true;
                        if (FileLock.IsLocked(path))
                        {
                            // Files in this Plugins folder are released by the MusicBee and Shell restart.
                            var restartFrees = (group is "hub" or "cast" || group == "go" && musicBeeRunning) && string.Equals(Path.TrimEndingDirectorySeparator(
                                intent.FolderFor(id)), root, StringComparison.OrdinalIgnoreCase);
                            if (independent && !restartFrees) excluded![id] = $"Close the app using {file} and refresh";
                            else action += " (locked)";
                        }
                    }
                    if (saved?.Components.Contains(offered!) != true) changed = true;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                localLabel = "Unrecognized or in use";
                if (selected && independent)
                {
                    excluded![id] = $"Cannot verify installed {file}";
                    System.Diagnostics.Trace.TraceWarning("Cannot update {0}. {1}", id, ex.Message);
                }
                else if (selected) blocker = $"Cannot safely replace {file}. {ex.Message}";
            }
            items.Add(new(id, localLabel, offered?.ProductVersion ?? "Unavailable", action, selected,
                offered is null ? null : (source as FolderSource)?.SignatureOf(id)));
        }
        // Replan without the held files.
        if (excluded is not null && chosen.Any(c => excluded.ContainsKey(c.Id)))
            return PlanReplication(config, destination, source, inventory, cast, go, folders, trueDat, diffyCat, excluded, replacePending);
        if (adopting.Count > 0) warnings.Add($"Adopt the existing files at the locations shown? {string.Join(", ", adopting)}");
        if (fingerprint != Fingerprint(config)) throw new IOException("Installation state changed. Review it again.");
        return new(config, fingerprint, source, intent, items, changed && chosen.Count > 0,
            warnings.Count == 0 ? null : string.Join(Environment.NewLine, warnings), blocker);
    }

    private void CheckPublicSwitch(ReplicationState local)
    {
        var package = new ReplicationPackage(local);
        foreach (var file in local.Components.Where(c => c.Id is "hub" or "shell"))
        {
            var path = package.Target(file.Id);
            if (File.Exists(path + ".pending") || File.Exists(path) && Read(file.Id, path, local) != file)
                throw new VerificationException($"Resolve the changed or pending {file.FileName} before switching channels.");
        }
    }

    private DistributionResult InspectReplication(string config, LocalState state, ReplicationState intent, bool dryRun)
    {
        var package = new ReplicationPackage(intent);
        var checks = new List<Inspection>();
        foreach (var file in intent.Components)
        {
            string? error = null;
            string? installed = null;
            try
            {
                var path = package.Target(file.Id);
                var actual = File.Exists(path) ? Read(file.Id, path, intent) : null;
                installed = actual?.ProductVersion;
                if (actual != file) error = actual is null ? "Missing file" : "Installed identity or hash differs";
                if (File.Exists(path + ".pending"))
                    error = Read(file.Id, path + ".pending", intent) == file ? "Pending replacement" : "Invalid pending replacement";
                else if (intent.Pending && actual != file)
                {
                    RequireMatch(CachePath(config, file), file, intent);
                    error = "Verified copy staged for retry";
                }
            }
            catch (Exception ex) { error = ex.Message; }
            checks.Add(new(file.Id, installed, file.ProductVersion, error is null ? "verified" : "unverified", error));
        }
        // Files an earlier update installed are checked where they are. The recorded update does not hold them.
        foreach (var kept in intent.Kept)
        {
            string? error = null;
            string? installed = null;
            try
            {
                var actual = File.Exists(kept.Path) ? ReadInstalled(kept.File.Id, kept.Path) : null;
                installed = actual?.ProductVersion;
                if (actual != kept.File)
                    error = (actual is null ? "Missing file" : "Installed identity or hash differs")
                        + ". An earlier update installed it and the recorded update does not include it. Update from a build that includes it.";
            }
            catch (Exception ex) { error = ex.Message; }
            checks.Add(new(kept.File.Id, installed, kept.File.ProductVersion, error is null ? "verified" : "unverified", error));
        }
        bool changes = intent.Pending || checks.Any(x => x.Detail is not null);
        string message = string.Join(Environment.NewLine, checks.Select(c => $"{c.Id}: {c.Detail ?? c.Status}"));
        if (intent.Pending) message += Environment.NewLine + "Replication is pending.";
        if (dryRun && changes) message += Environment.NewLine + "Would attempt repair of this exact build.";
        return new(changes && !dryRun ? 30 : 0, new { dryRun, intent.Pending, components = checks }, message, state.Channel);
    }

    public Task<DistributionResult> ApplyReplicationAsync(ReplicationPlan plan, IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!plan.HasChanges || plan.Blocker is not null)
            throw new InvalidOperationException(plan.Blocker ?? "No changes to apply.");
        return ReplicateAsync(plan.Config, plan, progress, ct);
    }

    public Task<DistributionResult> ResumeReplicationAsync(string config, IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default) => ReplicateAsync(config, null, progress, ct);

    // Finish the pending record only if it is still the one the user reviewed.
    internal Task<DistributionResult> ResumeReviewedAsync(string config, ReplicationState reviewed,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
        => ReplicateAsync(config, null, progress, ct, reviewed);

    // The pending folder record as a plan, so the window can show its source and targets before finishing it.
    internal ReplicationPlan ReviewPending(string config)
    {
        var fingerprint = Fingerprint(config);
        if (new StateStore(config).Load().Replication is not { Pending: true, Folder: not null } intent)
            throw new InvalidOperationException("No local operation to resume.");
        var package = new ReplicationPackage(intent);
        var items = new List<ReplicationItem>();
        foreach (var file in intent.Components)
        {
            string installed = "Absent", action = "Replace";
            SignatureState? signature = null;
            try
            {
                var path = package.Target(file.Id);
                signature = PendingSignature(config, file, path, intent);
                var actual = File.Exists(path) ? ReadInstalled(file.Id, path) : null;
                installed = actual?.ProductVersion ?? "Absent";
                action = BuildComparison.Compare(actual, file) switch
                {
                    BuildChange.Absent => "Install",
                    BuildChange.Identical => "Up to date",
                    BuildChange.Newer => "Update",
                    BuildChange.Older => "Downgrade",
                    BuildChange.Conflict => "Conflicting build",
                    _ => "Replace"
                };
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                installed = "Unrecognized or in use";
                System.Diagnostics.Trace.TraceWarning("Cannot read the installed {0}. {1}", file.FileName, ex.Message);
            }
            items.Add(new(file.Id, installed, file.ProductVersion, action, true, signature));
        }
        System.Diagnostics.Trace.TraceInformation("Reviewing the pending update from {0}.", intent.Folder);
        return new(config, fingerprint, new FolderSource(intent.Folder, intent.Folders.Layout), intent, items, true, null, null);
    }

    // Every field a resume acts on. Only Pending differs between a reviewed plan and its saved record.
    private static bool SameRecord(ReplicationState saved, ReplicationState reviewed) =>
        saved.HubId == reviewed.HubId && saved.HubAddress == reviewed.HubAddress && saved.Folder == reviewed.Folder
        && saved.Name == reviewed.Name && saved.Destination == reviewed.Destination && saved.SnapshotId == reviewed.SnapshotId
        && saved.Cast == reviewed.Cast && saved.Go == reviewed.Go && saved.TrueDat == reviewed.TrueDat && saved.DiffyCat == reviewed.DiffyCat
        && saved.Components.SequenceEqual(reviewed.Components) && saved.Kept.SequenceEqual(reviewed.Kept)
        && saved.Previous.Count == reviewed.Previous.Count
        && saved.Previous.All(old => reviewed.Previous.TryGetValue(old.Key, out var hash) && hash == old.Value)
        && (saved.Folders with { Layout = null }) == (reviewed.Folders with { Layout = null })
        && (saved.Folders.Layout ?? InstallManifest.Default).SameLayout(reviewed.Folders.Layout ?? InstallManifest.Default);

    private static async Task<IReplicationSource> FindRecordedSource(ReplicationState intent, CancellationToken ct)
    {
        if (intent.Folder is not null) return new FolderSource(intent.Folder, intent.Folders.Layout)
            { IncludeTrueDat = intent.TrueDat, IncludeDiffyCat = intent.DiffyCat, AllowPartial = true };
        var hubs = await new HubDiscovery().DiscoverAsync(ct).ConfigureAwait(false);
        var matching = hubs.Where(h => h.HubId == intent.HubId).ToList();
        if (matching.Count != 1 || !matching[0].Advertised || matching[0].Conflict)
            throw new IOException("The original Hub is unavailable or ambiguous. Review a source in MBXDist.");
        return new PeerSource(matching[0]);
    }

    private static async Task<SourceInventory> ConfirmSource(IReplicationSource source, ReplicationState intent,
        bool requireSnapshot, CancellationToken ct)
    {
        var current = await source.ReadInventoryAsync(ct).ConfigureAwait(false);
        current.ValidateParts(source is FolderSource);
        if ((intent.HubId is not null && current.HubId != intent.HubId)
            || (requireSnapshot && current.SnapshotId != intent.SnapshotId)
            || !intent.Components.All(current.Components.Contains))
            throw new VerificationException("The source no longer offers the reviewed build. Review it again.");
        return current;
    }

    private void RequireMatch(string path, SourceComponent file, ReplicationState intent)
    {
        if (!File.Exists(path) || Read(file.Id, path, intent) != file)
            throw new VerificationException($"{file.FileName} does not match the reviewed build.");
    }

    private static string CachePath(string config, SourceComponent file)
        => FeedValidation.UnderRoot(config + ".work", $"replication/{file.Sha256}/{file.FileName}");

    private static void LogReplication(string config, IProgress<InstallProgress>? progress, string level, string message)
    {
        progress?.Report(new(level, message));
        try
        {
            var path = FeedValidation.UnderRoot(config + ".work", "operations.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Move(path, path + ".previous", true);
            File.AppendAllText(path, JsonSerializer.Serialize(new { timestamp = DateTime.UtcNow, level, message }) + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { System.Diagnostics.Trace.TraceWarning("Cannot write operation log: {0}", e.Message); }
    }

    private async Task<DistributionResult> ReplicateAsync(string config, ReplicationPlan? plan,
        IProgress<InstallProgress>? progress, CancellationToken ct, ReplicationState? reviewed = null)
    {
        var store = new StateStore(config);
        using var configLock = store.AcquireLock();
        var state = store.Load();
        if (plan is not null && Fingerprint(config) != plan.Fingerprint)
            throw new IOException("Installation state changed. Review it again.");
        var intent = plan?.Intent ?? state.Replication ?? throw new InvalidOperationException("No local operation to resume.");
        // The state file can be rewritten between a review and the resume that follows it.
        if (reviewed is not null && !SameRecord(intent, reviewed))
        {
            const string changed = "Installation state changed. Review it again.";
            LogReplication(config, progress, "Warning", changed);
            throw new IOException(changed);
        }
        var package = new ReplicationPackage(intent);
        CheckOwnership(state, intent, package);
        string PathOf(SourceComponent file) => package.Target(file.Id);
        void Log(string level, string text) => LogReplication(config, progress, level, text);
        // Superseding an operation also owns any verified .pending files from the old selection.
        var retired = plan is not null && state.Replication is { Pending: true } old
            ? old.Components.Except(intent.Components).ToArray() : Array.Empty<SourceComponent>();
        using var locks = AcquireDestinationLocks(intent.Components.Concat(retired)
            .SelectMany(f => new[] { PathOf(f), PathOf(f) + ".pending" }));
        try
        {
            Log("Information", $"{(plan is null ? "Recovering" : "Replicating")} {intent.HubId ?? "folder"} {intent.SnapshotId}");
            var source = plan?.Source;
            SourceInventory? inventory = null;
            var observed = new Dictionary<string, SourceComponent?>();
            var pending = new Dictionary<string, SourceComponent?>();
            foreach (var file in intent.Components)
            {
                ct.ThrowIfCancellationRequested();
                var path = PathOf(file);
                var actual = observed[file.Id] = File.Exists(path) ? ReadInstalled(file.Id, path) : null;
                var waiting = pending[file.Id] = File.Exists(path + ".pending") ? Read(file.Id, path + ".pending", intent) : null;
                if (waiting is not null && (state.Replication?.Pending != true || !state.Replication.Components.Contains(waiting)))
                    throw new VerificationException($"Unexpected pending file for {file.FileName}.");
                bool unchanged = actual?.Sha256 == intent.Previous[file.Id];
                if (plan is not null ? !unchanged :
                    actual is not null && actual != file && (!intent.Pending || !unchanged))
                    throw new VerificationException($"{file.FileName} changed since review. Review the destination again.");
                if (actual == file)
                {
                    Log("Debug", $"Already verified {file.FileName}.");
                    continue;
                }

                var cache = CachePath(config, file);
                bool cached = false;
                if (File.Exists(cache))
                {
                    try { RequireMatch(cache, file, intent); cached = true; }
                    catch (Exception ex) when (ex is VerificationException or InvalidDataException)
                    {
                        Log("Warning", $"Ignoring an invalid cached copy of {file.FileName}. Rechecking the exact build.");
                    }
                }
                if (!cached)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                    var temp = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        if (waiting == file) File.Copy(path + ".pending", temp);
                        else
                        {
                            source ??= await FindRecordedSource(intent, ct).ConfigureAwait(false);
                            inventory ??= await ConfirmSource(source, intent, plan is not null, ct).ConfigureAwait(false);
                            Log("Information", $"Receiving {file.FileName} {file.ProductVersion}");
                            await source.StageAsync(file.Id, inventory.SnapshotId, temp, ct).ConfigureAwait(false);
                        }
                        RequireMatch(temp, file, intent);
                        File.Move(temp, cache, overwrite: true);
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
                // The installed file keeps the date of the build, not of the installation.
                if (source?.ModifiedUtc(file.Id) is { } built) File.SetLastWriteTimeUtc(cache, built);
                Log("Debug", $"Verified {file.FileName}.");
            }

            // Reconfirm the complete selection after the last transfer. Offline recovery uses
            // the recorded identities, including when the Hub has since installed a new version.
            if (source is not null)
                await ConfirmSource(source, intent, plan is not null, ct).ConfigureAwait(false);
            void CheckDestination(SourceComponent file)
            {
                var path = PathOf(file);
                if ((File.Exists(path) ? ReadInstalled(file.Id, path) : null) != observed[file.Id]
                    || (File.Exists(path + ".pending") ? Read(file.Id, path + ".pending", intent) : null) != pending[file.Id])
                    throw new VerificationException($"Destination changed for {file.FileName}. Review again.");
            }
            foreach (var file in intent.Components)
            {
                CheckDestination(file);
                if (observed[file.Id] != file) RequireMatch(CachePath(config, file), file, intent);
            }
            ct.ThrowIfCancellationRequested();
            // Keep the old journal valid if interrupted before saving the new one. An old
            // pending file moves back into that build's private cache, never over an installed file.
            foreach (var previous in retired)
            {
                var path = PathOf(previous) + ".pending";
                if (!File.Exists(path)) continue;
                // Only a copy the old operation staged is its to retire. Any other pending file stays where it is.
                bool staged;
                try { staged = Read(previous.Id, path, state.Replication!) == previous; }
                catch (InvalidDataException) { staged = false; }
                if (!staged)
                {
                    Log("Warning", $"Left {previous.FileName}.pending in place. The unfinished update did not save it.");
                    continue;
                }
                var backup = CachePath(config, previous);
                FileLock.AtomicReplace(path, backup);
                RequireMatch(backup, previous, state.Replication!);
                pending[previous.Id] = null;
                Log("Information", $"Retired the previously pending {previous.FileName}.");
            }
            state.TargetRoots[RootId] = intent.Destination;
            StateStore.EnsureClientId(state);
            state.Replication = intent with { Pending = true };
            store.Save(state);

            DistributionResult Pending(string reason)
            {
                var message = $"{reason} The update is saved. Close the program using the file and resume the update.";
                Log("Warning", message);
                return new(20, new { pending = true, message }, message, state.Channel);
            }

            // A known lock anywhere defers the entire selection before either core file changes.
            foreach (var file in intent.Components)
                if (observed[file.Id] != file && FileLock.IsLocked(PathOf(file)))
                    return Pending($"{file.FileName} is in use.");
            // The updater consumes the staged input. Keep the verified cache for offline recovery.
            var byRole = intent.Components.ToDictionary(file => file.Id);
            var temporary = new List<string>();
            string Prepare(ResourceEntry resource, string target)
            {
                var file = byRole[resource.Role!];
                CheckDestination(file);
                if (observed[file.Id] == file) return target;
                var cache = CachePath(config, file);
                var staging = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
                temporary.Add(staging);
                File.Copy(cache, staging);
                return staging;
            }

            string? Verify(ResourceEntry resource, string path)
            {
                RequireMatch(path, byRole[resource.Role!], intent);
                return null;
            }

            try
            {
                var placement = package.Plan.Apply(new Updater(), Prepare, Verify, ct, stopOnPending: true, log: Log);
                if (placement.AnyFailed)
                    throw new VerificationException(placement.Resources.First(r => r.Error is not null).Error!);
                if (placement.AnyPending) return Pending($"{placement.Resources.Last().Filename} is pending.");
            }
            finally
            {
                foreach (var path in temporary) if (File.Exists(path)) File.Delete(path);
            }
            foreach (var file in intent.Components) RequireMatch(PathOf(file), file, intent);
            // The package record names both core files, including one this update left out.
            var core = intent.Components.Select(f => (File: f, Target: PathOf(f)))
                .Concat(intent.Kept.Select(k => (k.File, Target: k.Path)))
                .Where(f => f.File.Id is "hub" or "shell").ToList();
            if (core.Count > 0) state.Packages[CoreId] = new PackageState
            {
                Version = (core.Find(f => f.File.Id == "hub").File ?? core[0].File).Version,
                InstalledAt = DateTime.UtcNow.ToString("o"),
                Resources = core.Select(f => new ResourceState { Filename = f.File.FileName, Target = f.Target, Sha256 = f.File.Sha256 }).ToList()
            };
            state.Replication = intent with { Pending = false };
            store.Save(state);
            const string done = "Selected files installed and verified.";
            Log("Information", done);
            return new(0, new { pending = false, components = intent.Components }, done, state.Channel);
        }
        catch (InvalidDataException ex)
        {
            Log("Warning", ex.Message);
            throw new VerificationException(ex.Message);
        }
        catch (Exception ex)
        {
            Log("Error", ex.Message);
            throw;
        }
    }
}
