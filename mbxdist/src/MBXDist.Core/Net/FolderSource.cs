using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MBXDist.Core.Model;
using MBXDist.Core.Verify;

namespace MBXDist.Core.Net;

/// <summary>Read only recognized files in the selected local or UNC build.</summary>
public sealed class FolderSource : IReplicationSource
{
    private SourceInventory? _inventory;
    private readonly string _buildRoot;
    public string Root { get; }
    public InstallManifest Layout { get; }
    public bool IncludeTrueDat { get; set; }
    public bool IncludeDiffyCat { get; set; }
    public string? DiffyCatNotice { get; private set; }

    // The installer supplies the receiver's identity check, which also says what the file's signature is.
    // Other callers keep strict inventory behavior.
    public Func<string, string, (SourceComponent File, SignatureState? Signature)>? VerifyFile { get; set; }
    private readonly Dictionary<string, SignatureState> _signatures = new();
    /// <summary>What the receiver's check found on an offered file's signature. Null when the file was not checked.</summary>
    public SignatureState? SignatureOf(string componentId) => _signatures.TryGetValue(componentId, out var found) ? found : null;
    // Recovery may only need some of the files.
    public bool AllowPartial { get; init; }
    private bool Partial => AllowPartial || VerifyFile is not null;
    private readonly Dictionary<string, string> _unavailable = new();
    public IReadOnlyDictionary<string, string> Unavailable => _unavailable;
    private readonly Dictionary<string, DateTime> _modified = new();
    public DateTime? ModifiedUtc(string componentId) => _modified.TryGetValue(componentId, out var date) ? date : null;

    // Availability is just a hint. Do not read optional binaries or require access
    // to a neighboring folder to review a Hub-only installation.
    public bool HasTrueDat => Available("truedat");
    public bool HasDiffyCat => Available("diffycat");

    private string Base(string id) => Layout.IsPlugin(id) ? Root : _buildRoot;

    private bool Available(string id)
    {
        var file = Layout.Resource(id);
        return File.Exists(Path.Combine(Base(id), file.Url))
            || file.FallbackUrl is { } other && File.Exists(Path.Combine(Base(id), other));
    }

    public FolderSource(string root, InstallManifest? layout = null)
    {
        Layout = layout ?? InstallManifest.Default;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("Select an absolute local or UNC folder.", nameof(root));
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _buildRoot = Path.GetFileName(Root).Equals(Layout.SourceFolder, StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(Root) ?? Root : Root;
    }

    // Only a new folder selection may resolve to a build's publish subfolder.
    // Recovery always uses the exact directory recorded with the installed files.
    public static FolderSource FromSelection(string path, InstallManifest? layout = null)
    {
        var selected = new FolderSource(path, layout);
        if (!Directory.Exists(selected.Root))
            throw new DirectoryNotFoundException("Source folder unavailable. Reconnect the share or choose another source.");

        bool HasCoreFile(string root) =>
            selected.Layout.PeerRoles.Where(id => selected.Layout.Group(id) == "hub")
                .Select(SourceComponent.FileNameFor).Any(name =>
                File.Exists(Path.Combine(root, name)) || File.Exists(Path.Combine(root, name + ".pending")));

        if (HasCoreFile(selected.Root)) return selected;
        var publish = FeedValidation.UnderRoot(selected.Root, selected.Layout.SourceFolder);
        if (HasCoreFile(publish)) return new FolderSource(publish, selected.Layout);
        throw new InvalidDataException($"Choose a source containing mb_MBXHub.dll and MBXHub.exe, directly or in its {selected.Layout.SourceFolder} subfolder.");
    }

    private static string CheckedPath(string root, string relative)
    {
        var path = FeedValidation.UnderRoot(root, relative);
        if (Path.Exists(path + ".pending"))
            throw new InvalidDataException($"The source has a pending replacement for {Path.GetFileName(path)}. Finish that update first.");
        return path;
    }

    /// <summary>A file shipped beside the components. MBXDist lists it but never installs it.</summary>
    public sealed record OtherFile(string Role, string Name, string FullPath, DateTime ModifiedUtc);

    // Name is relative to the folder of Role, whose destination is where the file would belong.
    public IReadOnlyList<OtherFile> OtherFiles()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in Layout.Roles)
        {
            var file = Layout.Resource(id);
            known.Add(Path.GetFullPath(Path.Combine(Base(id), file.Url)));
            if (file.FallbackUrl is { } other) known.Add(Path.GetFullPath(Path.Combine(Base(id), other)));
        }
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        };
        var found = new List<OtherFile>();
        foreach (var id in new[] { "truedat", "diffycat", "hub" })
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(Base(id), Layout.Resource(id).Url)))!;
            if (!Directory.Exists(folder)) continue;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options).Take(500))
                if (known.Add(file.FullName))
                    found.Add(new OtherFile(id, Path.GetRelativePath(folder, file.FullName), file.FullName, file.LastWriteTimeUtc));
        }
        Trace.TraceInformation("Found {0} other files in the selected build.", found.Count);
        return found.OrderBy(file => file.Role != "hub").ThenBy(file => file.Role).ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Recovery may be offline. Compare both possible DiffyCat locations without probing the share.
    public bool IsSourcePath(string id, string target)
    {
        var file = Layout.Resource(id);
        bool Matches(string relative) => string.Equals(Path.GetFullPath(Path.Combine(Base(id), relative)), target, StringComparison.OrdinalIgnoreCase);
        return Matches(file.Url) || file.FallbackUrl is { } other && Matches(other);
    }

    public string PathFor(string id)
    {
        var file = Layout.Resource(id);
        var primary = CheckedPath(Base(id), file.Url);
        if (file.FallbackUrl is not { } other) return primary;
        var fallback = CheckedPath(Base(id), other);
        return File.Exists(primary) ? primary : fallback;
    }

    private async Task CheckDiffyCatCopiesAsync(string path, SourceComponent component, CancellationToken ct)
    {
        if (component.Id != "diffycat") return;
        if (Layout.Resource(component.Id).FallbackUrl is not { } other) return;
        var bundled = CheckedPath(Base(component.Id), other);
        if (path == bundled || !File.Exists(bundled)) return;
        await using var copy = Open(bundled);
        if (copy.Length is <= 0 or > SourceComponent.MaxBytes)
            throw new InvalidDataException($"Invalid size for {bundled}.");
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(copy, ct).ConfigureAwait(false));
        if (hash != component.Sha256) DiffyCatNotice = $"Warning — two DiffyCat copies. Using {path}. Also found {bundled}.";
    }

    // Windows path and PE metadata APIs can block on a network share. Keep them off the window thread.
    public Task<SourceInventory> ReadInventoryAsync(CancellationToken ct) =>
        Task.Run(() => ReadAsync(ct), ct);

    private async Task<SourceInventory> ReadAsync(CancellationToken ct)
    {
        _inventory = null;
        DiffyCatNotice = null;
        _unavailable.Clear();
        _modified.Clear();
        _signatures.Clear();
        var components = new List<SourceComponent>();
        foreach (var id in Layout.Roles)
        {
            ct.ThrowIfCancellationRequested();
            var group = Layout.Group(id);
            if (group == "diffycat" && !IncludeDiffyCat || group == "truedat" && !IncludeTrueDat) continue;
            try
            {
                var path = PathFor(id);
                if (!File.Exists(path))
                {
                    if (VerifyFile is not null) _unavailable[id] = "Not in this build";
                    continue;
                }

                _modified[id] = File.GetLastWriteTimeUtc(path);
                SourceComponent component;
                if (VerifyFile is { } verify)
                {
                    (component, var signature) = verify(id, path);
                    if (signature is { } found) _signatures[id] = found;
                }
                else
                {
                    await using var file = Open(path);
                    if (file.Length is <= 0 or > SourceComponent.MaxBytes)
                        throw new InvalidDataException($"Invalid size for {Path.GetFileName(path)}.");
                    var info = FileVersionInfo.GetVersionInfo(path);
                    var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
                    component = new SourceComponent(id, NumericVersion(info),
                        SourceComponent.ProductVersionFor(id, info.ProductVersion, hash), file.Length, hash);
                }
                await CheckDiffyCatCopiesAsync(path, component, ct).ConfigureAwait(false);
                components.Add(component);
            }
            catch (Exception ex) when (VerifyFile is not null &&
                ex is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _unavailable[id] = ex is InvalidDataException ? ex.Message.TrimEnd('.') : $"Could not read {SourceComponent.FileNameFor(id)}";
                Trace.TraceWarning("Excluded {0} from the folder offer. {1}", id, ex.Message);
            }
        }

        if (components.Count == 0)
            throw new InvalidDataException("No files could be read from the source. " + string.Join(". ", _unavailable.Values.Distinct()));
        if (!Partial && (!components.Any(c => c.Id == "hub") || !components.Any(c => c.Id == "shell")))
            throw new InvalidDataException("The source must contain both mb_MBXHub.dll and MBXHub.exe.");

        var idHash = SHA256.HashData(Encoding.UTF8.GetBytes(Root.ToUpperInvariant()));
        var key = "folder-" + Convert.ToHexStringLower(idHash);
        var snapshot = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { key, components }));
        var result = new SourceInventory(key, Root, Convert.ToHexStringLower(snapshot), components.AsReadOnly());
        if (Partial) result.ValidateParts(folder: true);
        else result.ValidateFolder();
        Trace.TraceInformation("Read {0} components from the selected folder.", components.Count);
        return _inventory = result;
    }

    private static string NumericVersion(FileVersionInfo info) =>
        new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart).ToString();

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public Task StageAsync(string componentId, string snapshotId, string destination, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var component = SourceInventory.Require(_inventory, componentId, snapshotId);
            var path = PathFor(componentId);
            await using var file = Open(path);
            var info = FileVersionInfo.GetVersionInfo(path);
            if (file.Length != component.Size || NumericVersion(info) != component.Version
                || SourceComponent.ProductVersionFor(componentId, info.ProductVersion, component.Sha256) != component.ProductVersion)
                throw new InvalidDataException("The source build has changed. Review the folder again.");
            await CheckDiffyCatCopiesAsync(path, component, ct).ConfigureAwait(false);
            await SourceTransfer.CopyAsync(file, destination, component, ct).ConfigureAwait(false);
        }, ct);
}
