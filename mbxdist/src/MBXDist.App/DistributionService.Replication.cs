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

    private SourceComponent ReadLiveFile(string id, string path, string? trueDatProof)
    {
        var file = new ComponentIdentity(_signature, _policy).Read(id, path);
        LiveTrueDat.CheckHelper(file, trueDatProof);
        return file;
    }

    private SourceComponent ReadKept(KeptFile kept) =>
        kept.SourceFolder is null && kept.SourceHubId is null
            ? ReadLiveFile(kept.File.Id, kept.Path, kept.TrueDatProof)
            : ReadInstalled(kept.File.Id, kept.Path);

    // Check each file under the trust policy of the source chosen for it.
    private SourceComponent Read(string id, string path, ReplicationState intent)
    {
        if (intent.FromOnline(id)) return ReadLiveFile(id, path, intent.TrueDatProof);
        if (FixtureReader is { } reader) return reader(id, path);
        var identity = new ComponentIdentity(_signature, _policy);
        return intent.FromPackage(id) && intent.Folders.Layout?.Strict != true
            ? identity.ReadFromFolder(id, path) : identity.Read(id, path);
    }

    private SourceComponent ReadInstalled(string id, string path)
        => FixtureReader?.Invoke(id, path) ?? new ComponentIdentity(_signature, _policy).ReadInstalled(id, path);

    internal SourceComponent? ReadOnlineDestination(string id, string path) =>
        File.Exists(path) ? ReadInstalled(id, path) : null;

    internal Task<LiveChannelSource> DownloadLiveAsync(LiveRelease release, CancellationToken ct) =>
        LiveChannelSource.DownloadAsync(release, new ComponentIdentity(_signature, _policy).Read, ct);

    private static void CheckLiveChoice(LocalState state, ReleaseChannel channel, ReleaseChannel? switchFrom = null)
    {
        if (!Enum.IsDefined(channel)) throw new InvalidDataException("Unknown download channel.");
        if (state.Replication?.Pending == true || state.PendingChannel is not null || state.InProgress.Count != 0)
            throw new InvalidOperationException("Finish the saved update before choosing a download channel.");
        var current = state.InstalledChannel();
        if (switchFrom is { } previous)
        {
            if (current != previous || previous == channel)
                throw new InvalidOperationException("The update channel changed. Check again in Settings.");
        }
        else if (current is not null && current != channel)
            throw new InvalidOperationException($"This installation follows {current}. Check {current} for updates.");
    }

    // When the installed pair already matches the approved release, change only the subscription.
    internal LocalState RememberCurrentChannel(string config, LocalState reviewed, ReleaseChannel channel,
        LiveRelease? confirmedSwitch = null)
    {
        var store = new StateStore(config);
        using var stateLock = store.AcquireLock();
        var state = store.Load();
        if (InstallerPreferences.StateKey(state) != InstallerPreferences.StateKey(reviewed))
            throw new IOException("Installation state changed. Review it again.");
        var from = confirmedSwitch is null ? null : reviewed.InstalledChannel();
        CheckLiveChoice(state, channel, from);
        var root = InstallerPreferences.OwnedDestination(state)
            ?? throw new InvalidOperationException("Choose the installed MusicBee folder first.");
        if (state.LiveChannel == channel) return state;
        using var locks = confirmedSwitch is null ? null : AcquireDestinationLocks(
            new[] { "hub", "shell" }.SelectMany(id =>
            {
                var path = FeedValidation.UnderRoot(root, SourceComponent.FileNameFor(id));
                return new[] { path, path + ".pending" };
            }));
        if (confirmedSwitch is not null)
        {
            if (from is null || confirmedSwitch.Channel != channel)
                throw new InvalidOperationException("Check the requested channel again.");
            foreach (var id in new[] { "hub", "shell" })
            {
                var path = FeedValidation.UnderRoot(root, SourceComponent.FileNameFor(id));
                if (File.Exists(path + ".pending") || confirmedSwitch.Compare(ReadOnlineDestination(id, path)) != BuildChange.Identical)
                    throw new IOException("The installed Hub or Shell changed. Check the channel again.");
            }
            if (state.Replication is { LiveChannel: not null } recorded)
                state.Replication = recorded with { LiveChannel = channel };
            state.Channel = channel;
        }
        state.LiveChannel = channel;
        store.Save(state);
        LogReplication(config, null, "Information", $"Following {channel} for online updates.");
        return state;
    }

    internal ReplicationPlan PlanLive(string config, string destination, LiveChannelSource source,
        bool cast, bool go, ComponentFolders folders)
    {
        var inventory = source.Inventory;
        cast &= inventory.Components.Any(f => f.Id == "cast");
        go &= inventory.Components.Any(f => f.Id == "go");
        return PlanReplication(config, destination, source, inventory, cast, go, folders, source.IncludesTrueDat, false, new());
    }

    internal ReplicationPlan PlanComparison(string config, string destination, ThreeWaySource source, ComponentFolders folders,
        ReleaseChannel? switchFrom = null)
    {
        var files = source.Inventory.Components;
        return PlanReplication(config, destination, source, source.Inventory,
            files.Any(c => c.Id == "cast"), files.Any(c => c.Id == "go"), folders,
            files.Any(c => SourceComponent.IsTrueDat(c.Id)), files.Any(c => c.Id == "diffycat"), null, switchFrom: switchFrom);
    }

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
            inventory.ValidateParts(intent.Folder is not null || intent.LiveTrueDat);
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
        var earlier = saved.Components.Select(file => (Entry: new KeptFile(file, saved.FolderFor(file.Id))
        {
            SourceFolder = saved.FromPackage(file.Id) ? saved.Folder : null,
            SourceHubId = saved.HubId, Layout = saved.Folders.Layout,
            TrueDatProof = saved.FromOnline(file.Id) && SourceComponent.IsTrueDat(file.Id) ? saved.TrueDatProof : null
        }, Proven: !saved.Pending)).Concat(saved.Kept.Select(entry => (Entry: entry, Proven: true)));
        foreach (var (entry, proven) in earlier)
        {
            if (chosen.Any(file => file.Id == entry.File.Id)) continue;
            bool there = false;
            try { there = File.Exists(entry.Path) && (proven || ReadKept(entry) == entry.File); }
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
        Dictionary<string, string>? excluded, bool replacePending = false, ReleaseChannel? switchFrom = null)
    {
        folders ??= new();
        var comparison = source as ThreeWaySource;
        var packageSource = comparison?.Package ?? source as FolderSource;
        var layout = packageSource?.Layout ?? folders.Layout ?? InstallManifest.Default;
        folders = folders with { Layout = layout };
        folders.Validate();
        var live = source as LiveChannelSource;
        var online = comparison?.Online ?? live;
        var channel = comparison?.Channel ?? live?.Release?.Channel;
        List<string>? packageRoles = null;
        if (comparison is not null)
        {
            packageRoles = inventory.Components.Where(c => comparison.FromPackage(c.Id)).Select(c => c.Id).ToList();
            inventory.ValidateComparison(packageRoles);
            if (inventory != comparison.Inventory || excluded is not null || replacePending
                || (packageRoles.Count == 0) != (packageSource is null)
                || channel is not null && (!inventory.Components.Any(c => c.Id == "hub")
                    || online?.Release is { } otherRelease && otherRelease.Channel != channel)
                || inventory.Components.Any(c => !comparison.FromPackage(c.Id)
                    && (online is null || !online.Inventory.Components.Contains(c)
                        || c.Id is ("hub" or "shell") && online.Release?.Channel != channel)))
                throw new VerificationException("Review the selected package and online files again.");
        }
        else if (live is not null)
        {
            inventory.ValidateLive(live.Release is not null, live.IncludesTrueDat);
            if (inventory.SnapshotId != live.Inventory.SnapshotId || trueDat != live.IncludesTrueDat
                || excluded?.Keys.Any(id => id is "hub" or "shell" || SourceComponent.IsTrueDat(id)) == true)
                throw new VerificationException("Review the complete online selection again.");
        }
        else if (excluded is not null) inventory.ValidateParts(source is FolderSource);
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
        else if (comparison is null && trueDat && !inventory.Components.Any(f => f.Id == "truedat") ||
            diffyCat && !inventory.Components.Any(f => f.Id == "diffycat"))
            throw new InvalidDataException("The selected tools are missing from the build.");
        if (!Path.IsPathFullyQualified(destination) || !Directory.Exists(destination))
            throw new DirectoryNotFoundException("Choose an existing Plugins folder.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var folder = packageSource?.Root;
        if (string.Equals(root, folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose different source and destination folders.");
        string? hubId = folder is null && live is null && comparison is null ? inventory.HubId : null;
        var fingerprint = Fingerprint(config);
        var state = new StateStore(config).Load();
        // Only an explicitly confirmed switch may use a different channel. It must
        // carry the selected channel's verified online pair, never a local substitute.
        if (switchFrom is not null && (comparison is null || packageSource is not null || channel is null
            || online?.Release is not { } target || target.Channel != channel || online.IncludesTrueDat))
            throw new VerificationException("Check the requested channel online before switching.");
        if ((channel ?? online?.Release?.Channel) is { } selectedChannel)
            CheckLiveChoice(state, selectedChannel, switchFrom);
        var saved = state.Replication;
        if ((comparison is not null || excluded is not null) && saved?.Pending == true && !replacePending)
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
        if (comparison is not null && chosen.Count != inventory.Components.Count)
            throw new VerificationException("The selected files changed. Review the comparison again.");
        bool liveTrueDat = online is not null && chosen.Any(c => SourceComponent.IsTrueDat(c.Id)
            && packageRoles?.Contains(c.Id) != true);
        var before = new Dictionary<string, string?>();
        var intent = new ReplicationState(hubId, folder, inventory.Name, root, cast, go, inventory.SnapshotId, chosen, before, true)
        {
            LiveChannel = channel, LiveTrueDat = liveTrueDat, PackageRoles = packageRoles,
            TrueDatProof = liveTrueDat ? online?.TrueDatProof : null,
            Folders = folders, TrueDat = trueDat, DiffyCat = diffyCat, HubAddress = (source as PeerSource)?.Hub.Address,
            Kept = KeptAfter(saved?.Pending == true ? InstalledPortion(saved, state.BeforePending, state.LiveChannel) : saved, chosen)
        };
        if (excluded is not null)
        {
            // Check each destination before admitting the file into the operation.
            var required = chosen.Where(c => layout.Group(c.Id) == "hub"
                || intent.LiveTrueDat && SourceComponent.IsTrueDat(c.Id)).ToList();
            foreach (var file in chosen.Except(required))
            {
                var probe = intent with { Components = [.. required, file] };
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
        bool changed = saved is null || saved.HubId != hubId || saved.Folder != folder || saved.LiveChannel != intent.LiveChannel
            || saved.LiveTrueDat != intent.LiveTrueDat || saved.Cast != cast || saved.Go != go || saved.Pending || saved.TrueDat != trueDat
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
            // Never silently drop a reviewed TrueDat file or part of the online Hub pair.
            bool liveCore = online?.Release is not null && intent.FromOnline(id) && group == "hub";
            bool liveTool = intent.FromOnline(id) && group == "truedat";
            bool independent = excluded is not null && !liveCore && !liveTool;
            var offered = inventory.Components.SingleOrDefault(x => x.Id == id);
            var selected = Wanted(id) && offered is not null;
            var file = SourceComponent.FileNameFor(id);
            string localLabel = "Absent";
            string action = offered is null ? "Unavailable" : "Keep";
            if (id is ("cast" or "go") && Wanted(id) && offered is null && saved is not null && (id == "cast" ? saved.Cast : saved.Go))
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
                    if (comparison is not null && !liveCore && difference is not (BuildChange.Absent or BuildChange.Newer or BuildChange.Identical))
                        throw new VerificationException($"Cannot confirm {file} is newer than the installed file. Review the comparison again.");
                    if (liveTool)
                    {
                        LiveTrueDat.CheckHelper(offered!, intent.TrueDatProof);
                        if (difference is not (BuildChange.Absent or BuildChange.Newer))
                            throw new VerificationException($"Check online again. {file} is no longer missing or older than the download.");
                    }
                    if (liveCore)
                    {
                        var release = online!.Release!;
                        var change = release.Compare(installed);
                        if (switchFrom is not null && change is not (BuildChange.Newer or BuildChange.Identical))
                            throw new VerificationException($"Cannot switch to {release.Channel}. Check the installed {file} again.");
                        if (change == BuildChange.Older || difference == BuildChange.Older)
                            throw new VerificationException($"The installed {file} is newer than {release.Label}. No files were changed.");
                        if (change == BuildChange.Identical && difference == BuildChange.Conflict
                            && installed is not null && offered is not null && installed.Version == offered.Version
                            && installed.ProductVersion == offered.ProductVersion)
                            difference = BuildChange.Different; // Same build, possibly signed again. Require review.
                        else if (change != difference || change is not (BuildChange.Absent or BuildChange.Newer or BuildChange.Identical))
                            throw new VerificationException($"Cannot confirm the online {file} is the same build or newer. Review the files again.");
                    }
                    System.Diagnostics.Trace.TraceInformation("Compared {0}. Installed {1:o}. Source {2:o}. {3}.", file,
                        installed is null ? null : File.GetLastWriteTimeUtc(path), source.ModifiedUtc(id), difference);
                    if (id == "diffycat" && difference != BuildChange.Identical
                        && packageSource?.DiffyCatNotice is { } notice) warnings.Add(notice);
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
                        warnings.Add(liveCore
                            ? $"{file} has the same build stamp but different bytes. Install the signed copy from {online!.Release!.Label}?"
                            : $"Replace {file} {localLabel} with {offered!.ProductVersion}?");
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
                offered is not null && intent.FromPackage(id) ? packageSource?.SignatureOf(id) : null));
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

    // Previous records the scope of the original review, even if discard retained only
    // the files already placed. A deliberately single-file review has no paired obligation.
    private static bool ReviewedPair(ReplicationState record) =>
        record.Previous.ContainsKey("hub") && record.Previous.ContainsKey("shell");

    private static string? PairProblem(SourceComponent? hub, SourceComponent? shell)
    {
        if (hub is null && shell is null) return null;
        if (hub is null) return "The MBXHub plugin is missing from the pair.";
        if (shell is null) return "The MBXHub Shell is missing from the pair.";
        return hub.Version == shell.Version && hub.ProductVersion == shell.ProductVersion
            ? null : "MBXHub and its Shell are different builds.";
    }

    internal string? DiscardPairWarning(ReplicationState saved)
    {
        if (!ReviewedPair(saved)) return null;
        SourceComponent? Installed(string id)
        {
            var path = FeedValidation.UnderRoot(saved.FolderFor(id), SourceComponent.FileNameFor(id));
            return File.Exists(path) ? ReadInstalled(id, path) : null;
        }
        try
        {
            return PairProblem(Installed("hub"), Installed("shell"));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not check the pair before discard. {0}", ex.Message);
            return "MBXDist could not confirm that MBXHub and its Shell match.";
        }
    }

    private static string? RecordedPairProblem(ReplicationState record)
    {
        if (!ReviewedPair(record)) return null;
        var files = record.Components.Concat(record.Kept.Select(k => k.File));
        return PairProblem(files.FirstOrDefault(f => f.Id == "hub"), files.FirstOrDefault(f => f.Id == "shell"));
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
                else if (intent.Pending && actual != file && (intent.Waiting is null || intent.Waiting.Contains(file.Id)))
                {
                    RequireMatch(CachePath(config, file), file, intent);
                    error = "Verified copy staged for retry";
                }
            }
            catch (Exception ex) { error = ex.Message; }
            checks.Add(new(file.Id, installed, file.ProductVersion, error is null ? "verified" : "unverified", error));
        }
        // A partial update retains the verified identity and original location of every omitted file.
        foreach (var kept in intent.Kept)
        {
            string? error = null;
            string? installed = null;
            try
            {
                var actual = File.Exists(kept.Path) ? ReadKept(kept) : null;
                installed = actual?.ProductVersion;
                if (File.Exists(kept.Path + ".pending")) error = "Pending replacement needs attention";
                else if (actual != kept.File)
                    error = (actual is null ? "Missing file" : "Installed identity or hash differs")
                        + (actual is null ? ". Run repair to recover the earlier file." : ". Review this file before updating.");
            }
            catch (Exception ex) { error = ex.Message; }
            checks.Add(new(kept.File.Id, installed, kept.File.ProductVersion, error is null ? "verified" : "unverified", error));
        }
        if (!intent.Pending && RecordedPairProblem(intent) is { } problem)
            checks.Add(new("Hub + Shell", null, "Matching builds", "unverified",
                problem + " Review current files and update from a build containing both."));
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

    internal static string PendingSummary(ReplicationState intent)
    {
        var waiting = intent.WaitingFiles().Select(f => f.FileName).ToArray();
        if (intent.Waiting is null) return "The saved update needs to finish.";
        var count = intent.Components.Count(f => intent.Previous[f.Id] != f.Sha256 && !intent.Waiting.Contains(f.Id));
        return $"{count} updated. {waiting.Length} waiting — {string.Join(", ", waiting)}.";
    }

    // The pending folder record as a plan, so the window can show its source and targets before finishing it.
    internal ReplicationPlan ReviewPending(string config)
    {
        var fingerprint = Fingerprint(config);
        if (new StateStore(config).Load().Replication is not { Pending: true, Folder: not null } intent)
            throw new InvalidOperationException("No local operation to resume.");
        var package = new ReplicationPackage(intent);
        var items = new List<ReplicationItem>();
        foreach (var file in intent.Components.Where(f => intent.Waiting is null || intent.Waiting.Contains(f.Id)))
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

    // Placement can narrow the waiting list after a review. Never resume more than was reviewed.
    private static bool SameRecord(ReplicationState saved, ReplicationState reviewed) =>
        saved.HubId == reviewed.HubId && saved.HubAddress == reviewed.HubAddress && saved.Folder == reviewed.Folder
        && saved.LiveChannel == reviewed.LiveChannel && saved.LiveTrueDat == reviewed.LiveTrueDat
        && saved.TrueDatProof == reviewed.TrueDatProof
        && (saved.PackageRoles is null ? reviewed.PackageRoles is null
            : reviewed.PackageRoles is not null && saved.PackageRoles.SequenceEqual(reviewed.PackageRoles))
        && saved.Name == reviewed.Name && saved.Destination == reviewed.Destination && saved.SnapshotId == reviewed.SnapshotId
        && saved.Cast == reviewed.Cast && saved.Go == reviewed.Go && saved.TrueDat == reviewed.TrueDat && saved.DiffyCat == reviewed.DiffyCat
        && saved.Pending && (reviewed.Waiting is null || saved.Waiting is not null && saved.Waiting.All(reviewed.Waiting.Contains))
        && saved.Components.SequenceEqual(reviewed.Components)
        && saved.Kept.Count == reviewed.Kept.Count && saved.Kept.Zip(reviewed.Kept).All(pair =>
            (pair.First with { Layout = null }) == (pair.Second with { Layout = null })
            && (pair.First.Layout ?? InstallManifest.Default).SameLayout(pair.Second.Layout ?? InstallManifest.Default))
        && saved.Previous.Count == reviewed.Previous.Count
        && saved.Previous.All(old => reviewed.Previous.TryGetValue(old.Key, out var hash) && hash == old.Value)
        && (saved.Folders with { Layout = null }) == (reviewed.Folders with { Layout = null })
        && (saved.Folders.Layout ?? InstallManifest.Default).SameLayout(reviewed.Folders.Layout ?? InstallManifest.Default);

    private static async Task<IReplicationSource> FindRecordedSource(ReplicationState intent, CancellationToken ct)
    {
        if (intent.Folder is not null) return new FolderSource(intent.Folder, intent.Folders.Layout)
            { IncludeTrueDat = intent.TrueDat, IncludeDiffyCat = intent.DiffyCat, AllowPartial = true };
        if (intent.PackageRoles is not null || intent.LiveChannel is not null || intent.LiveTrueDat)
            throw new VerificationException("The saved online files are unavailable. Check online again to review a fresh download.");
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
        if (source is LiveChannelSource live) current.ValidateLive(live.Release is not null, live.IncludesTrueDat);
        else if (source is ThreeWaySource && intent.PackageRoles is { } roles) current.ValidateComparison(roles);
        else current.ValidateParts(source is FolderSource);
        // A retry may need just the package side. Never obtain an online file from a folder.
        var expected = source is FolderSource && intent.PackageRoles is not null
            ? intent.Components.Where(c => intent.FromPackage(c.Id)) : intent.Components;
        if ((intent.HubId is not null && current.HubId != intent.HubId)
            || (requireSnapshot && current.SnapshotId != intent.SnapshotId)
            || !expected.All(current.Components.Contains))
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

    // Only files verified in place can enter the installation record when a transfer is set aside.
    private ReplicationState? InstalledPortion(ReplicationState staged, ReplicationState? previous, ReleaseChannel? subscription)
    {
        var finished = new List<SourceComponent>();
        foreach (var file in staged.Components)
        {
            var path = FeedValidation.UnderRoot(staged.FolderFor(file.Id), file.FileName);
            try
            {
                if (File.Exists(path) && Read(file.Id, path, staged) == file) finished.Add(file);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { System.Diagnostics.Trace.TraceWarning("Left {0} out of the completed files. {1}", path, ex.Message); }
        }
        if (finished.Count == 0) return previous;
        var packageRoles = staged.PackageRoles?.Where(id => finished.Any(f => f.Id == id)).ToList();
        var liveTrueDat = finished.Any(f => staged.FromOnline(f.Id) && SourceComponent.IsTrueDat(f.Id));
        return staged with
        {
            Components = finished, Pending = false, Waiting = null,
            Folder = packageRoles is { Count: 0 } ? null : staged.Folder, PackageRoles = packageRoles,
            // Discarding or replacing a pending switch must not subscribe to its target.
            LiveChannel = staged.LiveChannel is not null && finished.Any(f => f.Id is "hub" or "shell")
                ? subscription ?? staged.LiveChannel : null,
            LiveTrueDat = liveTrueDat, TrueDatProof = liveTrueDat ? staged.TrueDatProof : null,
            TrueDat = finished.Any(f => SourceComponent.IsTrueDat(f.Id)),
            DiffyCat = finished.Any(f => f.Id == "diffycat"),
            Kept = staged.Kept.Concat(KeptAfter(previous, finished)).DistinctBy(k => k.File.Id).ToList()
        };
    }

    private bool RetirePending(string config, ReplicationState saved, SourceComponent file)
    {
        var path = FeedValidation.UnderRoot(saved.FolderFor(file.Id), file.FileName + ".pending");
        if (!File.Exists(path)) return false;
        try
        {
            if (Read(file.Id, path, saved) != file) return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Leaving {0} untouched. {1}", path, ex.Message);
            return false;
        }
        var backup = CachePath(config, file);
        FileLock.AtomicReplace(path, backup);
        RequireMatch(backup, file, saved);
        return true;
    }

    // A fresh comparison can have no eligible files, for example after another deployment.
    // Forget only the staged work. No installed file is replaced, removed or rolled back.
    internal DistributionResult DiscardPending(string config, string fingerprint)
    {
        var store = new StateStore(config);
        using var stateLock = store.AcquireLock();
        var state = store.Load();
        if (state.Replication is not { Pending: true } saved || InstallerPreferences.StateKey(state) != fingerprint)
            throw new IOException("The saved update changed. Review it again.");
        using var locks = AcquireDestinationLocks(saved.Components.SelectMany(file =>
        {
            var path = FeedValidation.UnderRoot(saved.FolderFor(file.Id), file.FileName);
            return new[] { path, path + ".pending" };
        }));
        var installed = InstalledPortion(saved, state.BeforePending, state.LiveChannel);
        foreach (var file in saved.WaitingFiles()) RetirePending(config, saved, file);
        state.Replication = installed;
        state.PendingSwitch = false;
        state.BeforePending = null;
        if (installed is not null) RecordCore(state, installed);
        store.Save(state);
        const string message = "Saved update discarded. Installed files were left in place.";
        LogReplication(config, null, "Information", message);
        return new(0, new { pending = false }, message, state.Channel);
    }

    private static void RecordCore(LocalState state, ReplicationState intent)
    {
        if ((intent.LiveTrueDat || intent.PackageRoles is not null)
            && !intent.Components.Any(f => f.Id is "hub" or "shell")) return;
        var core = intent.Components.Select(f => (File: f, Folder: intent.FolderFor(f.Id)))
            .Concat(intent.Kept.Select(k => (k.File, k.Folder)))
            .Where(f => f.File.Id is "hub" or "shell").ToList();
        if (RecordedPairProblem(intent) is not null)
        {
            state.Packages.Remove(CoreId);
            return;
        }
        if (core.Count == 0) return;
        state.Packages[CoreId] = new PackageState
        {
            Version = (core.Find(f => f.File.Id == "hub").File ?? core[0].File).Version,
            InstalledAt = DateTime.UtcNow.ToString("o"),
            Resources = core.Select(f => new ResourceState
            {
                Filename = f.File.FileName, Target = FeedValidation.UnderRoot(f.Folder, f.File.FileName), Sha256 = f.File.Sha256
            }).ToList()
        };
    }

    // A retained file may have come from a different folder or Hub than the latest update.
    // Restore only a missing target. An external replacement needs a fresh review.
    private async Task RepairKeptAsync(string config, ReplicationState intent, KeptFile kept, CancellationToken ct)
    {
        var file = kept.File;
        var path = kept.Path;
        if (File.Exists(FeedValidation.UnderRoot(kept.Folder, file.FileName + ".pending")))
            throw new VerificationException($"Check the pending copy of {path} before repairing.");
        if (File.Exists(path))
        {
            if (ReadKept(kept) != file)
                throw new VerificationException($"{path} changed. Review the installed file before updating.");
            return;
        }
        if (!Directory.Exists(kept.Folder))
            throw new VerificationException($"The earlier installation folder is unavailable. Check {kept.Folder}.");
        var origin = intent with
        {
            Folder = kept.SourceFolder, HubId = kept.SourceHubId, LiveChannel = null, Components = [file],
            PackageRoles = null, TrueDatProof = kept.TrueDatProof,
            LiveTrueDat = kept.SourceFolder is null && kept.SourceHubId is null && SourceComponent.IsTrueDat(file.Id),
            Folders = new ComponentFolders { Layout = kept.Layout },
            TrueDat = SourceComponent.IsTrueDat(file.Id),
            DiffyCat = file.Id == "diffycat"
        };
        var cache = CachePath(config, file);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            bool cached = false;
            if (File.Exists(cache))
            {
                try { RequireMatch(cache, file, origin); cached = true; }
                catch (Exception ex) when (ex is InvalidDataException or VerificationException)
                { System.Diagnostics.Trace.TraceWarning("Ignoring an invalid cached {0}. {1}", file.FileName, ex.Message); }
            }
            if (cached) File.Copy(cache, temp);
            else
            {
                if (origin.Folder is null && (origin.HubId is null || intent.PackageRoles is not null
                    || intent.LiveChannel is not null || intent.LiveTrueDat))
                    throw new VerificationException($"No verified copy of {file.FileName} is available. Choose a build containing it.");
                var source = await FindRecordedSource(origin, ct).ConfigureAwait(false);
                var inventory = await ConfirmSource(source, origin, false, ct).ConfigureAwait(false);
                await source.StageAsync(file.Id, inventory.SnapshotId, temp, ct).ConfigureAwait(false);
                if (source.ModifiedUtc(file.Id) is { } date) File.SetLastWriteTimeUtc(temp, date);
            }
            RequireMatch(temp, file, origin);
            if (kept.Layout?.Strict == true && FixtureReader is null)
                new ComponentIdentity(_signature, _policy).ReadOffered(file.Id, temp, folder: true, strict: true);
            ct.ThrowIfCancellationRequested();
            if (File.Exists(path + ".pending")) throw new VerificationException($"A pending copy appeared for {path}.");
            File.Move(temp, kept.Path); // Never overwrite a file that arrived during recovery.
            RequireMatch(kept.Path, file, origin);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal sealed record CompletedUpdate(bool Pending, IReadOnlyList<SourceComponent> Components, string? Warning);

    // Report drift after the pending writes are safely recorded. Never enroll a completed
    // independent file in the retry or silently adopt its new bytes.
    private string? CompletedFileWarning(ReplicationState intent, ReplicationState work, SourceComponent? partner)
    {
        if (ReferenceEquals(intent, work)) return null;
        var changed = new List<string>();
        foreach (var file in intent.Components.Except(work.Components))
        {
            if (file == partner) continue;
            try
            {
                var path = FeedValidation.UnderRoot(intent.FolderFor(file.Id), file.FileName);
                if (!File.Exists(path + ".pending") && File.Exists(path) && ReadInstalled(file.Id, path) == file)
                    continue;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                System.Diagnostics.Trace.TraceWarning("Could not recheck {0}. {1}", file.FileName, ex.Message);
            }
            changed.Add(file.FileName);
        }
        return changed.Count == 0 ? null :
            $"Update finished. Left {string.Join(", ", changed)} untouched because the files changed or could not be read. Review them separately.";
    }

    private async Task<DistributionResult> ReplicateAsync(string config, ReplicationPlan? plan,
        IProgress<InstallProgress>? progress, CancellationToken ct, ReplicationState? reviewed = null, bool repair = false)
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
        // A discarded partial pair must be reviewed again, never restaged as a complete download.
        if ((intent.LiveChannel is not null || intent.PackageRoles is not null && intent.Components.Any(f => f.Id is "hub" or "shell"))
            && (!intent.Components.Any(f => f.Id == "hub") || !intent.Components.Any(f => f.Id == "shell")))
            throw new VerificationException("The Hub and Shell update was incomplete. Review the files again.");
        // Keep the full reviewed record for Verify and Repair. Only unfinished files may
        // be placed during a retry. A completed core partner is a read-only prerequisite.
        var work = intent;
        SourceComponent? partner = null;
        if (plan is null && intent.Pending && intent.Waiting is { } outstanding)
        {
            var files = intent.Components.Where(f => outstanding.Contains(f.Id)).ToList();
            work = intent with
            {
                Components = files,
                TrueDat = files.Any(f => SourceComponent.IsTrueDat(f.Id)),
                DiffyCat = files.Any(f => f.Id == "diffycat")
            };
            if (files.Any(f => f.Id is "hub" or "shell"))
                partner = intent.Components.FirstOrDefault(f => (f.Id is "hub" or "shell") && !outstanding.Contains(f.Id));
        }
        var package = new ReplicationPackage(work);
        CheckOwnership(state, work, package);
        string PathOf(SourceComponent file) => package.Target(file.Id);
        void CheckPartner()
        {
            if (partner is null) return;
            var path = PathOf(partner);
            if (File.Exists(path + ".pending"))
                throw new VerificationException($"Check the pending copy of {partner.FileName} before finishing the pair.");
            RequireMatch(path, partner, intent);
        }
        void Log(string level, string text) => LogReplication(config, progress, level, text);
        // Superseding an operation also owns any verified .pending files from the old selection.
        var retired = plan is not null && state.Replication is { Pending: true } old
            ? old.Components.Except(intent.Components).ToArray() : Array.Empty<SourceComponent>();
        var targets = work.Components.Concat(retired).Select(PathOf);
        if (partner is not null) targets = targets.Append(PathOf(partner));
        bool switchingChannel = intent.LiveChannel is { } next && state.InstalledChannel() is { } current && current != next;
        // An optional file can be the only remaining work. Still lock and verify
        // both core files before committing a pending channel change.
        var switchPair = switchingChannel ? intent.Components.Where(f => f.Id is "hub" or "shell").ToArray()
            : Array.Empty<SourceComponent>();
        targets = targets.Concat(switchPair.Select(PathOf));
        if (repair)
        {
            foreach (var kept in intent.Kept)
                if (state.Packages.Any(packageEntry => packageEntry.Key != CoreId && packageEntry.Value.Resources.Any(r =>
                    string.Equals(Path.GetFullPath(r.Target), kept.Path, StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidOperationException($"Another package owns {kept.Path}.");
            targets = targets.Concat(intent.Kept.Select(k => k.Path));
        }
        using var locks = AcquireDestinationLocks(targets.SelectMany(path => new[] { path, path + ".pending" }));
        try
        {
            Log("Information", $"{(plan is null ? "Recovering" : "Replicating")} {intent.LiveChannel?.ToString() ?? intent.HubId ?? (intent.LiveTrueDat ? "TrueDat" : "folder")} {intent.SnapshotId}");
            var source = plan?.Source;
            SourceInventory? inventory = null;
            var observed = new Dictionary<string, SourceComponent?>();
            var pending = new Dictionary<string, SourceComponent?>();
            CheckPartner();
            foreach (var file in work.Components)
            {
                ct.ThrowIfCancellationRequested();
                var path = PathOf(file);
                var actual = observed[file.Id] = File.Exists(path) ? ReadInstalled(file.Id, path) : null;
                var waiting = pending[file.Id] = File.Exists(path + ".pending") ? Read(file.Id, path + ".pending", intent) : null;
                if (waiting is not null && (state.Replication?.Pending != true || !state.Replication.Components.Contains(waiting)))
                    throw new VerificationException($"Unexpected pending file for {file.FileName}.");
                bool unchanged = actual?.Sha256 == intent.Previous[file.Id];
                if (plan is not null ? !unchanged : actual is not null && actual != file && (!intent.Pending || !unchanged))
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
                            if (plan is null && work.FromOnline(file.Id))
                                throw new VerificationException($"The saved online copy of {file.FileName} is unavailable. Check online again.");
                            source ??= await FindRecordedSource(work, ct).ConfigureAwait(false);
                            inventory ??= await ConfirmSource(source, work, plan is not null, ct).ConfigureAwait(false);
                            Log("Information", $"Receiving {file.FileName} {file.ProductVersion}");
                            await source.StageAsync(file.Id, inventory.SnapshotId, temp, ct).ConfigureAwait(false);
                        }
                        RequireMatch(temp, file, intent);
                        File.Move(temp, cache, overwrite: true);
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
                // The installed file keeps the date of the build, not of the installation.
                if ((source is not FolderSource || work.FromPackage(file.Id)) && source?.ModifiedUtc(file.Id) is { } built)
                    File.SetLastWriteTimeUtc(cache, built);
                Log("Debug", $"Verified {file.FileName}.");
            }

            // A retry needs only the exact files still outstanding from the reviewed build.
            if (source is not null)
                await ConfirmSource(source, work, plan is not null, ct).ConfigureAwait(false);
            void CheckDestination(SourceComponent file)
            {
                var path = PathOf(file);
                if ((File.Exists(path) ? ReadInstalled(file.Id, path) : null) != observed[file.Id]
                    || (File.Exists(path + ".pending") ? Read(file.Id, path + ".pending", intent) : null) != pending[file.Id])
                    throw new VerificationException($"Destination changed for {file.FileName}. Review again.");
            }
            CheckPartner();
            foreach (var file in work.Components)
            {
                CheckDestination(file);
                if (observed[file.Id] != file) RequireMatch(CachePath(config, file), file, intent);
            }
            ct.ThrowIfCancellationRequested();
            if (repair)
            {
                foreach (var kept in intent.Kept)
                {
                    ct.ThrowIfCancellationRequested();
                    await RepairKeptAsync(config, intent, kept, ct).ConfigureAwait(false);
                    Log("Information", $"Verified earlier file {kept.File.FileName}.");
                }
            }
            foreach (var previous in retired)
            {
                if (RetirePending(config, state.Replication!, previous))
                {
                    pending[previous.Id] = null;
                    Log("Information", $"Retired the previously pending {previous.FileName}.");
                }
            }
            // Preserve an existing published installation's channel when its first local update takes over.
            if (state.Replication is null) state.LiveChannel ??= state.InstalledChannel();
            if (state.Replication is not { Pending: true }) state.BeforePending = state.Replication;
            else if (plan is not null) state.BeforePending = InstalledPortion(state.Replication, state.BeforePending, state.LiveChannel);
            state.PendingSwitch = switchingChannel;
            state.TargetRoots[RootId] = intent.Destination;
            StateStore.EnsureClientId(state);
            state.Replication = intent with { Pending = true };
            store.Save(state);

            // Stage and check the complete selection first. Only Hub and Shell need to wait together.
            var waitingIds = new HashSet<string>(StringComparer.Ordinal);
            // The updater consumes the staged input. Keep the verified cache for offline recovery.
            var byRole = work.Components.ToDictionary(file => file.Id);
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
                foreach (var group in work.Components.GroupBy(f => f.Id == "shell" ? "hub" : f.Id))
                {
                    ct.ThrowIfCancellationRequested();
                    var files = group.ToList();
                    var changes = files.Where(f => observed[f.Id] != f).ToList();
                    if (changes.Any(f => FileLock.IsLocked(PathOf(f))))
                    {
                        foreach (var file in changes) waitingIds.Add(file.Id);
                        continue;
                    }
                    var batch = new ReplicationPackage(work with { Components = files });
                    var placement = batch.Plan.Apply(new Updater(), Prepare, Verify, ct, stopOnPending: true, log: Log);
                    if (placement.AnyFailed)
                        throw new VerificationException(placement.Resources.First(r => r.Error is not null).Error!);
                    if (placement.AnyPending)
                    {
                        // A lock appeared after the preflight. Continue with independent files.
                        foreach (var file in changes)
                            if (!placement.Resources.Any(r => r.Filename == file.FileName && r.Applied == ApplyOutcome.Applied))
                                waitingIds.Add(file.Id);
                    }
                }
            }
            finally
            {
                foreach (var path in temporary) if (File.Exists(path)) File.Delete(path);
            }
            foreach (var file in work.Components)
                if (!waitingIds.Contains(file.Id)) RequireMatch(PathOf(file), file, intent);
            CheckPartner();
            if (waitingIds.Count != 0)
            {
                var staged = intent with { Pending = true, Waiting = waitingIds.ToList() };
                state.Replication = staged;
                store.Save(state);
                var message = PendingSummary(staged);
                Log("Information", message);
                return new(20, new { pending = true, message, waiting = staged.Waiting }, message, intent.LiveChannel ?? state.Channel);
            }
            foreach (var file in switchPair)
            {
                var path = PathOf(file);
                if (File.Exists(path + ".pending"))
                    throw new VerificationException($"Finish the pending copy of {file.FileName} before switching channels.");
                RequireMatch(path, file, intent);
            }
            state.PendingSwitch = false;
            RecordCore(state, intent);
            if (intent.LiveChannel is { } channel)
            {
                state.LiveChannel = channel;
                state.Channel = channel;
            }
            state.BeforePending = null;
            state.Replication = intent with { Pending = false, Waiting = null };
            store.Save(state);
            var warning = CompletedFileWarning(intent, work, partner);
            var done = warning ?? "Selected files installed and verified.";
            Log(warning is null ? "Information" : "Warning", done);
            return new(0, new CompletedUpdate(false, intent.Components, warning), done, state.Channel);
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
